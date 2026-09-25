using System;
using System.Collections.Generic;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace Kaisentlaia.KsCartographyTableMod.GameContent
{
    /// <summary>
    /// Builds upload/download batches of map pieces with a byte budget as well as a
    /// piece-count limit.
    ///
    /// Individual map pieces vary hugely in serialized size (each is an int[1024] pixel
    /// array), so a fixed piece count per packet can exceed the vanilla survival-mode
    /// hard limit of 1,000,000 bytes per network packet, which gets the client
    /// disconnected ("too large packet of N bytes received"). A batch is flushed when
    /// either the serialized byte budget (Settings.TargetPacketBytes) or the piece
    /// count limit (Settings.ChunksPerPacket) is hit - whichever comes first.
    /// </summary>
    internal static class MapBatcher
    {
        /// <summary>
        /// Conservative per-entry overhead estimate (in bytes) added to each serialized
        /// map piece to account for the FastVec2i key, dictionary entry framing and
        /// protobuf field headers when batching pieces into packets.
        /// </summary>
        internal const int PieceOverheadBytes = 48;

        /// <summary>
        /// Builds the batches. A single piece whose serialized size alone exceeds
        /// <paramref name="maxBytesPerBatch"/> is reported through
        /// <paramref name="onOversizedPiece"/> and gets its own batch, so it can never
        /// create an infinite batching loop.
        /// </summary>
        internal static Queue<Dictionary<FastVec2i, MapPieceDB>> BuildBatches(
            IEnumerable<KeyValuePair<FastVec2i, MapPieceDB>> pieces,
            int maxPiecesPerBatch,
            int maxBytesPerBatch,
            Action<FastVec2i, int> onOversizedPiece = null)
        {
            var batches = new Queue<Dictionary<FastVec2i, MapPieceDB>>();
            var currentBatch = new Dictionary<FastVec2i, MapPieceDB>();
            int currentBatchBytes = 0;

            foreach (KeyValuePair<FastVec2i, MapPieceDB> kvp in pieces)
            {
                int pieceBytes = MeasurePieceBytes(kvp.Value) + PieceOverheadBytes;

                if (currentBatch.Count > 0 && (
                    currentBatchBytes + pieceBytes > maxBytesPerBatch ||
                    currentBatch.Count >= maxPiecesPerBatch))
                {
                    batches.Enqueue(currentBatch);
                    currentBatch = new Dictionary<FastVec2i, MapPieceDB>();
                    currentBatchBytes = 0;
                }

                if (pieceBytes > maxBytesPerBatch)
                {
                    onOversizedPiece?.Invoke(kvp.Key, pieceBytes);
                }

                currentBatch[kvp.Key] = kvp.Value;
                currentBatchBytes += pieceBytes;
            }

            if (currentBatch.Count > 0)
            {
                batches.Enqueue(currentBatch);
            }

            return batches;
        }

        /// <summary>
        /// Serialized size of one map piece, as it will be encoded in a MapSyncPacket.
        /// Uses the same serializer as the packet, so the measurement is exact for the
        /// piece payload itself.
        /// </summary>
        internal static int MeasurePieceBytes(MapPieceDB piece)
        {
            return piece == null ? 0 : SerializerUtil.Serialize(piece).Length;
        }
    }
}
