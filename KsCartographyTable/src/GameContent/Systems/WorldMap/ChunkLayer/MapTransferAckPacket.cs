using ProtoBuf;

namespace Kaisentlaia.KsCartographyTableMod.GameContent
{
    /// <summary>
    /// Acknowledgement of one received map transfer batch, sent by the receiving side
    /// of a transfer session back to the sender. This gives transfers true
    /// backpressure: the sender only sends the next batch once the previous one was
    /// processed, so the transfer runs exactly as fast as the slower side can absorb.
    ///
    /// Only ever sent between peers that both understand it: data batches are only
    /// tagged with RequestAck by this version, and only this version acks them, so
    /// older peers never receive a message type they did not register.
    /// </summary>
    [ProtoContract]
    public class MapTransferAckPacket
    {
        [ProtoMember(1)]
        public string BlockId { get; set; } = "";

        [ProtoMember(2)]
        public int PieceCount { get; set; }

        public MapTransferAckPacket() { }

        public MapTransferAckPacket(string blockId, int pieceCount)
        {
            BlockId = blockId;
            PieceCount = pieceCount;
        }
    }
}
