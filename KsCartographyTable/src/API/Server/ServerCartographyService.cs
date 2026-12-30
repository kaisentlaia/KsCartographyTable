using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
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

        // Tables whose map is being wiped.
        private readonly HashSet<BlockEntityCartographyTable> tablesBeingWiped = [];

        private readonly ConditionalWeakTable<BlockEntityCartographyTable, TableMapKey> tableMapKeys = [];

        // How long a stopping server waits for the maps to be saved.
        private const int STOP_TIMEOUT_MS = 60000;

        // Does all the work on the map databases, one job at a time and in order, so that
        // the main thread never waits for them.
        private readonly SerialDatabaseWorker<TableMapStorage> mapWorker;
        private volatile bool isStopping;

        /// <summary> True until the results of all the queued work were handled. </summary>
        internal bool HasPendingMapWork => mapWorker.OutstandingJobs > 0;

        private SerialDatabaseWorker<TableMapStorage> StartMapWorker()
        {
            string folder = Path.Combine(GamePaths.DataPath, "ModData", CoreServerAPI.World.SavegameIdentifier, CartographyTableConstants.MOD_ID);
            // The waypoint positions are saved as text, so both threads must format numbers
            // in the same way.
            CultureInfo culture = CultureInfo.CurrentCulture;
            return new SerialDatabaseWorker<TableMapStorage>(
                () =>
                {
                    CultureInfo.CurrentCulture = culture;
                    return new TableMapStorage(CoreServerAPI, folder);
                },
                callback =>
                {
                    if (!isStopping)
                    {
                        CoreServerAPI.Event.EnqueueMainThreadTask(callback, CartographyTableConstants.MOD_ID);
                    }
                },
                // Acks already limit how much the players can queue, and work that keeps
                // the maps consistent must never be refused.
                maximumJobs: int.MaxValue,
                maximumBytes: long.MaxValue);
        }

        /// <summary>
        /// Queues work on the map databases. onDone and onError run on the main thread.
        /// </summary>
        private void RunInBackground<TResult>(BlockPos position, System.Func<TableMapStorage, TResult> work, Action<TResult> onDone, Action onError = null)
        {
            void Handle(Action handler)
            {
                try
                {
                    handler?.Invoke();
                }
                catch (Exception ex)
                {
                    CoreServerAPI.Logger.Error($"{CartographyTableConstants.MAP_EVENT} Failed to handle the result of map work for the table at {position}: {ex}");
                }
            }

            mapWorker.TryEnqueue(
                work,
                result => Handle(() => onDone?.Invoke(result)),
                error =>
                {
                    CoreServerAPI.Logger.Error($"{CartographyTableConstants.MAP_EVENT} Map work failed for the table at {position}: {error}");
                    Handle(onError);
                });
        }

        /// <summary>
        /// Queues work on the map of a table. work runs on the worker, and must not touch the
        /// block entity. onDone and onFailed run on the main thread; if the table was
        /// removed in the meantime only onFailed does.
        /// </summary>
        private void RunOnTableMap<TResult>(BlockEntityCartographyTable blockEntity, System.Func<ServerMapDB, TResult> work, Action<TResult> onDone = null, Action onFailed = null)
        {
            TableMapRequest request = MakeMapRequest(blockEntity);
            RunInBackground(
                blockEntity.Pos,
                maps =>
                {
                    ServerMapDB mapDB = maps.Open(request, out TableMapUpdate update);
                    try
                    {
                        return (update, result: work(mapDB), error: (Exception)null);
                    }
                    catch (Exception ex)
                    {
                        // The table must learn about its new map even if the work failed.
                        return (update, result: default(TResult), error: ex);
                    }
                },
                outcome =>
                {
                    if (!tableMapKeys.TryGetValue(blockEntity, out TableMapKey currentKey) || currentKey != request.Key)
                    {
                        onFailed?.Invoke();
                        return;
                    }
                    if (outcome.update != null)
                    {
                        blockEntity.Map.MapId = outcome.update.MapId;
                        if (outcome.update.Contents != null)
                        {
                            ListMapContents(blockEntity, outcome.update.Contents);
                        }
                        blockEntity.MarkDirty();
                    }
                    if (outcome.error != null)
                    {
                        CoreServerAPI.Logger.Error($"{CartographyTableConstants.MAP_EVENT} Map work failed for the table at {blockEntity.Pos}: {outcome.error}");
                        onFailed?.Invoke();
                        return;
                    }
                    onDone?.Invoke(outcome.result);
                },
                onFailed);
        }

        private TableMapRequest MakeMapRequest(BlockEntityCartographyTable blockEntity)
        {
            blockEntity.EnsureMap();
            CartographyMap map = blockEntity.Map;
            return new TableMapRequest(
                tableMapKeys.GetValue(blockEntity, _ => new TableMapKey()),
                map.MapId,
                blockEntity.Pos.ToString(),
                map.Empty,
                map.MapId == null && !map.Empty ? GetOldMapNames(blockEntity.Block) : []);
        }

        /// <summary>
        /// The databases an old table may have used: the one for its current block, and the
        /// one for the same block with or without the quill.
        /// </summary>
        private List<string> GetOldMapNames(Block block)
        {
            List<string> names = [block.Id.ToString()];
            if (block.Variant["state"] is string state)
            {
                Block otherBlock = CoreServerAPI.World.GetBlock(block.CodeWithVariant("state", state == "filled" ? "empty" : "filled"));
                if (otherBlock != null)
                {
                    names.Add(otherBlock.Id.ToString());
                }
            }
            return names;
        }

        private static void ListMapContents(BlockEntityCartographyTable blockEntity, TableMapContents contents)
        {
            blockEntity.UpdateMapExploredAreasIds(contents.PieceIds, markDirty: false);
            blockEntity.UpdateMapWaypointCount(contents.WaypointCount, markDirty: false);
            blockEntity.SetPalantirWaypointPositions(contents.PalantirWaypoints, markDirty: false);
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
			mapWorker = StartMapWorker();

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

        internal void OnMapUploadRequest(IServerPlayer fromPlayer, MapSyncPacket packet)
		{
            BlockEntityCartographyTable blockEntity = (BlockEntityCartographyTable) CoreServerAPI.World.BlockAccessor.GetBlockEntity(packet.BlockPos);
            if (blockEntity == null)
            {
                CoreServerAPI.Logger.Error($"{CartographyTableConstants.MAP_EVENT} Cannot upload map for null blockentity!");
                return;
            }
            // A player who started at almost the same time as another may already have sent
            // some pieces: they are valid, so keep them without reserving the table.
            TryStartUse(fromPlayer, blockEntity, CartographyAction.UploadMap);

            if (packet.IsFinalBatch)
            {
                unfinishedUploads.Remove(fromPlayer.PlayerUID);
                FinalizeUpload(packet, blockEntity, fromPlayer);
                return;
            }

            unfinishedUploads[fromPlayer.PlayerUID] = packet.BlockPos;
            bool isAdvanced = blockEntity.IsAdvanced;
            RunOnTableMap(
                blockEntity,
                mapDB =>
                {
                    if (isAdvanced)
                    {
                        tableMapManager.UpdateMap(fromPlayer, packet, mapDB);
                    }
                    return true;
                },
                _ =>
                {
                    CountUploadedChunks(fromPlayer, packet);

                    // Stage 2: confirm to the client that the server saved this batch, so it
                    // can send the next one (backpressure).
                    if (packet.RequestAck)
                    {
                        CoreServerAPI.Network.GetChannel(CartographyTableConstants.CHANNEL_UPLOAD_TO_SERVER)
                            .SendPacket(new MapTransferAckPacket(packet.BlockPos, packet.Pieces.Count), [fromPlayer]);
                    }
                });
		}

        private void CountUploadedChunks(IServerPlayer fromPlayer, MapSyncPacket packet)
        {
            uploadedChunks[fromPlayer.PlayerUID] = uploadedChunks.GetValueOrDefault(fromPlayer.PlayerUID) + packet.Pieces.Count;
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

        private void FinalizeUpload(MapSyncPacket packet, BlockEntityCartographyTable blockEntity, IServerPlayer fromPlayer)
        {
            blockEntity.SetPlayerSyncToNow(fromPlayer, markDirty: false);
            WaypointSnapshot waypoints = packet.IncludeWaypoints ? serverWaypointManager.TakeSnapshot(fromPlayer, blockEntity) : null;
            bool isAdvanced = blockEntity.IsAdvanced;
            RunOnTableMap(
                blockEntity,
                mapDB =>
                {
                    if (isAdvanced)
                    {
                        tableMapManager.UpdateMap(fromPlayer, packet, mapDB);
                    }
                    WaypointSyncResult waypointResult = waypoints == null ? new WaypointSyncResult(0,0,0,0) : serverWaypointManager.UpdateTableWaypoints(waypoints, mapDB);
                    return (waypointResult, contents: TableMapContents.Read(mapDB));
                },
                saved =>
                {
                    CountUploadedChunks(fromPlayer, packet);
                    OnUploadSaved(packet, blockEntity, fromPlayer, saved.waypointResult, saved.contents);
                },
                () =>
                {
                    uploadedChunks.Remove(fromPlayer.PlayerUID);
                    blockEntity.EndUse(fromPlayer);
                });
        }

        private void OnUploadSaved(MapSyncPacket packet, BlockEntityCartographyTable blockEntity, IServerPlayer fromPlayer, WaypointSyncResult waypointResult, TableMapContents contents)
        {
            var stopwatch = Settings.VerboseDebug ? System.Diagnostics.Stopwatch.StartNew() : null;

            // One-shot block entity refresh: the explored id list is taken from the
            // in-memory id cache (no database scan) and synchronized to clients once per
            // upload session, instead of after every packet. The individual state updates
            // below share a single MarkDirty, so one upload finalization causes exactly
            // one block entity synchronization.
            blockEntity.UpdateMapExploredAreasIds(contents.PieceIds, markDirty: false);

            uploadedChunks.Remove(fromPlayer.PlayerUID, out int chunkCount);
            double km2 = chunkCount * 0.001024;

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
                KsCartographyTableModSystem.DebugLog(CoreServerAPI, $"[KCT Perf] Finalized upload: knownPieces={contents.PieceIds.Count} markDirtyCalls=1 durationMs={(stopwatch?.Elapsed.TotalMilliseconds ?? 0):F1}");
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
            blockEntity.UpdateMapWaypointCount(contents.WaypointCount, markDirty: false);
            blockEntity.SetPalantirWaypointPositions(contents.PalantirWaypoints, markDirty: false);
            blockEntity.MarkDirty();
            stopwatch?.Stop();
            KsCartographyTableModSystem.DebugLog(CoreServerAPI, $"[KCT Perf] Finalized upload: knownPieces={contents.PieceIds.Count} markDirtyCalls=1 durationMs={(stopwatch?.Elapsed.TotalMilliseconds ?? 0):F1}");
        }

		public void WipeTableMap(Block block, IPlayer byPlayer, BlockEntityCartographyTable blockEntity)
		{
            // The game keeps asking until the table is empty.
            if (!tablesBeingWiped.Add(blockEntity))
            {
                return;
            }
            KsCartographyTableModSystem.DebugLog(CoreServerAPI, $"WipeTableMap blockId {block.Id}");
            RunOnTableMap(
                blockEntity,
                mapDB =>
                {
                    bool hadData = mapDB.GetMapPieceCount() > 0 || mapDB.GetSharedWaypointsCount() > 0;
                    if (hadData)
                    {
                        KsCartographyTableModSystem.DebugLog(CoreServerAPI, "map had data, wiping");
                        mapDB.Wipe();
                    }
                    return hadData;
                },
                hadData =>
                {
                    tablesBeingWiped.Remove(blockEntity);
                    if (hadData)
                    {
                        KsCartographyTableModSystem.ShowChatMessage(CoreServerAPI, byPlayer, CartographyTableLangCodes.TABLE_MAP_WIPED);
                    }
                    blockEntity.UpdateMapWaypointCount(0, markDirty: false);
                    blockEntity.UpdateMapExploredAreasIds([], markDirty: false);
                    blockEntity.EndUse(byPlayer, markDirty: false);
                    blockEntity.MarkDirty();
                },
                () =>
                {
                    tablesBeingWiped.Remove(blockEntity);
                    blockEntity.EndUse(byPlayer);
                });
		}

        /// <summary>
        /// Deletes the map of a table that is being destroyed.
        /// </summary>
        public void CleanupMapData(BlockEntityCartographyTable blockEntity)
        {
            EndDownloadSessions(session => session.Position.Equals(blockEntity.Pos));

            // Runs after the work already queued for this table.
            TableMapRequest request = MakeMapRequest(blockEntity);
            tableMapKeys.Remove(blockEntity);
            RunInBackground<object>(blockEntity.Pos, maps =>
            {
                maps.Delete(request);
                return null;
            }, onDone: null);

            // The table may still drop as an item, which must not list the deleted map.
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
            TableMapRequest request = MakeMapRequest(blockEntity);
            tableMapKeys.Remove(blockEntity);
            RunInBackground<object>(blockEntity.Pos, maps =>
            {
                maps.Release(request);
                return null;
            }, onDone: null);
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
            // Finish saving before the server stops. The results can't be handled anymore.
            isStopping = true;
            mapWorker.Complete();
            try
            {
                if (!mapWorker.Completion.Wait(STOP_TIMEOUT_MS))
                {
                    CoreServerAPI.Logger.Error($"{CartographyTableConstants.MAP_EVENT} Some map data could not be saved in time before stopping.");
                }
            }
            catch (AggregateException ex)
            {
                CoreServerAPI.Logger.Error($"{CartographyTableConstants.MAP_EVENT} Error while closing the map databases: {ex}");
            }
            mapWorker.Dispose();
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
            MapTransferSession session = null;
            WaypointSyncResult noWaypoints = new(0,0,0,0);
            if (blockEntity.IsAdvanced)
            {
                MapPiecePage RequestPage(ulong lastPosition, int limit)
                {
                    RunOnTableMap(
                        blockEntity,
                        mapDB => mapDB.GetNewMapPiecesForPlayerPage(forPlayer, lastPosition, limit),
                        page => session.OnPageFetched(page),
                        () => AbortDownload(sessionId, session, blockEntity));
                    return null; // delivered to the session later
                }
                void MarkAsDownloaded(Dictionary<FastVec2i, MapPieceDB> pieces)
                {
                    RunOnTableMap(blockEntity, mapDB =>
                    {
                        mapDB.SetMapPiecesForPlayer(pieces, forPlayer);
                        return true;
                    });
                }
                session = new MapTransferSession(forPlayer, block, blockPos, action, world, CoreServerAPI, RequestPage, MapTransferSession.DefaultPageSize, noWaypoints, MarkAsDownloaded);
            }
            else
            {
                session = new MapTransferSession(forPlayer, block, blockPos, action, world, [], CoreServerAPI, noWaypoints);
            }
            activeSessions.Add(sessionId, session);

            // The session exists right away, so the table stays in use while its map is
            // opened, and starts sending when the waypoints are ready.
            WaypointSnapshot waypoints = Settings.WaypointDownload ? serverWaypointManager.TakeSnapshot(forPlayer, blockEntity) : null;
            RunOnTableMap(
                blockEntity,
                mapDB => waypoints == null ? null : serverWaypointManager.GetPlayerChanges(waypoints, mapDB),
                changes =>
                {
                    if (session.IsComplete)
                    {
                        return; // the player disconnected
                    }
                    if (changes != null)
                    {
                        session.WaypointSyncResult = serverWaypointManager.UpdatePlayerWaypoints(forPlayer, changes);
                    }
                    session.SendFirstBatch();
                },
                () => AbortDownload(sessionId, session, blockEntity));
            return true;
        }

        private void AbortDownload(string sessionId, MapTransferSession session, BlockEntityCartographyTable blockEntity)
        {
            if (activeSessions.Get(sessionId) == session)
            {
                activeSessions.Remove(sessionId);
                blockEntity.EndUse(session.Player);
            }
            session.Dispose();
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
            if (!unfinishedUploads.Remove(player.PlayerUID, out BlockPos blockPos))
            {
                return;
            }

            if (CoreServerAPI.World.BlockAccessor.GetBlockEntity(blockPos) is not BlockEntityCartographyTable blockEntity)
            {
                uploadedChunks.Remove(player.PlayerUID);
                return;
            }

            // Queued after the batches still being saved, so it lists and counts them too.
            bool isAdvanced = blockEntity.IsAdvanced;
            RunOnTableMap(
                blockEntity,
                mapDB => isAdvanced ? mapDB.GetKnownMapPieceIds() : null,
                pieceIds =>
                {
                    uploadedChunks.Remove(player.PlayerUID);
                    if (pieceIds != null)
                    {
                        blockEntity.UpdateMapExploredAreasIds(pieceIds);
                    }
                },
                () => uploadedChunks.Remove(player.PlayerUID));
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

            foreach (MapTransferSession session in activeSessions.Values.Where(session => session.Player.PlayerUID == player.PlayerUID && !session.HasStarted))
            {
                session.IsComplete = true; // nobody is left to send anything to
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