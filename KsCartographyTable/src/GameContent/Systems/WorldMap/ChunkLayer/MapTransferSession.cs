using System;
using System.Collections.Generic;
using Kaisentlaia.KsCartographyTableMod.API.Common;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace Kaisentlaia.KsCartographyTableMod.GameContent
{
    /// <summary>
    /// One page of map pieces, fetched lazily while a transfer session runs.
    /// LastPosition is the keyset cursor (chunk index of the last piece in the page),
    /// used to fetch the next page.
    /// </summary>
    public sealed class MapPiecePage
    {
        public Dictionary<FastVec2i, MapPieceDB> Pieces { get; }
        public ulong LastPosition { get; }
        public bool HasMore { get; }

        public MapPiecePage(Dictionary<FastVec2i, MapPieceDB> pieces, ulong lastPosition, bool hasMore)
        {
            Pieces = pieces;
            LastPosition = lastPosition;
            HasMore = hasMore;
        }
    }

    /// <summary>
    /// Fetches the next page of map pieces after the given keyset cursor position.
    /// </summary>
    public delegate MapPiecePage MapPiecePageFetcher(ulong lastPosition, int limit);

    public class MapTransferSession
    {
        /// <summary> Default number of map pieces fetched per page in paged sessions. </summary>
        public const int DefaultPageSize = 512;

        /// <summary>
        /// How long a session waits for the ack of a sent batch before assuming the peer
        /// is an older mod version (or the ack was lost) and falling back to
        /// Settings.PacketDelay timer pacing.
        /// </summary>
        public const double AckFallbackSeconds = 2.0;

        public IPlayer Player { get; }
        public Block Block { get; }
        public BlockPos Position { get; }
        public CartographyAction Action { get; }
        public IWorldAccessor World { get; }
        public ICoreAPI Api { get; }
        public WaypointSyncResult WaypointSyncResult { get; }
        public Dictionary<FastVec2i, MapPieceDB> MapPieces { get; private set; }
        public ServerMapDB MapDB { get; private set; }
        public int SentChunkCount { get; private set; }

        public bool IsComplete { get; set; }

        /// <summary> True while batches are in flight awaiting their acks. </summary>
        public bool IsAwaitingAck => unackedBatches > 0;

        /// <summary> Number of batches sent but not yet acknowledged. </summary>
        public int UnackedBatches => unackedBatches;

        /// <summary> True once the peer failed to ack at all and timer pacing took over. </summary>
        public bool IsAckFlowBroken => ackFlowBroken;

        private Queue<Dictionary<FastVec2i, MapPieceDB>> remainingBatches;
        private readonly MapPiecePageFetcher pageFetcher;
        private readonly int pageSize;
        private readonly bool requestAck;
        private ulong lastPagePosition;
        private bool pagesExhausted;
        private int unackedBatches;
        private bool hasReceivedAck;
        private bool ackFlowBroken;
        private string channel;
        private double lastSendTime;
        private long? firstSendElapsedMs;

        /// <summary>
        /// Creates a session over pieces that are already fully in memory (small sets).
        /// </summary>
        public MapTransferSession(
            IPlayer player,
            Block block,
            BlockPos position,
            CartographyAction action,
            IWorldAccessor world,
            Dictionary<FastVec2i, MapPieceDB> mapPieces,
            ICoreAPI api,
            WaypointSyncResult waypointSyncResult = null, // added only for download sessions
            ServerMapDB mapDB = null // added only for download sessions
        )
        {
            Player = player;
            Block = block;
            Position = position;
            Action = action;
            World = world;
            Api = api;
            MapPieces = mapPieces;
            channel = action == CartographyAction.DownloadMap ? CartographyTableConstants.CHANNEL_DOWNLOAD_TO_CLIENT : CartographyTableConstants.CHANNEL_UPLOAD_TO_SERVER;
            WaypointSyncResult = waypointSyncResult;
            MapDB = mapDB;
            SentChunkCount = 0;
            pageFetcher = null;
            pageSize = 0;
            requestAck = false;
        }

        /// <summary>
        /// Creates a paged session: pieces are fetched lazily through pageFetcher while
        /// the transfer runs, so neither side ever holds the whole map in memory. Each
        /// batch requests an ack from the receiving side (backpressure): the next batch
        /// is only sent once the previous one was processed. Peers on older mod
        /// versions never ack, which the session detects after AckFallbackSeconds and
        /// falls back to Settings.PacketDelay timer pacing.
        /// </summary>
        public MapTransferSession(
            IPlayer player,
            Block block,
            BlockPos position,
            CartographyAction action,
            IWorldAccessor world,
            ICoreAPI api,
            MapPiecePageFetcher pageFetcher,
            int pageSize = DefaultPageSize,
            WaypointSyncResult waypointSyncResult = null,
            ServerMapDB mapDB = null
        )
        {
            Player = player;
            Block = block;
            Position = position;
            Action = action;
            World = world;
            Api = api;
            MapPieces = null;
            channel = action == CartographyAction.DownloadMap ? CartographyTableConstants.CHANNEL_DOWNLOAD_TO_CLIENT : CartographyTableConstants.CHANNEL_UPLOAD_TO_SERVER;
            WaypointSyncResult = waypointSyncResult;
            MapDB = mapDB;
            SentChunkCount = 0;
            this.pageFetcher = pageFetcher;
            this.pageSize = Math.Max(1, pageSize);
            requestAck = true;
        }

        private void SendPacket(MapSyncPacket packet)
        {
            if (Api is ICoreClientAPI clientApi)
            {
                var channel = clientApi.Network.GetChannel(this.channel);
                if (channel == null)
                {
                    clientApi.SendChatMessage($"Channel {CartographyTableConstants.CHANNEL_UPLOAD_TO_SERVER} not found on CLIENT");
                    Api.Logger.Error($"Channel {this.channel} not found on CLIENT");
                    return;
                }
                channel.SendPacket(packet);
            }
            else if (Api is ICoreServerAPI serverApi)
            {
                var channel = serverApi.Network.GetChannel(this.channel);
                if (channel == null)
                {
                    Api.Logger.Error($"Channel {this.channel} not found on SERVER");
                    return;
                }
                channel.SendPacket(packet, [Player as IServerPlayer]);
                MapDB?.SetMapPiecesForPlayer(packet.Pieces, Player);
            }
            SentChunkCount += packet.Pieces.Count;
            if (packet.RequestAck && !packet.IsFinalBatch)
            {
                unackedBatches++;
            }
            if (firstSendElapsedMs == null && World != null)
            {
                firstSendElapsedMs = World.ElapsedMilliseconds;
            }
            lastSendTime = NowSeconds(lastSendTime);

            if (Api != null && Settings.VerboseDebug)
            {
                KsCartographyTableModSystem.DebugLog(Api,
                    $"[KCT Perf] Transfer batch: pieces={packet.Pieces.Count} sentTotal={SentChunkCount} unacked={unackedBatches} pacing={(ackFlowBroken ? "timer" : "ack")} final={packet.IsFinalBatch}");
            }
        }

        public bool SendFirstBatch()
        {
            remainingBatches ??= new Queue<Dictionary<FastVec2i, MapPieceDB>>();

            if (pageFetcher == null && MapPieces != null)
            {
                // In-memory mode: all pieces are already in RAM, build all batches upfront.
                remainingBatches = MapBatcher.BuildBatches(
                    MapPieces,
                    Settings.ChunksPerPacket,
                    EffectiveTargetPacketBytes(),
                    OnOversizedPiece);
            }

            // Fill the in-flight window: several batches in flight at once make the
            // transfer throughput-bound instead of latency-bound, while the acks of
            // the receiving side still pace it (it can never queue more than
            // Settings.MaxInFlightPackets batches).
            bool alive = SendNextBatch();
            while (alive && requestAck && !ackFlowBroken && unackedBatches < Settings.MaxInFlightPackets)
            {
                alive = SendNextBatch();
            }
            return alive;
        }

        /// <summary>
        /// Pacing gate used by the interaction loops. With ack flow, batches are driven
        /// by OnAckReceived() instead of a timer; this only checks that the in-flight
        /// window is full (waiting for acks) and the fallback timeout for peers on
        /// older mod versions that never ack.
        /// </summary>
        public bool TrySendNextBatch(double currentSeconds)
        {
            double nowSeconds = NowSeconds(currentSeconds);

            if (!ackFlowBroken)
            {
                if (unackedBatches >= Settings.MaxInFlightPackets)
                {
                    if (hasReceivedAck || nowSeconds - lastSendTime < AckFallbackSeconds)
                    {
                        return true; // in-flight window full, waiting for acks
                    }
                    // Not a single ack within the timeout: the peer is an older
                    // version that never acks. Fall back to timer pacing.
                    ackFlowBroken = true;
                    unackedBatches = 0;
                }
            }
            else if (nowSeconds - lastSendTime < Settings.PacketDelay)
            {
                return true; // timer pacing for non-acking peers
            }

            lastSendTime = nowSeconds;
            return SendNextBatch();
        }

        /// <summary>
        /// Called when the receiving side confirmed a batch. Opens a slot in the
        /// in-flight window and sends the next batch, giving the transfer true
        /// backpressure: the receiving side paces the transfer by its own absorb speed.
        ///
        /// Once any ack has been received, the session never falls back to timer
        /// pacing: a slow-but-alive peer simply keeps the window full, which is the
        /// backpressure working as intended.
        /// </summary>
        public void OnAckReceived()
        {
            if (ackFlowBroken)
            {
                return;
            }
            if (unackedBatches > 0)
            {
                unackedBatches--;
            }
            hasReceivedAck = true;

            if (Api != null && Settings.VerboseDebug)
            {
                KsCartographyTableModSystem.DebugLog(Api,
                    $"[KCT Perf] Transfer ack: unacked={unackedBatches} sentTotal={SentChunkCount}");
            }

            if (unackedBatches < Settings.MaxInFlightPackets)
            {
                SendNextBatch();
            }
        }

        public bool SendNextBatch()
        {
            if (remainingBatches.Count == 0 && !TryFillNextPage())
            {
                return SendFinalBatch();
            }

            MapSyncPacket packet = new(remainingBatches.Dequeue(), Block, Position);
            packet.RequestAck = requestAck;
            SendPacket(packet);

            // Prefetch the next page so the next send is instant, and so an exhausted
            // queue does not finalize the session while more pages remain.
            if (remainingBatches.Count == 0 && !TryFillNextPage())
            {
                return SendFinalBatch();
            }
            return true;
        }

        /// <summary>
        /// Lazily fetches the next page and queues its batches. Returns true if batches
        /// are available afterwards.
        ///
        /// Paged sessions batch by the serialized byte budget only: a piece-count
        /// limit can never make packets safe (map pieces vary hugely in size - that
        /// was the original "too large packet" bug) and, with byte-aware batching in
        /// place, it can only throttle transfers (a leftover ChunksPerPacket=1 from
        /// 2.0.4-era crash workarounds turned into one piece per batch, i.e. ~100
        /// minutes for a large download). A page holds at most PageSize pieces
        /// anyway, so batches stay bounded by the byte budget.
        /// </summary>
        private bool TryFillNextPage()
        {
            if (pageFetcher == null || pagesExhausted)
            {
                return false;
            }

            while (remainingBatches.Count == 0)
            {
                MapPiecePage page = pageFetcher(lastPagePosition, pageSize);
                if (page.LastPosition == lastPagePosition && page.Pieces.Count == 0)
                {
                    // Fetcher made no forward progress: stop instead of looping forever.
                    pagesExhausted = true;
                    break;
                }

                lastPagePosition = page.LastPosition;
                if (!page.HasMore)
                {
                    pagesExhausted = true;
                }

                if (page.Pieces.Count > 0)
                {
                    foreach (var batch in MapBatcher.BuildBatches(page.Pieces, int.MaxValue, EffectiveTargetPacketBytes(), OnOversizedPiece))
                    {
                        remainingBatches.Enqueue(batch);
                    }
                }

                if (!page.HasMore)
                {
                    break;
                }
            }

            return remainingBatches.Count > 0;
        }

        /// <summary>
        /// The byte budget for one batch: the configured TargetPacketBytes, clamped
        /// below the vanilla survival-mode hard limit of 1,000,000 bytes per network
        /// packet (with framing headroom), so even a misconfigured value cannot
        /// produce disconnect-inducing packets.
        /// </summary>
        private static int EffectiveTargetPacketBytes()
        {
            const int maxSafePacketBytes = 950_000;
            return Math.Min(Settings.TargetPacketBytes, maxSafePacketBytes);
        }

        public bool SendFinalBatch()
        {
            if (IsComplete) return false;

            bool includeWaypoints = false;
            switch (Action)
            {
                case CartographyAction.UploadMap:
                    includeWaypoints = Settings.WaypointUpload;
                    break;
                case CartographyAction.DownloadMap:
                    includeWaypoints = Settings.WaypointDownload;
                    break;
            }

            MapSyncPacket packet;
            if (pageFetcher == null && remainingBatches.Count > 0)
            {
                // In-memory mode: deliver what is left in the final packet (legacy behavior).
                packet = new MapSyncPacket(remainingBatches.Dequeue(), Block, Position, true, WaypointSyncResult, includeWaypoints);
            }
            else
            {
                // Paged mode: unsent look-ahead pieces are simply re-transferred in a
                // future session, so the final packet stays small.
                packet = new MapSyncPacket([], Block, Position, true, WaypointSyncResult, includeWaypoints);
            }
            SendPacket(packet);
            IsComplete = true;
            unackedBatches = 0;

            if (Api != null && Settings.VerboseDebug)
            {
                long? firstElapsed = firstSendElapsedMs;
                long? nowElapsed = World?.ElapsedMilliseconds;
                string duration = firstElapsed != null && nowElapsed != null ? $"{(nowElapsed.Value - firstElapsed.Value)}" : "?";
                KsCartographyTableModSystem.DebugLog(Api,
                    $"[KCT Perf] Transfer session complete: sentTotal={SentChunkCount} durationMs={duration} pacing={(ackFlowBroken ? "timer" : "ack")}");
            }
            return false;
        }

        public void Dispose()
        {
            // Always make sure the receiving side sees a final batch, so it can
            // finalize (finalize state, chat messages, per-player counters).
            if (!IsComplete)
            {
                SendFinalBatch();
            }
            remainingBatches?.Clear();
        }

        private void OnOversizedPiece(FastVec2i position, int bytes)
        {
            Api?.Logger.Warning($"{CartographyTableConstants.MAP_EVENT} Single map piece at {position.X},{position.Y} serializes to {bytes} bytes, above the {EffectiveTargetPacketBytes()} byte packet budget; sending it in its own packet");
        }

        private double NowSeconds(double fallbackSeconds)
        {
            IWorldAccessor world = World;
            if (world != null)
            {
                return world.ElapsedMilliseconds / 1000.0;
            }
            return fallbackSeconds;
        }

        internal bool HasSentData()
        {
            if (WaypointSyncResult != null)
            {
                return SentChunkCount > 0 || WaypointSyncResult.Synced;
            }
            return SentChunkCount > 0;
        }
    }

    public enum CartographyAction
    {
        None,
        UploadMap,
        DownloadMap,
        WipeTable,
        PonderMap,
        TakeQuill,
        PutQuill
    }
}
