using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Kaisentlaia.KsCartographyTableMod.API.Common;
using Kaisentlaia.KsCartographyTableMod.GameContent;
using KsCartographyTable.test.Unit;
using NSubstitute;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace KsCartographyTable.Benchmarks;

/// <summary>
/// Stage 1 benchmark: measures the per-upload-packet cost on tables of increasing size,
/// comparing the pre-fix upload path (full-database id rescan + block entity id list
/// rebuild + JSON serialization after every packet) against the post-fix path
/// (incremental id cache, block entity refresh once per session).
///
/// Usage: kctbenchmarks [size size ...]   (defaults to 1000 10000 100000 300000 500000)
/// </summary>
public static class Program
{
    private static ICoreAPI fakeApi;
    private static IPlayer player;

    private static void BenchmarkDownloadStart()
    {
        Console.WriteLine();
        Console.WriteLine("Download session start on a fully stocked table (nothing downloaded yet by the player):");
        Console.WriteLine($"{"pieces",-10} {"OLD full load (ms)",-20} {"OLD RAM (MB)",-13} {"NEW first page (ms)",-20} {"NEW RAM (MB)",-13}");
        Console.WriteLine(new string('-', 78));

        foreach (int size in new[] { 1000, 10000, 100000, 300000 })
        {
            string dbPath = Path.Combine(Path.GetTempPath(), $"kct-bench-dl-{size}-{Guid.NewGuid():N}.db");
            try
            {
                using ServerMapDB mapDB = OpenMapDB(dbPath);
                for (int uploaded = 0; uploaded < size; uploaded += 10_000)
                {
                    Dictionary<FastVec2i, MapPieceDB> chunk = MakePieces(Math.Min(10_000, size - uploaded), uploaded);
                    mapDB.SetMapPieces(chunk);
                    mapDB.RegisterMapPieces(chunk.Keys);
                }

                // OLD (2.0.4/2.0.5): the session loaded ALL unmapped pieces into memory
                // before sending anything.
                long beforeBytes = GC.GetTotalAllocatedBytes(precise: false);
                Stopwatch stopwatch = Stopwatch.StartNew();
                Dictionary<FastVec2i, MapPieceDB> fullLoad = mapDB.GetNewMapPiecesForPlayer(player);
                stopwatch.Stop();
                double oldMs = stopwatch.Elapsed.TotalMilliseconds;
                double oldMb = (GC.GetTotalAllocatedBytes(precise: false) - beforeBytes) / 1024.0 / 1024.0;
                fullLoad.Clear();
                GC.Collect();

                // NEW (2.0.6): the session fetches one page at a time while transferring.
                beforeBytes = GC.GetTotalAllocatedBytes(precise: false);
                stopwatch.Restart();
                MapPiecePage page = mapDB.GetNewMapPiecesForPlayerPage(player, 0, MapTransferSession.DefaultPageSize);
                stopwatch.Stop();
                double newMs = stopwatch.Elapsed.TotalMilliseconds;
                double newMb = (GC.GetTotalAllocatedBytes(precise: false) - beforeBytes) / 1024.0 / 1024.0;

                Console.WriteLine($"{size,-10} {oldMs,20:F0} {oldMb,13:F0} {newMs,20:F1} {newMb,13:F1}");
            }
            finally
            {
                if (File.Exists(dbPath)) File.Delete(dbPath);
            }
        }
    }

    /// <summary>
    /// Demonstrates the covering-index fix: without an index on mappiece(position),
    /// SQLite reads every map piece data page just to enumerate positions, which froze
    /// the production server for ~28 seconds at 450k pieces ("A tick took 27972ms").
    /// </summary>
    private static void BenchmarkIdScan()
    {
        Console.WriteLine();
        Console.WriteLine("Id enumeration (id cache load after restart / upload session start):");
        Console.WriteLine($"{"pieces",-10} {"no index (ms)",-14} {"index build (ms)",-17} {"with index (ms)",-17}");
        Console.WriteLine(new string('-', 62));

        foreach (int size in new[] { 100000, 300000 })
        {
            string dbPath = Path.Combine(Path.GetTempPath(), $"kct-bench-idx-{size}-{Guid.NewGuid():N}.db");
            try
            {
                using ServerMapDB mapDB = OpenMapDB(dbPath);
                for (int uploaded = 0; uploaded < size; uploaded += 10_000)
                {
                    Dictionary<FastVec2i, MapPieceDB> chunk = MakePieces(Math.Min(10_000, size - uploaded), uploaded);
                    mapDB.SetMapPieces(chunk);
                    mapDB.RegisterMapPieces(chunk.Keys);
                }

                // Drop the index (created automatically on open since 2.0.7) to
                // measure the pre-fix full-table scan.
                using (var raw = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
                {
                    raw.Open();
                    using var drop = raw.CreateCommand();
                    drop.CommandText = "DROP INDEX idx_mappiece_position;";
                    drop.ExecuteNonQuery();

                    var stopwatch = Stopwatch.StartNew();
                    List<FastVec2i> ids = mapDB.GetAllMapPiecesIds();
                    stopwatch.Stop();
                    double noIndexMs = stopwatch.Elapsed.TotalMilliseconds;
                    AssertIdsComplete(ids, size);

                    stopwatch.Restart();
                    using var create = raw.CreateCommand();
                    create.CommandText = "CREATE INDEX idx_mappiece_position ON mappiece(position);";
                    create.ExecuteNonQuery();
                    stopwatch.Stop();
                    double buildMs = stopwatch.Elapsed.TotalMilliseconds;

                    stopwatch.Restart();
                    ids = mapDB.GetAllMapPiecesIds();
                    stopwatch.Stop();
                    double withIndexMs = stopwatch.Elapsed.TotalMilliseconds;
                    AssertIdsComplete(ids, size);

                    Console.WriteLine($"{size,-10} {noIndexMs,14:F0} {buildMs,17:F0} {withIndexMs,17:F1}");
                }
            }
            finally
            {
                if (File.Exists(dbPath)) File.Delete(dbPath);
            }
        }
    }

    private static void AssertIdsComplete(List<FastVec2i> ids, int expectedCount)
    {
        if (ids.Count != expectedCount)
        {
            throw new InvalidOperationException($"id enumeration incomplete: {ids.Count} != {expectedCount}");
        }
    }

    public static void Main(string[] args)
    {
        int[] sizes = args.Length > 0 ? args.Select(int.Parse).ToArray() : [1000, 10000, 100000, 300000, 500000];

        fakeApi = MakeFakeApi();
        player = MakeFakePlayer();

        Settings.Init(fakeApi, "kscartographytable-benchmarks");
        Settings.Load();
        Settings.VerboseDebug = false;

        Console.WriteLine("K's Cartography Table - Stage 1 upload path benchmark");
        Console.WriteLine("batch size: 50 pieces per upload packet, like a real transcription session");
        Console.WriteLine();
        Console.WriteLine($"{"pieces",-10} {"fill db (s)",-12} {"OLD batch (ms)",-15} {"NEW batch (ms)",-15} {"NEW finalize (ms)",-18} speedup");
        Console.WriteLine(new string('-', 78));

        foreach (int size in sizes)
        {
            RunBenchmark(size);
        }

        BenchmarkBatchBuilding();
        BenchmarkDownloadStart();
        BenchmarkIdScan();

        Console.WriteLine();
        Console.WriteLine("Done.");
    }

    private static ICoreAPI MakeFakeApi()
    {
        ICoreAPI api = Substitute.For<ICoreAPI>();
        IWorldAccessor world = Substitute.For<IWorldAccessor>();
        api.World.Returns(world);
        world.Logger.Returns(Substitute.For<ILogger>());
        api.Side.Returns(EnumAppSide.Server);
        return api;
    }

    private static IPlayer MakeFakePlayer()
    {
        return new FakePlayer("benchmark-player");
    }

    private static Dictionary<FastVec2i, MapPieceDB> MakePieces(int count, int startX)
    {
        // Realistic pieces: int[1024] pixel arrays with varied values, the same shape
        // the game stores (GenerateChunkImage produces new int[1024]).
        Dictionary<FastVec2i, MapPieceDB> pieces = new();
        var random = new Random(42);
        for (int i = 0; i < count; i++)
        {
            pieces[new FastVec2i(startX + i, i % 1024)] = new MapPieceDB
            {
                Pixels = Enumerable.Range(0, 1024).Select(_ => random.Next(0x1000000)).ToArray()
            };
        }
        return pieces;
    }

    private static ServerMapDB OpenMapDB(string dbPath)
    {
        ServerMapDB mapDB = new(fakeApi);
        string error = null;
        mapDB.OpenOrCreate(dbPath, ref error, true, true, false);
        if (!string.IsNullOrEmpty(error))
        {
            throw new InvalidOperationException($"failed to open benchmark database {dbPath}: {error}");
        }
        return mapDB;
    }

    private static void RunBenchmark(int size)
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"kct-benchmark-{size}-{Guid.NewGuid():N}.db");
        try
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            double fillSeconds;

            using (ServerMapDB mapDB = OpenMapDB(dbPath))
            {
                for (int uploaded = 0; uploaded < size; uploaded += 10_000)
                {
                    Dictionary<FastVec2i, MapPieceDB> chunk = MakePieces(Math.Min(10_000, size - uploaded), uploaded);
                    mapDB.SetMapPieces(chunk);
                    mapDB.RegisterMapPieces(chunk.Keys);
                }

                stopwatch.Stop();
                fillSeconds = stopwatch.Elapsed.TotalSeconds;

                // Re-open to include the id-cache load time in the NEW path fairly.
                // (The old path had no such load, but it is a one-time cost.)
                Stopwatch openStopwatch = Stopwatch.StartNew();
                using ServerMapDB reopened = OpenMapDB(dbPath);
                openStopwatch.Stop();

                if (reopened.KnownMapPieceCount != size)
                {
                    throw new InvalidOperationException($"id cache inconsistent: {reopened.KnownMapPieceCount} != {size}");
                }

                Dictionary<FastVec2i, MapPieceDB> batch = MakePieces(50, startX: 50_000_000);

                // OLD path (2.0.4): per upload packet
                //   SetMapPieces + SetMapPiecesForPlayer +
                //   blockEntity.UpdateMapExploredAreasIds(mapDb.GetAllMapPiecesIds())
                // where GetAllMapPiecesIds ran "SELECT position, data" (loading every
                // blob) and the block entity rebuilt + serialized the full id list.
                stopwatch.Restart();
                reopened.SetMapPieces(batch);
                reopened.SetMapPiecesForPlayer(batch, player);
                List<ulong> oldIds = EnumerateAllIdsTheOldWay(reopened);
                string oldJson = JsonUtil.ToString(oldIds); // the block entity TreeAttribute write
                stopwatch.Stop();
                double oldBatchMs = stopwatch.Elapsed.TotalMilliseconds;

                // NEW path (Stage 1): per upload packet
                //   SetMapPieces + RegisterMapPieces + SetMapPiecesForPlayer, no full scan.
                stopwatch.Restart();
                reopened.SetMapPieces(batch);
                reopened.RegisterMapPieces(batch.Keys);
                reopened.SetMapPiecesForPlayer(batch, player);
                stopwatch.Stop();
                double newBatchMs = stopwatch.Elapsed.TotalMilliseconds;

                // NEW finalization cost (once per upload session, not per packet):
                //   id snapshot from cache + JSON serialization of the id list.
                stopwatch.Restart();
                List<ulong> knownIds = reopened.GetKnownMapPieceIds();
                string newJson = JsonUtil.ToString(knownIds);
                stopwatch.Stop();
                double finalizeMs = stopwatch.Elapsed.TotalMilliseconds;

                Console.WriteLine($"{size,-10} {fillSeconds,12:F1} {oldBatchMs,15:F1} {newBatchMs,15:F1} {finalizeMs,18:F1} {oldBatchMs / Math.Max(newBatchMs, 0.01),7:F0}x");
            }
        }
        finally
        {
            if (File.Exists(dbPath))
            {
                File.Delete(dbPath);
            }
        }
    }

    /// <summary>
    /// The pre-fix GetAllMapPiecesIds: one command reusing "SELECT position, data",
    /// loading every map piece blob off disk just to read the position column, then
    /// the block entity converting every id with ToChunkIndex into a new list.
    /// </summary>
    private static List<ulong> EnumerateAllIdsTheOldWay(ServerMapDB mapDB)
    {
        // Emulate the 2.0.4 getAllMapPiecesCmd ("SELECT position, data FROM mappiece")
        // through the still-existing full-data query.
        List<ulong> ids = [];
        foreach (KeyValuePair<FastVec2i, MapPieceDB> kvp in mapDB.GetAllMapPieces())
        {
            ids.Add(kvp.Key.ToChunkIndex());
        }
        return ids;
    }

    private static void BenchmarkBatchBuilding()
    {
        Console.WriteLine();
        Console.WriteLine("Batch building for a 20,000 piece upload session (realistic int[1024] pieces):");

        Dictionary<FastVec2i, MapPieceDB> pieces = MakePieces(20_000, 0);

        // OLD: List + Skip/Take per batch (also O(n^2) accumulated Skip cost).
        var oldSw = Stopwatch.StartNew();
        var oldList = pieces.ToList();
        var oldBatches = new List<Dictionary<FastVec2i, MapPieceDB>>();
        for (int i = 0; i < oldList.Count; i += Settings.ChunksPerPacket)
        {
            oldBatches.Add(oldList.Skip(i).Take(Settings.ChunksPerPacket).ToDictionary(kvp => kvp.Key, kvp => kvp.Value));
        }
        oldSw.Stop();
        Console.WriteLine($"  OLD count-based (ChunksPerPacket={Settings.ChunksPerPacket}): {oldBatches.Count} batches in {oldSw.Elapsed.TotalMilliseconds:F0} ms; largest batch ~{oldBatches.Max(b => b.Values.Sum(v => SerializerUtil.Serialize(v).Length)) / 1024} KiB serialized");

        // NEW: byte-aware batching.
        var newSw = Stopwatch.StartNew();
        Queue<Dictionary<FastVec2i, MapPieceDB>> newBatches = MapBatcher.BuildBatches(
            pieces, Settings.ChunksPerPacket, Settings.TargetPacketBytes);
        newSw.Stop();
        int largestNewBatch = newBatches.Max(b => b.Values.Sum(v => SerializerUtil.Serialize(v).Length) + b.Count * MapBatcher.PieceOverheadBytes);
        Console.WriteLine($"  NEW byte-aware (TargetPacketBytes={Settings.TargetPacketBytes}): {newBatches.Count} batches in {newSw.Elapsed.TotalMilliseconds:F0} ms; largest batch {largestNewBatch / 1024} KiB serialized (hard limit 976 KiB)");
    }
}
