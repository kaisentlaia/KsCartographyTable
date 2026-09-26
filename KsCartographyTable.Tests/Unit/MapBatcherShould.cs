using System;
using System.Collections.Generic;
using System.Linq;
using Kaisentlaia.KsCartographyTableMod.GameContent;
using NUnit.Framework;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace KsCartographyTable.test.Unit;

/// <summary>
/// Tests for the byte-aware packet batching introduced in Stage 1. Previously batches
/// were built with a fixed piece count (list.Skip(i).Take(ChunksPerPacket)); since map
/// pieces vary hugely in serialized size, count-based batches could exceed the vanilla
/// survival-mode hard limit of 1,000,000 bytes per network packet and got the client
/// disconnected ("too large packet of N bytes received").
/// </summary>
[TestFixture]
public class MapBatcherShould
{
    private static KeyValuePair<FastVec2i, MapPieceDB> MakePiece(int x, int[] pixels)
    {
        return new KeyValuePair<FastVec2i, MapPieceDB>(new FastVec2i(x, 7), new MapPieceDB { Pixels = pixels });
    }

    private static int PieceBytes(KeyValuePair<FastVec2i, MapPieceDB> piece)
    {
        return MapBatcher.MeasurePieceBytes(piece.Value) + MapBatcher.PieceOverheadBytes;
    }

    private static int BatchBytes(Dictionary<FastVec2i, MapPieceDB> batch)
    {
        return batch.Values.Sum(value => MapBatcher.MeasurePieceBytes(value)) + batch.Count * MapBatcher.PieceOverheadBytes;
    }

    [Test]
    public void ReturnNoBatchesForEmptyInput()
    {
        Assert.That(MapBatcher.BuildBatches([], maxPiecesPerBatch: 25, maxBytesPerBatch: 524288), Is.Empty);
    }

    [Test]
    public void FlushOnPieceCountLimit()
    {
        // Tiny pieces so the byte budget never triggers: the count limit must.
        var pieces = Enumerable.Range(0, 60).Select(i => MakePiece(i, new int[8])).ToList();

        Queue<Dictionary<FastVec2i, MapPieceDB>> batches = MapBatcher.BuildBatches(pieces, maxPiecesPerBatch: 25, maxBytesPerBatch: 524288);

        Assert.That(batches.Count, Is.EqualTo(3));
        Assert.That(batches.Sum(batch => batch.Count), Is.EqualTo(60));
        Assert.That(batches.All(batch => batch.Count <= 25), Is.True);
    }

    [Test]
    public void FlushOnByteBudgetBeforeCountLimit()
    {
        // Realistic large pieces: int[1024] with big values serializes to several KB.
        var pieces = Enumerable.Range(0, 60).Select(i => MakePiece(i, Enumerable.Repeat(-1234567, 1024).ToArray())).ToList();

        Queue<Dictionary<FastVec2i, MapPieceDB>> batches = MapBatcher.BuildBatches(pieces, maxPiecesPerBatch: 25, maxBytesPerBatch: 4096);

        // With ~4.5+ KB per piece and a 4 KB budget, every piece needs its own batch -
        // the byte budget must take precedence over the count limit.
        Assert.That(batches.Count, Is.EqualTo(pieces.Count));
        Assert.That(batches.Sum(batch => batch.Count), Is.EqualTo(60));
        Assert.That(batches.All(batch => BatchBytes(batch) > 4096), Is.True);
    }

    [Test]
    public void KeepBatchesWithinTheByteBudget()
    {
        var pieces = Enumerable.Range(0, 500).Select(i => MakePiece(i, Enumerable.Repeat(0x0F0F0F0, 1024).ToArray())).ToList();

        Queue<Dictionary<FastVec2i, MapPieceDB>> batches = MapBatcher.BuildBatches(pieces, maxPiecesPerBatch: 25, maxBytesPerBatch: 524288);

        Assert.That(batches.Sum(batch => batch.Count), Is.EqualTo(500));
        // Multi-piece batches must respect the byte budget.
        Assert.That(batches.Where(batch => batch.Count > 1).All(batch => BatchBytes(batch) <= 524288), Is.True);
    }

    [Test]
    public void PutOversizedSinglePiecesIntoTheirOwnBatchAndReportThem()
    {
        var oversized = MakePiece(0, Enumerable.Repeat(-1234567, 1024).ToArray());
        var normal1 = MakePiece(1, new int[8]);
        var normal2 = MakePiece(2, new int[8]);
        var pieces = new List<KeyValuePair<FastVec2i, MapPieceDB>> { oversized, normal1, normal2 };

        List<(FastVec2i position, int bytes)> reported = [];
        Queue<Dictionary<FastVec2i, MapPieceDB>> batches = MapBatcher.BuildBatches(
            pieces,
            maxPiecesPerBatch: 25,
            maxBytesPerBatch: 1024,
            (position, bytes) => reported.Add((position, bytes)));

        Assert.That(reported.Count, Is.EqualTo(1));
        Assert.That(reported[0].position, Is.EqualTo(oversized.Key));
        // The oversized piece must still be delivered, alone, and never dropped or looped.
        Assert.That(batches.Count, Is.EqualTo(2));
        Assert.That(batches.First().Count, Is.EqualTo(1));
        Assert.That(batches.First().ContainsKey(oversized.Key), Is.True);
        Assert.That(batches.Sum(batch => batch.Count), Is.EqualTo(pieces.Count));
    }

    [Test]
    public void KeepAllPiecesExactlyOnce()
    {
        var pieces = Enumerable.Range(0, 1237).Select(i => MakePiece(i, Enumerable.Repeat(i, 64).ToArray())).ToList();

        Queue<Dictionary<FastVec2i, MapPieceDB>> batches = MapBatcher.BuildBatches(pieces, maxPiecesPerBatch: 25, maxBytesPerBatch: 2048);

        List<FastVec2i> delivered = batches.SelectMany(batch => batch.Keys).ToList();
        Assert.That(delivered.Count, Is.EqualTo(pieces.Count));
        Assert.That(delivered.Distinct().Count(), Is.EqualTo(pieces.Count));
        Assert.That(delivered.ToHashSet().SetEquals(pieces.Select(p => p.Key)), Is.True);
    }

    [Test]
    public void HandleNullPiecesWithoutCrashing()
    {
        var pieces = new List<KeyValuePair<FastVec2i, MapPieceDB>>
        {
            new(new FastVec2i(0, 0), null),
            new(new FastVec2i(1, 1), new MapPieceDB { Pixels = new int[8] }),
        };

        Queue<Dictionary<FastVec2i, MapPieceDB>> batches = MapBatcher.BuildBatches(pieces, maxPiecesPerBatch: 25, maxBytesPerBatch: 524288);

        Assert.That(batches.Sum(batch => batch.Count), Is.EqualTo(2));
    }

    [Test]
    public void MeasureRealisticMapPieceSizes()
    {
        // Sanity check for the safety margin: a fully explored (all values set) int[1024]
        // piece with large color values must serialize to well below the 512 KiB default
        // budget, and the default budget must stay well below the 1,000,000 byte
        // survival-mode hard packet limit.
        int bigPieceBytes = MapBatcher.MeasurePieceBytes(new MapPieceDB { Pixels = Enumerable.Repeat(-1234567, 1024).ToArray() });

        Assert.That(bigPieceBytes, Is.GreaterThan(0).And.LessThan(32 * 1024));
        Assert.That(524288 + bigPieceBytes + MapBatcher.PieceOverheadBytes, Is.LessThan(1_000_000));
    }
}
