using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Kaisentlaia.KsCartographyTableMod.API.Common;
using Kaisentlaia.KsCartographyTableMod.GameContent;
using ProtoBuf;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace Kaisentlaia.KsCartographyTableMod.API.Server
{
    public enum KctCommand
    {
        wipe
    }
	[ProtoContract]
	public class KctCommandPacket
	{
		[ProtoMember(1)]
		public KctCommand Command;

		[ProtoMember(2)]
		public bool DryRun;

		[ProtoMember(3)]
		public bool MapOnly;

		public KctCommandPacket() 
		{
		}

		public KctCommandPacket(KctCommand command, bool dryRun, bool mapOnly) 
		{
			Command = command;
            DryRun = dryRun;
            MapOnly = mapOnly;
		}
	}
	public class ServerCartographyService : IDisposable
	{
		readonly ICoreServerAPI CoreServerAPI;
		private readonly ServerWaypointManager serverWaypointManager;
		private readonly TableMapManager tableMapManager;
		WorldMapManager WorldMapManager;
		WaypointMapLayer waypointMapLayer;
        private readonly Dictionary<string, MapTransferSession> activeSessions = [];

        private readonly Dictionary<string, int> uploadedChunks = [];

        // Tables with an upload whose final batch has not arrived yet, by player uid.
        private readonly Dictionary<string, BlockPos> unfinishedUploads = [];

        // The last table each player started using, by player uid.
        private readonly Dictionary<string, BlockPos> lastUsedTables = [];

		readonly Dictionary<string, ServerMapDB> tableDBConnections = new Dictionary<string, ServerMapDB>();
        
        /// <summary>
        /// Opens the map of a table. Every table has its own database, named after an id
        /// saved with the table, so it follows the table when it is moved, turned or its
        /// quill is taken. Tables without an id yet get one here. Returns null if the
        /// database can't be opened.
        /// </summary>
        private ServerMapDB GetTableMapDB(BlockEntityCartographyTable blockEntity)
        {
            blockEntity.EnsureMap();
            string mapId = blockEntity.Map.MapId;
            string position = blockEntity.Pos.ToString();
            try
            {
                if (mapId == null)
                {
                    // Up to version 2.0.8 the databases were named after the block id, so
                    // equal tables shared one. Tables with saved data start with a copy.
                    List<string> oldMapPaths = blockEntity.Map.Empty ? [] : GetOldMapPaths(blockEntity.Block);
                    return CreateTableMapDB(blockEntity, position, oldMapPaths);
                }

                bool isMissing = !tableDBConnections.ContainsKey(mapId) && !File.Exists(GetMapPath(mapId));
                ServerMapDB mapDB = OpenMapDB(mapId);
                if (mapDB.TablePosition == null)
                {
                    mapDB.SetTablePosition(position);
                }
                if (mapDB.TablePosition != position)
                {
                    // The map belongs to another table: this one was duplicated, e.g. by
                    // copying the item in creative mode.
                    return CreateTableMapDB(blockEntity, position, [GetMapPath(mapId)]);
                }
                if (isMissing)
                {
                    ListMapContents(blockEntity, mapDB);
                    blockEntity.MarkDirty();
                }
                return mapDB;
            }
            catch (Exception ex)
            {
                CoreServerAPI.Logger.Error($"{CartographyTableConstants.MAP_EVENT} Failed to open the map database of the table at {position}: {ex}");
                return null;
            }
        }

        private string GetMapPath(string name)
        {
            return Path.Combine(GamePaths.DataPath, "ModData", CoreServerAPI.World.SavegameIdentifier, CartographyTableConstants.MOD_ID, name + ".db");
        }

        private ServerMapDB OpenMapDB(string mapId)
        {
            if (tableDBConnections.TryGetValue(mapId, out ServerMapDB openMapDB))
            {
                return openMapDB;
            }

            string mapPath = GetMapPath(mapId);
            GamePaths.EnsurePathExists(Path.GetDirectoryName(mapPath));
            KsCartographyTableModSystem.DebugLog(CoreServerAPI, $"Initializing map database at {mapPath}");
            ServerMapDB mapDB = new(CoreServerAPI);
            string error = null;
            mapDB.OpenOrCreate(mapPath, ref error, true, true, false);
            if (error != null)
            {
                mapDB.Dispose();
                throw new IOException(error);
            }
            tableDBConnections.Add(mapId, mapDB);
            return mapDB;
        }

        private ServerMapDB CreateTableMapDB(BlockEntityCartographyTable blockEntity, string position, List<string> mapsToCopy)
        {
            string mapId = Guid.NewGuid().ToString("N");
            try
            {
                ServerMapDB mapDB = OpenMapDB(mapId);
                foreach (string path in mapsToCopy)
                {
                    CoreServerAPI.Logger.Notification($"{CartographyTableConstants.MAP_EVENT} Copying map database {path} for the table at {position}");
                    mapDB.CopyFrom(path);
                }
                mapDB.SetTablePosition(position);

                if (!blockEntity.Map.Empty)
                {
                    ListMapContents(blockEntity, mapDB);
                }
                blockEntity.Map.MapId = mapId;
                blockEntity.MarkDirty();
                return mapDB;
            }
            catch
            {
                // Leave no partial copy behind: the table keeps its data and tries again.
                DeleteMapDB(mapId);
                throw;
            }
        }

        /// <summary>
        /// The databases an old table may have used: the one for its current block, and the
        /// one for the same block with or without the quill.
        /// </summary>
        private List<string> GetOldMapPaths(Block block)
        {
            List<string> paths = [GetMapPath(block.Id.ToString())];
            if (block.Variant["state"] is string state)
            {
                Block otherBlock = CoreServerAPI.World.GetBlock(block.CodeWithVariant("state", state == "filled" ? "empty" : "filled"));
                if (otherBlock != null)
                {
                    paths.Add(GetMapPath(otherBlock.Id.ToString()));
                }
            }
            return [.. paths.Where(File.Exists)];
        }

        /// <summary>
        /// Makes the table list what is really in its database. Players don't upload the
        /// pieces a table lists, so listing a missing one would make it unrecoverable.
        /// </summary>
        private static void ListMapContents(BlockEntityCartographyTable blockEntity, ServerMapDB mapDB)
        {
            blockEntity.UpdateMapExploredAreasIds(mapDB.GetKnownMapPieceIds(), markDirty: false);
            blockEntity.UpdateMapWaypointCount(mapDB.GetSharedWaypointsCount(), markDirty: false);
            blockEntity.SetPalantirWaypointPositions(mapDB.GetPalantirWaypointPositions(), markDirty: false);
        }

        private void DeleteMapDB(string mapId)
        {
            if (tableDBConnections.Remove(mapId, out ServerMapDB mapDB))
            {
                mapDB.Dispose();
            }
            File.Delete(GetMapPath(mapId));
        }

		public WaypointMapLayer WaypointMapLayer
		{
			get
			{
				if (waypointMapLayer == null)
				{
					WorldMapManager = CoreServerAPI.ModLoader.GetModSystem<WorldMapManager>();
					if (WorldMapManager != null)
					{
						waypointMapLayer = WorldMapManager.MapLayers.FirstOrDefault(ml => ml is WaypointMapLayer) as WaypointMapLayer;
					}
				}

				return waypointMapLayer;
			}
		}

		public ServerCartographyService(ICoreServerAPI ServerAPI)
		{
			CoreServerAPI = ServerAPI;

			tableMapManager = new TableMapManager(CoreServerAPI);
			serverWaypointManager = new ServerWaypointManager(CoreServerAPI);

			RegisterChannels();
		}

		public void RegisterChannels()
		{
			CoreServerAPI.Network.RegisterChannel(CartographyTableConstants.CHANNEL_UPLOAD_TO_SERVER)
				.RegisterMessageType<MapSyncPacket>()
				// Stage 2: acks sent to uploading clients once the server absorbed a batch.
				.RegisterMessageType<MapTransferAckPacket>()
				.SetMessageHandler<MapSyncPacket>(OnMapUploadRequest);

			CoreServerAPI.Network.RegisterChannel(CartographyTableConstants.CHANNEL_DOWNLOAD_TO_CLIENT)
				.RegisterMessageType<MapSyncPacket>()
				// Stage 2: acks sent by downloading clients once they absorbed a batch.
				.RegisterMessageType<MapTransferAckPacket>()
				.SetMessageHandler<MapTransferAckPacket>(OnDownloadAckFromClient);

			CoreServerAPI.Network.RegisterChannel(CartographyTableConstants.CHANNEL_COMMANDS)
				.RegisterMessageType<KctCommandPacket>()
				.SetMessageHandler<KctCommandPacket>(OnKctCommand);
		}

        private void OnKctCommand(IServerPlayer fromPlayer, KctCommandPacket packet)
        {
            switch (packet.Command)
            {
                case KctCommand.wipe:
                    WipeWaypoints(packet.DryRun, fromPlayer, packet.MapOnly);
                    break;
            }
        }

        private void OnUploadThreadStart()
        {
            
        }

        internal void OnMapUploadRequest(IServerPlayer fromPlayer, MapSyncPacket packet)
		{
            // Thread thread = TyronThreadPool.CreateDedicatedThread(new ThreadStart(OnUploadThreadStart), $"{CartographyTableConstants.MOD_ID}_{packet.BlockPos}");
            // thread.Start();
            if (!uploadedChunks.ContainsKey(fromPlayer.PlayerUID))
            {
                uploadedChunks[fromPlayer.PlayerUID] = 0;
            }
            uploadedChunks[fromPlayer.PlayerUID] += packet.Pieces.Count;

            BlockEntityCartographyTable blockEntity = (BlockEntityCartographyTable) CoreServerAPI.World.BlockAccessor.GetBlockEntity(packet.BlockPos);
            if (blockEntity == null)
            {
                CoreServerAPI.Logger.Error($"{CartographyTableConstants.MAP_EVENT} Cannot upload map for null blockentity!");
                return;
            }
            ServerMapDB mapDB = GetTableMapDB(blockEntity);
            if (mapDB == null)
            {
                CoreServerAPI.Logger.Error($"{CartographyTableConstants.MAP_EVENT} Error while initializing server mapDB!");
                return;
            }
            // A player who started at almost the same time as another may already have sent
            // some pieces: they are valid, so keep them without reserving the table.
            TryStartUse(fromPlayer, blockEntity, CartographyAction.UploadMap);
            if (blockEntity.IsAdvanced)
            {
                tableMapManager.UpdateMap(fromPlayer, packet, mapDB);
            }

            if (!packet.IsFinalBatch)
            {
                unfinishedUploads[fromPlayer.PlayerUID] = packet.BlockPos;

                // Stage 2: confirm to the client that the server absorbed this batch,
                // so it can send the next one (backpressure).
                if (packet.RequestAck)
                {
                    CoreServerAPI.Network.GetChannel(CartographyTableConstants.CHANNEL_UPLOAD_TO_SERVER)
                        .SendPacket(new MapTransferAckPacket(packet.BlockPos, packet.Pieces.Count), [fromPlayer]);
                }
                return;
            }

            unfinishedUploads.Remove(fromPlayer.PlayerUID);
            FinalizeUpload(packet, blockEntity, fromPlayer, mapDB);
		}

        /// <summary>
        /// Stage 2: a downloading client confirmed it absorbed a batch. Drives the next
        /// batch of that session immediately, so downloads run as fast as the client
        /// can absorb them (backpressure) instead of a fixed timer pace.
        /// </summary>
        internal void OnDownloadAckFromClient(IServerPlayer fromPlayer, MapTransferAckPacket ack)
        {
            if (activeSessions.TryGetValue(GetMapTransferSessionId(fromPlayer, ack.BlockPos), out MapTransferSession session) && !session.IsComplete)
            {
                session.OnAckReceived();
            }
        }

        private void FinalizeUpload(MapSyncPacket packet, BlockEntityCartographyTable blockEntity, IServerPlayer fromPlayer, ServerMapDB mapDB)
        {          
            var stopwatch = Settings.VerboseDebug ? System.Diagnostics.Stopwatch.StartNew() : null;

            // One-shot block entity refresh: the explored id list is taken from the
            // in-memory id cache (no database scan) and synchronized to clients once per
            // upload session, instead of after every packet. The individual state updates
            // below share a single MarkDirty, so one upload finalization causes exactly
            // one block entity synchronization.
            if (mapDB != null)
            {
                blockEntity.UpdateMapExploredAreasIds(mapDB.GetKnownMapPieceIds(), markDirty: false);
            }
            blockEntity.SetPlayerSyncToNow(fromPlayer, markDirty: false);

            double km2 = uploadedChunks.TryGetValue(fromPlayer.PlayerUID, out var chunkCount) ? chunkCount * 0.001024 : 0;
            uploadedChunks[fromPlayer.PlayerUID] = 0;
            WaypointSyncResult waypointResult = packet.IncludeWaypoints ? serverWaypointManager.UpdateTableWaypoints(fromPlayer, packet.BlockPos, mapDB) : new WaypointSyncResult(0,0,0,0);

            if (km2 == 0 && blockEntity.IsAdvanced)
            {
                KsCartographyTableModSystem.ShowChatMessage(CoreServerAPI, fromPlayer, CartographyTableLangCodes.TABLE_MAP_UP_TO_DATE);
            }  
            if (!waypointResult.Synced && packet.IncludeWaypoints)
            {
                if (waypointResult.Rejected > 0)
                {
                    KsCartographyTableModSystem.ShowChatMessage(CoreServerAPI, fromPlayer, CartographyTableLangCodes.PLAYER_WAYPOINTS_REJECTED, waypointResult.Rejected.ToString());
                    CoreServerAPI.SendIngameError(fromPlayer, "mapfailure", Lang.Get(CartographyTableLangCodes.FAILURE_UPDATE_FIRST));
                }
                else
                {
                    KsCartographyTableModSystem.ShowChatMessage(CoreServerAPI, fromPlayer, CartographyTableLangCodes.TABLE_WAYPOINTS_UP_TO_DATE);                    
                }
            }

            if (km2 == 0 && !waypointResult.Synced)
            {
                KsCartographyTableModSystem.DebugLog(CoreServerAPI, "Setting written to false and writing to false");
                blockEntity.SetWritten(false, markDirty: false);
                blockEntity.EndUse(fromPlayer, markDirty: false);
                blockEntity.MarkDirty();
                stopwatch?.Stop();
                KsCartographyTableModSystem.DebugLog(CoreServerAPI, $"[KCT Perf] Finalized upload: knownPieces={(mapDB?.KnownMapPieceCount ?? 0)} markDirtyCalls=1 durationMs={(stopwatch?.Elapsed.TotalMilliseconds ?? 0):F1}");
                return;
            }

            if (km2 > 0 && blockEntity.IsAdvanced)
            {
                KsCartographyTableModSystem.DebugLog(CoreServerAPI, "Setting written to true");
                blockEntity.SetWritten(true, markDirty: false);
                KsCartographyTableModSystem.ShowChatMessage(CoreServerAPI, fromPlayer, CartographyTableLangCodes.TABLE_MAP_UPDATED, $"{km2:F1}");
            }
            if (waypointResult.Synced)
            {
                KsCartographyTableModSystem.DebugLog(CoreServerAPI, "Setting written to true");
                blockEntity.SetWritten(true, markDirty: false);
                if (waypointResult.Added > 0)
                {
                    KsCartographyTableModSystem.ShowChatMessage(CoreServerAPI, fromPlayer, CartographyTableLangCodes.TABLE_WAYPOINTS_ADDED, waypointResult.Added.ToString());
                }
                if (waypointResult.Edited > 0)
                {
                    KsCartographyTableModSystem.ShowChatMessage(CoreServerAPI, fromPlayer, CartographyTableLangCodes.TABLE_WAYPOINTS_EDITED, waypointResult.Edited.ToString());
                }
                if (waypointResult.Deleted > 0)
                {
                    KsCartographyTableModSystem.ShowChatMessage(CoreServerAPI, fromPlayer, CartographyTableLangCodes.TABLE_WAYPOINTS_DELETED, waypointResult.Deleted.ToString());
                }
            }
            KsCartographyTableModSystem.DebugLog(CoreServerAPI, "Setting writing to false");
            blockEntity.EndUse(fromPlayer, markDirty: false);
            blockEntity.UpdateMapWaypointCount(mapDB.GetSharedWaypointsCount(), markDirty: false);
            blockEntity.SetPalantirWaypointPositions(mapDB.GetPalantirWaypointPositions(), markDirty: false);
            blockEntity.MarkDirty();
            stopwatch?.Stop();
            KsCartographyTableModSystem.DebugLog(CoreServerAPI, $"[KCT Perf] Finalized upload: knownPieces={(mapDB?.KnownMapPieceCount ?? 0)} markDirtyCalls=1 durationMs={(stopwatch?.Elapsed.TotalMilliseconds ?? 0):F1}");
        }

		public void WipeTableMap(Block block, IPlayer byPlayer, BlockEntityCartographyTable blockEntity)
		{
            bool hadData = false;
            ServerMapDB mapDB = GetTableMapDB(blockEntity);
            KsCartographyTableModSystem.DebugLog(CoreServerAPI, $"WipeTableMap blockId {block.Id} has mapDb {mapDB != null}");

            if (mapDB != null)
            {
                hadData = mapDB.GetMapPieceCount() > 0 || mapDB.GetSharedWaypointsCount() > 0;
                if (hadData)
                {
                    KsCartographyTableModSystem.DebugLog(CoreServerAPI, "map had data, wiping");
                    mapDB.Wipe();
                }
            }
			if (hadData)
			{
                KsCartographyTableModSystem.ShowChatMessage(CoreServerAPI, byPlayer, CartographyTableLangCodes.TABLE_MAP_WIPED);
			}
            blockEntity.UpdateMapWaypointCount(0);
            blockEntity.UpdateMapExploredAreasIds([]);
            blockEntity.EndUse(byPlayer);
		}

        /// <summary>
        /// Deletes the map of a table that is being destroyed.
        /// </summary>
        public void CleanupMapData(BlockEntityCartographyTable blockEntity)
        {
            // Must happen before closing the database, the downloads still read from it.
            EndDownloadSessions(session => session.Position.Equals(blockEntity.Pos));

            if (IsMapOwner(blockEntity, out _))
            {
                DeleteMapDB(blockEntity.Map.MapId);
            }

            // The table may still drop as an item, which must not list the deleted map.
            blockEntity.EnsureMap();
            blockEntity.Map.MapId = null;
            blockEntity.UpdateMapExploredAreasIds([], markDirty: false);
            blockEntity.UpdateMapWaypointCount(0, markDirty: false);
            blockEntity.SetPalantirWaypointPositions([], markDirty: false);
        }

        /// <summary>
        /// Lets a table that is being picked up keep its map wherever it is placed next.
        /// </summary>
        public void ReleaseMapData(BlockEntityCartographyTable blockEntity)
        {
            if (IsMapOwner(blockEntity, out ServerMapDB mapDB))
            {
                mapDB.SetTablePosition(null);
            }
        }

        /// <summary>
        /// False for tables that have no map of their own yet: the ones never used since
        /// they were placed, and duplicates still pointing to the map of the original.
        /// </summary>
        private bool IsMapOwner(BlockEntityCartographyTable blockEntity, out ServerMapDB mapDB)
        {
            mapDB = null;
            string mapId = blockEntity.Map?.MapId;
            if (mapId == null || !File.Exists(GetMapPath(mapId)))
            {
                return false;
            }
            try
            {
                mapDB = OpenMapDB(mapId);
                return mapDB.TablePosition == blockEntity.Pos.ToString();
            }
            catch (Exception ex)
            {
                CoreServerAPI.Logger.Error($"{CartographyTableConstants.MAP_EVENT} Failed to open the map database of the table at {blockEntity.Pos}: {ex}");
                return false;
            }
        }

		public void MarkWaypointDeleted(IServerPlayer fromPlayer, int index)
		{
			var playerWaypoints = WaypointMapLayer.Waypoints
				.Where(p => p.OwningPlayerUid == fromPlayer.PlayerUID)
				.ToList();

			if (index < 0 || index >= playerWaypoints.Count)
			{
				return;
			}

			Waypoint deletedWaypoint = playerWaypoints[index];
			serverWaypointManager.AddDeletedWaypointId(deletedWaypoint, fromPlayer);
		}

        public TextCommandResult WipeWaypoints(bool dryRun, IServerPlayer player, bool mapOnly)
		{
			return serverWaypointManager.ClearAllWaypoints(dryRun, player, mapOnly);
		}

        public void Dispose()
        {
            try
            {
                var connections = tableDBConnections.Values.ToList();
                tableDBConnections.Clear();
                foreach (var connection in connections)
                {
                    try
                    {
                        connection?.Close();
                        connection?.Dispose();
                    }
                    catch (Exception ex)
                    {
                        CoreServerAPI.Logger.Error("Error disposing map database: {0}", ex);
                    }
                }
            }
            catch (InvalidOperationException)
            {
                tableDBConnections.Clear();
                CoreServerAPI.Logger.Warning("Map database connections were modified during disposal; some SQLite connections may not have been closed cleanly.");
            }
        }

        internal bool HasCartographyDownloadSession(IPlayer byPlayer, BlockPos blockPos)
        {
            return activeSessions.ContainsKey(GetMapTransferSessionId(byPlayer, blockPos));
        }

        internal bool StartCartographyDownloadSession(CartographyAction action, IWorldAccessor world, IPlayer forPlayer, Block block, BlockPos blockPos, BlockEntityCartographyTable blockEntity)
        {
            string sessionId = GetMapTransferSessionId(forPlayer, blockPos);
            if (activeSessions.Get(sessionId) != null)
            {
                return false;
            }
            ServerMapDB mapDB = GetTableMapDB(blockEntity);
            if (mapDB == null)
            {
                return false;
            }
            if (!TryStartUse(forPlayer, blockEntity, CartographyAction.DownloadMap))
            {
                return false;
            }
            KsCartographyTableModSystem.ShowChatMessage(CoreServerAPI, forPlayer, CartographyTableLangCodes.SESSION_STARTED);

            // Stage 2: fetch the pieces to download in pages from the database while
            // the session runs. The previous code loaded every piece the player has
            // not downloaded yet into memory here, which on a large table (450k+
            // pieces) stalled the server for the duration of a full-database read
            // and allocated over a gigabyte of RAM at session start.
            MapTransferSession session;
            if (blockEntity.IsAdvanced)
            {
                ServerMapDB db = mapDB;
                IPlayer player = forPlayer;
                MapPiecePageFetcher pageFetcher = (lastPosition, limit) => db.GetNewMapPiecesForPlayerPage(player, lastPosition, limit);
                WaypointSyncResult waypointSyncResult = Settings.WaypointDownload ? serverWaypointManager.UpdatePlayerWaypoints(forPlayer, blockEntity, mapDB) : new WaypointSyncResult(0,0,0,0);
                session = new MapTransferSession(forPlayer, block, blockPos, action, world, CoreServerAPI, pageFetcher, MapTransferSession.DefaultPageSize, waypointSyncResult, mapDB);
            }
            else
            {
                WaypointSyncResult waypointSyncResult = Settings.WaypointDownload ? serverWaypointManager.UpdatePlayerWaypoints(forPlayer, blockEntity, mapDB) : new WaypointSyncResult(0,0,0,0);
                session = new MapTransferSession(forPlayer, block, blockPos, action, world, [], CoreServerAPI, waypointSyncResult, mapDB);
            }
            activeSessions.Add(sessionId, session);
            session.SendFirstBatch();
            return true;
        }

        internal bool ContinueCartographyDownloadSession(IPlayer byPlayer, float secondsUsed, Block block, BlockEntityCartographyTable blockEntity)
        {
            string sessionId = GetMapTransferSessionId(byPlayer, blockEntity.Pos);

            if (!activeSessions.ContainsKey(sessionId))
            {
                return false; // No session, end interaction
            }

            MapTransferSession session = activeSessions.Get(sessionId);

            if (session.IsComplete)
            {
                if (!blockEntity.IsUsedByAnother(byPlayer.PlayerUID))
                {
                    blockEntity.SetWritten(session.HasSentData());
                    blockEntity.EndUse(byPlayer);
                }
                return true; // Keep interaction alive, player still holding button
            }

            TryStartUse(byPlayer, blockEntity, CartographyAction.DownloadMap);
            session.TrySendNextBatch();
            return true; // Always return true while player holds button
        }

        internal void EndCartographyDownloadSession(IPlayer byPlayer, Block block, BlockEntityCartographyTable blockEntity)
        {
            MapTransferSession session = GetMapTransferSession(byPlayer, blockEntity.Pos);

            if (session != null)
            {
                session.Dispose();
                activeSessions.Remove(GetMapTransferSessionId(byPlayer, blockEntity.Pos));
            }
            blockEntity.EndUse(byPlayer);
            blockEntity.ClearRecentInteraction(byPlayer);
        }

        internal static string GetMapTransferSessionId(IPlayer byPlayer, BlockPos blockPos)
        {
            return $"{blockPos}/{byPlayer.PlayerUID}";
        }

        internal MapTransferSession GetMapTransferSession(IPlayer byPlayer, BlockPos blockPos)
        {
            return activeSessions.Get(GetMapTransferSessionId(byPlayer, blockPos));
        }

        /// <summary>
        /// Brings the table up to date when a player disconnects before sending the final
        /// batch of an upload: the pieces received so far are already in the database, so
        /// the table must list them or the next upload would send them all again.
        /// Waypoints and the player's last sync are left alone, the upload did not finish.
        /// </summary>
        private void CleanupUnfinishedUpload(IServerPlayer player)
        {
            uploadedChunks.Remove(player.PlayerUID);
            if (!unfinishedUploads.Remove(player.PlayerUID, out BlockPos blockPos))
            {
                return;
            }

            if (CoreServerAPI.World.BlockAccessor.GetBlockEntity(blockPos) is not BlockEntityCartographyTable blockEntity)
            {
                return;
            }

            ServerMapDB mapDB = blockEntity.IsAdvanced ? GetTableMapDB(blockEntity) : null;
            if (mapDB != null)
            {
                blockEntity.UpdateMapExploredAreasIds(mapDB.GetKnownMapPieceIds(), markDirty: false);
            }
            blockEntity.EndUse(player, markDirty: false);
            blockEntity.MarkDirty();
        }

        /// <summary>
        /// Reserves a table for a player, unless another one is using it.
        /// </summary>
        internal bool TryStartUse(IPlayer player, BlockEntityCartographyTable blockEntity, CartographyAction action)
        {
            if (!blockEntity.TryStartUse(player, action))
            {
                return false;
            }
            lastUsedTables[player.PlayerUID] = blockEntity.Pos;
            return true;
        }

        internal void CleanupPlayerSessions(IServerPlayer player)
        {
            try
            {
                CleanupUnfinishedUpload(player);
            }
            catch (Exception ex)
            {
                CoreServerAPI.Logger.Error($"{CartographyTableConstants.MAP_EVENT} Error cleaning up upload for player {player.PlayerUID}: {ex}");
            }

            EndDownloadSessions(session => session.Player.PlayerUID == player.PlayerUID);

            if (lastUsedTables.Remove(player.PlayerUID, out BlockPos blockPos)
                && CoreServerAPI.World.BlockAccessor.GetBlockEntity(blockPos) is BlockEntityCartographyTable blockEntity)
            {
                blockEntity.EndUse(player);
            }
        }

        /// <summary>
        /// Ends the matching downloads before their players release the button. Each player
        /// is sent the final batch, so their client can finalize what it received.
        /// </summary>
        private void EndDownloadSessions(System.Func<MapTransferSession, bool> matches)
        {
            foreach (var (key, session) in activeSessions.Where(entry => matches(entry.Value)).ToList())
            {
                activeSessions.Remove(key);
                try
                {
                    session.Dispose();
                }
                catch (Exception ex)
                {
                    CoreServerAPI.Logger.Error($"{CartographyTableConstants.MAP_EVENT} Error cleaning up session for player {session.Player.PlayerUID}: {ex}");
                }
            }
        }
    }
}