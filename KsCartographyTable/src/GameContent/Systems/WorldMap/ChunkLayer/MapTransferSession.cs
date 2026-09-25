using System.Collections.Generic;
using System.Linq;
using Kaisentlaia.KsCartographyTableMod.API.Common;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace Kaisentlaia.KsCartographyTableMod.GameContent
{
    public class MapTransferSession
    {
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
        
        private Queue<Dictionary<FastVec2i, MapPieceDB>> remainingBatches;
        
        private string channel;
        private double lastSendTime;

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
        }

        private void SendPacket(MapSyncPacket packet)
        {
            if (Api is ICoreClientAPI clientApi)
            {
                var channel = clientApi.Network.GetChannel(this.channel);
                if (channel == null) {                    
                    clientApi.SendChatMessage($"Channel {CartographyTableConstants.CHANNEL_UPLOAD_TO_SERVER} not found on CLIENT");
                    Api.Logger.Error($"Channel {this.channel} not found on CLIENT");
                    return;
                }
                channel.SendPacket(packet);
            }
            else if (Api is ICoreServerAPI serverApi)
            {
                var channel = serverApi.Network.GetChannel(this.channel);
                if (channel == null) {
                    Api.Logger.Error($"Channel {this.channel} not found on SERVER");
                    return;
                }
                channel.SendPacket(packet, [Player as IServerPlayer]);
                MapDB?.SetMapPiecesForPlayer(packet.Pieces, Player);
            }
            SentChunkCount += packet.Pieces.Count;
        }

        public bool SendFirstBatch()
        {
            // Byte-aware batching (see MapBatcher): a batch is flushed when either the
            // serialized byte budget (Settings.TargetPacketBytes) or the piece count
            // limit (Settings.ChunksPerPacket) is hit - whichever comes first.
            remainingBatches = MapBatcher.BuildBatches(
                MapPieces,
                Settings.ChunksPerPacket,
                Settings.TargetPacketBytes,
                (position, bytes) => Api.Logger.Warning($"{CartographyTableConstants.MAP_EVENT} Single map piece at {position.X},{position.Y} serializes to {bytes} bytes, above the {Settings.TargetPacketBytes} byte packet budget; sending it in its own packet"));

            return SendNextBatch();
        }

        public bool TrySendNextBatch(double currentSeconds)
        {
            // Only send if 1/4 second has passed since last send
            if (currentSeconds - lastSendTime < Settings.PacketDelay)
            {
                return true; // Still alive, just not sending yet
            }
            
            lastSendTime = currentSeconds;
            return SendNextBatch();
        }

        public bool SendNextBatch()
        {
            if (remainingBatches.Count == 0)
            {
                return SendFinalBatch();
            }
            var batch = remainingBatches.Dequeue();

            MapSyncPacket packet = new MapSyncPacket(
                batch,
                Block,
                Position
            );
            SendPacket(packet);

            if (remainingBatches.Count == 0)
            {
                return SendFinalBatch();
            }
            return true;
        }

        public bool SendFinalBatch()
        {
            if (IsComplete) return false;

            bool includeWaypoints = false;
            switch(Action)
            {
                case CartographyAction.UploadMap:
                    includeWaypoints = Settings.WaypointUpload;
                    break;
                case CartographyAction.DownloadMap:
                    includeWaypoints = Settings.WaypointDownload;
                    break;
            }
            
            MapSyncPacket packet;
            if (remainingBatches.Count > 0)
            {
                var batch = remainingBatches.Dequeue();
                packet = new MapSyncPacket(batch, Block, Position, true, WaypointSyncResult, includeWaypoints);
            }
            else
            {
                packet = new MapSyncPacket([], Block, Position, true, WaypointSyncResult, includeWaypoints);
            }
            SendPacket(packet);
            IsComplete = true;
            return false;
        }

        public void Dispose()
        {
            if (remainingBatches?.Count > 0)
            {
                SendFinalBatch();
            }
            remainingBatches?.Clear();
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