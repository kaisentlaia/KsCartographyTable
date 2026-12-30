using ProtoBuf;
using Vintagestory.API.MathTools;

namespace Kaisentlaia.KsCartographyTableMod.GameContent
{
    /// <summary>
    /// Acknowledgement of one received map transfer batch, sent by the receiving side
    /// of a transfer session back to the sender. This gives transfers true
    /// backpressure: the sender only sends the next batch once the previous one was
    /// processed, so the transfer runs exactly as fast as the slower side can absorb.
    /// </summary>
    [ProtoContract]
    public class MapTransferAckPacket
    {
        [ProtoMember(1)]
        public BlockPos BlockPos { get; set; }

        [ProtoMember(2)]
        public int PieceCount { get; set; }

        public MapTransferAckPacket() { }

        public MapTransferAckPacket(BlockPos blockPos, int pieceCount)
        {
            BlockPos = blockPos;
            PieceCount = pieceCount;
        }
    }
}
