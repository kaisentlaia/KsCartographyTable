using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Kaisentlaia.KsCartographyTableMod.API.Common;
using Kaisentlaia.KsCartographyTableMod.API.Server;
using Kaisentlaia.KsCartographyTableMod.GameContent;
using ProtoBuf;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace Kaisentlaia.KsCartographyTableMod.API.Client
{
    [ProtoContract]
    public class CoordsPacket
    {
        [ProtoMember(1)]
        public double X { get; set; }

        [ProtoMember(2)]
        public double Y { get; set; }

        [ProtoMember(3)]
        public double Z { get; set; }

        public CoordsPacket() { }

        public CoordsPacket(double x, double y, double z)
        {
            X = x;
            Y = y;
            Z = z;
        }
    }

    [ProtoContract]
    public class PalantirTravelPacket
    {
        [ProtoMember(1)]
        public List<CoordsPacket> Waypoints { get; set; } = new();

        [ProtoMember(2)]
        public CoordsPacket PlayerStartingPos { get; set; } = new();

        public PalantirTravelPacket() { }
        public PalantirTravelPacket(List<CoordsPacket> waypoints, CoordsPacket playerStartingPos)
        {
            Waypoints = waypoints;
            PlayerStartingPos = playerStartingPos;
        }
    }

    public class ClientCartographyService : IDisposable
    {
        ICoreClientAPI CoreClientAPI;
        WorldMapManager WorldMapManager;
        private Dictionary<string, MapTransferSession> activeSessions = [];

        // How long leaving the world waits for the downloaded pieces to be saved.
        private const int STOP_TIMEOUT_MS = 30000;

        // Started when first needed, and only used by the main thread.
        private BackgroundMapWorker<PlayerMapManager> mapWorker;
        private BackgroundMapWorker<PlayerMapManager> MapWorker => mapWorker ??= StartMapWorker();

        ChunkMapLayer chunkMapLayer;
        private Dictionary<string, int> downloadedChunks = [];
        public ChunkMapLayer ChunkMapLayer
        {
            get
            {
                if (chunkMapLayer == null)
                {
                    WorldMapManager = CoreClientAPI.ModLoader.GetModSystem<WorldMapManager>();
                    if (WorldMapManager != null)
                    {
                        chunkMapLayer = WorldMapManager.MapLayers.FirstOrDefault((MapLayer ml) => ml is ChunkMapLayer) as ChunkMapLayer;
                    }
                }

                return chunkMapLayer;
            }
        }

        public ClientCartographyService(ICoreClientAPI api)
        {
            CoreClientAPI = api;

            RegisterChannels();
        }

        private BackgroundMapWorker<PlayerMapManager> StartMapWorker()
        {
            string mapPath = Path.Combine(GamePaths.DataPath, "Maps", CoreClientAPI.World.SavegameIdentifier + ".db");
            return new BackgroundMapWorker<PlayerMapManager>(
                CoreClientAPI.Logger,
                () => new PlayerMapManager(CoreClientAPI, mapPath),
                callback => CoreClientAPI.Event.EnqueueMainThreadTask(callback, CartographyTableConstants.MOD_ID),
                STOP_TIMEOUT_MS);
        }

        public void RegisterChannels()
        {
            CoreClientAPI.Network.RegisterChannel(CartographyTableConstants.CHANNEL_UPLOAD_TO_SERVER)
                .RegisterMessageType<MapSyncPacket>()
                // Stage 2: upload acks sent by the server when it absorbed a batch.
                .RegisterMessageType<MapTransferAckPacket>()
                .SetMessageHandler<MapTransferAckPacket>(OnUploadAck);

            CoreClientAPI.Network.RegisterChannel(CartographyTableConstants.CHANNEL_DOWNLOAD_TO_CLIENT)
                .RegisterMessageType<MapSyncPacket>()
                // Stage 2: download acks sent by this client after absorbing a batch.
                .RegisterMessageType<MapTransferAckPacket>()
                .SetMessageHandler<MapSyncPacket>(OnMapDownloadRequest);

            if (KsCartographyTableModSystem.ModCompatibilityManager.IsPalantirEnabled)
            {
                CoreClientAPI.Network.RegisterChannel(CartographyTableConstants.CHANNEL_SEND_TO_PALANTIR)
                    .RegisterMessageType<PalantirTravelPacket>();
            }

            CoreClientAPI.Network.RegisterChannel(CartographyTableConstants.CHANNEL_COMMANDS)
                .RegisterMessageType<KctCommandPacket>();
        }

        public void WipeWaypoints(bool dryRun, bool mapOnly)
        {
            CoreClientAPI.Network.GetChannel(CartographyTableConstants.CHANNEL_COMMANDS).SendPacket(new KctCommandPacket(KctCommand.wipe, dryRun, mapOnly));
        }

        public void OnMapDownloadRequest(MapSyncPacket packet)
        {
            IClientPlayer currentPlayer = CoreClientAPI.World.Player;
            MapWorker.Run(
                packet.BlockPos,
                playerMap =>
                {
                    var stopwatch = Settings.VerboseDebug ? System.Diagnostics.Stopwatch.StartNew() : null;
                    playerMap.SaveMapPieces(packet.Pieces);
                    if (stopwatch != null)
                    {
                        KsCartographyTableModSystem.DebugLog(CoreClientAPI,
                            $"[KCT Perf] Download batch applied: pieces={packet.Pieces.Count} writeMs={stopwatch.Elapsed.TotalMilliseconds:F1}");
                    }
                    return true;
                },
                _ => OnDownloadedPiecesSaved(packet, currentPlayer),
                () =>
                {
                    // The download still has to end, or the table would stay in use.
                    if (packet.IsFinalBatch)
                    {
                        FinalizeDownload(packet, currentPlayer);
                    }
                });
        }

        private void OnDownloadedPiecesSaved(MapSyncPacket packet, IClientPlayer currentPlayer)
        {
            if (!downloadedChunks.ContainsKey(currentPlayer.PlayerUID))
            {
                downloadedChunks[currentPlayer.PlayerUID] = 0;
            }
            downloadedChunks[currentPlayer.PlayerUID] += packet.Pieces.Count;

            // Stage 2: acknowledge the batch after it was written to the local map
            // database, so the server sends the next batch only once this one was
            // absorbed (true backpressure, paced by this client).
            if (packet.RequestAck)
            {
                CoreClientAPI.Network.GetChannel(CartographyTableConstants.CHANNEL_DOWNLOAD_TO_CLIENT)
                    .SendPacket(new MapTransferAckPacket(packet.BlockPos, packet.Pieces.Count));
            }

            if (!packet.IsFinalBatch) return;

            FinalizeDownload(packet, currentPlayer);
        }

        private void FinalizeDownload(MapSyncPacket packet, IClientPlayer currentPlayer)
        {
            BlockEntityCartographyTable blockEntity = (BlockEntityCartographyTable) CoreClientAPI.World.BlockAccessor.GetBlockEntity(packet.BlockPos);

            if (blockEntity == null)
            {
                CoreClientAPI.Logger.Error($"{CartographyTableConstants.MAP_EVENT} Cannot finalize download for null blockentity!");
                return;
            }
       
            double km2 = downloadedChunks.TryGetValue(currentPlayer.PlayerUID, out var chunkCount) ? chunkCount * 0.001024 : 0;
            downloadedChunks[currentPlayer.PlayerUID] = 0;
            bool mapUpdated = km2 > 0;
            bool waypointsUpdated = packet.WaypointSyncResult.Synced;
            if (!mapUpdated && blockEntity.IsAdvanced)
            {                
                KsCartographyTableModSystem.ShowChatMessage(CoreClientAPI, currentPlayer, CartographyTableLangCodes.PLAYER_MAP_UP_TO_DATE);
            }  
            if (!waypointsUpdated && Settings.WaypointDownload)
            {
                KsCartographyTableModSystem.ShowChatMessage(CoreClientAPI, currentPlayer, CartographyTableLangCodes.PLAYER_WAYPOINTS_UP_TO_DATE);
            }
            blockEntity.EndUse(currentPlayer);
            blockEntity.SetPlayerSyncToNow(currentPlayer);
            if (!mapUpdated && !waypointsUpdated)
            {
                return;
            }
            if (mapUpdated && blockEntity.IsAdvanced)
            {
                KsCartographyTableModSystem.ShowChatMessage(CoreClientAPI, currentPlayer, CartographyTableLangCodes.PLAYER_MAP_UPDATED, $"{km2:F1}");
            }
            if (waypointsUpdated)
            {
                if (packet.WaypointSyncResult.Added > 0)
                {
                    KsCartographyTableModSystem.ShowChatMessage(CoreClientAPI, currentPlayer, CartographyTableLangCodes.PLAYER_WAYPOINTS_ADDED, packet.WaypointSyncResult.Added.ToString());
                }
                if (packet.WaypointSyncResult.Edited > 0)
                {
                    KsCartographyTableModSystem.ShowChatMessage(CoreClientAPI, currentPlayer, CartographyTableLangCodes.PLAYER_WAYPOINTS_EDITED, packet.WaypointSyncResult.Edited.ToString());
                }
                if (packet.WaypointSyncResult.Deleted > 0)
                {
                    KsCartographyTableModSystem.ShowChatMessage(CoreClientAPI, currentPlayer, CartographyTableLangCodes.PLAYER_WAYPOINTS_DELETED, packet.WaypointSyncResult.Deleted.ToString());
                }
            }
        }

        public void Ponder(IClientPlayer byPlayer, BlockEntityCartographyTable blockEntity)
        {
            PalantirTravelPacket palantirTravel = new PalantirTravelPacket(
                [.. blockEntity.Map.PalantirWaypoints.Select(waypoint =>
                {
                    return new CoordsPacket(waypoint.X, waypoint.Y, waypoint.Z);
                })],
                new CoordsPacket(byPlayer.Entity.Pos.X, byPlayer.Entity.Pos.Y, byPlayer.Entity.Pos.Z)
            );
            CoreClientAPI.Network.GetChannel(CartographyTableConstants.CHANNEL_SEND_TO_PALANTIR).SendPacket(palantirTravel);
        }

        internal bool HasCartographyUploadSession(IPlayer byPlayer, BlockPos blockPos)
        {
            return activeSessions.ContainsKey(GetMapTransferSessionId(byPlayer, blockPos));
        }

        private static string GetMapTransferSessionId(IPlayer byPlayer, BlockPos blockPos)
        {
            return $"{blockPos}/{byPlayer.PlayerUID}";
        }

        internal bool StartCartographyUploadSession(CartographyAction action, IWorldAccessor world, IPlayer byPlayer, BlockPos blockPos, Block block, BlockEntityCartographyTable blockEntity)
        {
            string sessionId = GetMapTransferSessionId(byPlayer, blockPos);
            if (activeSessions.ContainsKey(sessionId))
            {
                KsCartographyTableModSystem.DebugLog(CoreClientAPI, $"session already exists");
                return false;
            }
            KsCartographyTableModSystem.ShowChatMessage(CoreClientAPI, byPlayer, CartographyTableLangCodes.SESSION_STARTED);
            KsCartographyTableModSystem.DebugLog(CoreClientAPI, $"starting new session");

            // Stage 2: fetch the pieces to upload in pages from the local map database
            // while the session runs, instead of loading them all into memory upfront.
            MapTransferSession session = null;
            List<FastVec2i> missingPositions = [];
            MapPiecePage RequestPage(ulong lastPosition, int limit)
            {
                MapWorker.Run(
                    blockPos,
                    playerMap => playerMap.GetPageFromSortedPositions(missingPositions, lastPosition, limit),
                    page => session.OnPageFetched(page),
                    () => AbortUpload(sessionId, session, blockEntity));
                return null; // delivered to the session later
            }
            session = new(byPlayer, block, blockPos, action, world, CoreClientAPI, RequestPage);
            activeSessions.Add(sessionId, session);
            blockEntity.SetWriting(true);

            // Small tables only share waypoints, which the server already knows.
            List<ulong> tablePieceIds = blockEntity.IsAdvanced ? [.. blockEntity.Map.ExploredAreasIds] : null;
            MapWorker.Run(
                blockPos,
                playerMap => tablePieceIds == null ? [] : playerMap.GetMissingMapPiecePositions(tablePieceIds),
                positions =>
                {
                    missingPositions = positions;
                    session.SendFirstBatch();
                },
                () => AbortUpload(sessionId, session, blockEntity));
            return true;
        }

        private void AbortUpload(string sessionId, MapTransferSession session, BlockEntityCartographyTable blockEntity)
        {
            if (activeSessions.Get(sessionId) == session)
            {
                activeSessions.Remove(sessionId);
                blockEntity.EndUse(session.Player);
            }
            session.Dispose();
        }

        internal bool ContinueCartographyUploadSession(IPlayer byPlayer, float secondsUsed, BlockPos blockPos)
        {
            string sessionId = GetMapTransferSessionId(byPlayer, blockPos);

            if (!activeSessions.ContainsKey(sessionId))
            {
                return false; // No session, end interaction
            }

            MapTransferSession session = activeSessions.Get(sessionId);

            if (session.IsComplete)
            {                                          
                return true; // Keep interaction alive, player still holding button
            }

            session.TrySendNextBatch();
            return true; // Always return true while player holds button
        }


        internal void EndCartographyUploadSession(IPlayer byPlayer, Block block,  BlockEntityCartographyTable blockEntity)
        {
            string sessionId = GetMapTransferSessionId(byPlayer, blockEntity.Pos);

            if (activeSessions.ContainsKey(sessionId))
            {
                MapTransferSession session = activeSessions.Get(sessionId);
                session.Dispose();
                activeSessions.Remove(sessionId);
            }
            blockEntity.EndUse(byPlayer);
            blockEntity.ClearRecentInteraction(byPlayer);
        }

        /// <summary>
        /// Stage 2: the server confirmed it absorbed an upload batch. Drives the next
        /// batch immediately, so uploads run as fast as the server can process them
        /// instead of crawling at a fixed timer pace.
        /// </summary>
        public void OnUploadAck(MapTransferAckPacket ack)
        {
            string sessionId = GetMapTransferSessionId(CoreClientAPI.World.Player, ack.BlockPos);
            if (activeSessions.TryGetValue(sessionId, out MapTransferSession session))
            {
                session.OnAckReceived();
            }
        }

        public void Dispose()
        {
            activeSessions.Values.Foreach((session) => session.Dispose());
            activeSessions.Clear();
            mapWorker?.Dispose();
        }
    }
}