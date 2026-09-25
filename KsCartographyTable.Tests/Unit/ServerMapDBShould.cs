using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Kaisentlaia.KsCartographyTableMod.API.Common;
using Kaisentlaia.KsCartographyTableMod.GameContent;
using NUnit.Framework;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace KsCartographyTable.test.Unit;

/// <summary>
/// Integration tests for the ServerMapDB id cache and batched queries, against a real
/// SQLite database file. These cover the Stage 1 performance fixes:
///
/// - the in-memory id cache (loaded once on open, maintained incrementally, cleared on wipe);
/// - position-only id enumeration (no map piece blobs loaded for id listings);
/// - batched GetMapPiecesFromPositions (one query per 256 positions instead of one per position);
/// - upload batches staying cheap no matter how many pieces the database already holds.
/// </summary>
[TestFixture]
public class ServerMapDBShould
{
    private string dbPath;
    private FakeCoreServerApi fakeCoreServerApi;
    private FakePlayer player;

    [SetUp]
    public void Setup()
    {
        dbPath = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"kct-test-{Guid.NewGuid():N}.db");
        fakeCoreServerApi = new FakeCoreServerApi($"kcttests-{Guid.NewGuid():N}");
        player = new FakePlayer("testplayeruid");

        // ServerMapDB logs through Settings.VerboseDebug on open, so Settings must be
        // initialized the same way the mod does it on startup.
        Settings.Init(fakeCoreServerApi, "kscartographytable");
        Settings.Load();
        Settings.VerboseDebug = false;
    }

    [TearDown]
    public void TearDown()
    {
        if (File.Exists(dbPath))
        {
            File.Delete(dbPath);
        }
    }

    private ServerMapDB OpenNewMapDB()
    {
        ServerMapDB mapDB = new(fakeCoreServerApi);
        string error = null;
        mapDB.OpenOrCreate(dbPath, ref error, true, true, false);
        Assert.That(error, Is.Null.Or.Empty, $"failed to open test database: {error}");
        return mapDB;
    }

    private static Dictionary<FastVec2i, MapPieceDB> MakePieces(int count, int startX = 0)
    {
        Dictionary<FastVec2i, MapPieceDB> pieces = new();
        for (int i = 0; i < count; i++)
        {
            pieces[new FastVec2i(startX + i, i % 97)] = new MapPieceDB { Pixels = [.. Enumerable.Range(0, 1024)] };
        }
        return pieces;
    }

    [Test]
    public void LoadExistingIdsIntoCacheOnOpen()
    {
        using (ServerMapDB mapDB = OpenNewMapDB())
        {
            mapDB.SetMapPieces(MakePieces(1500));
        }

        using (ServerMapDB reopened = OpenNewMapDB())
        {
            Assert.That(reopened.KnownMapPieceCount, Is.EqualTo(1500));
            Assert.That(reopened.GetKnownMapPieceIds(), Has.Count.EqualTo(1500));
        }
    }

    [Test]
    public void RegisterMapPiecesIncrementallyWithoutDuplicates()
    {
        using ServerMapDB mapDB = OpenNewMapDB();

        Dictionary<FastVec2i, MapPieceDB> pieces = MakePieces(500);
        mapDB.SetMapPieces(pieces);
        mapDB.RegisterMapPieces(pieces.Keys);

        // Re-registering the same ids must not inflate the count.
        mapDB.RegisterMapPieces(pieces.Keys);
        Assert.That(mapDB.KnownMapPieceCount, Is.EqualTo(500));
    }

    [Test]
    public void KeepIdCacheConsistentWithDatabaseContents()
    {
        using ServerMapDB mapDB = OpenNewMapDB();

        Dictionary<FastVec2i, MapPieceDB> first = MakePieces(300, startX: 0);
        // 100 of the second upload's pieces overlap with the first upload, like two
        // players exploring the same area.
        Dictionary<FastVec2i, MapPieceDB> second = [];
        for (int i = 0; i < 100; i++)
        {
            second[first.Keys.ElementAt(i)] = first.Values.ElementAt(i);
        }
        foreach (KeyValuePair<FastVec2i, MapPieceDB> kvp in MakePieces(200, startX: 10000))
        {
            second[kvp.Key] = kvp.Value;
        }

        mapDB.SetMapPieces(first);
        mapDB.RegisterMapPieces(first.Keys);
        mapDB.SetMapPieces(second);
        mapDB.RegisterMapPieces(second.Keys);

        Assert.That(mapDB.KnownMapPieceCount, Is.EqualTo(mapDB.GetMapPieceCount()));
        Assert.That(mapDB.GetMapPieceCount(), Is.EqualTo(500));

        HashSet<ulong> cacheIds = [.. mapDB.GetKnownMapPieceIds()];
        HashSet<ulong> databaseIds = [.. mapDB.GetAllMapPiecesIds().Select(id => id.ToChunkIndex())];
        Assert.That(cacheIds, Is.EquivalentTo(databaseIds));
    }

    [Test]
    public void ClearIdCacheOnWipe()
    {
        using ServerMapDB mapDB = OpenNewMapDB();

        Dictionary<FastVec2i, MapPieceDB> pieces = MakePieces(100);
        mapDB.SetMapPieces(pieces);
        mapDB.RegisterMapPieces(pieces.Keys);
        Assert.That(mapDB.KnownMapPieceCount, Is.EqualTo(100));

        mapDB.Wipe();

        Assert.That(mapDB.KnownMapPieceCount, Is.EqualTo(0));
        Assert.That(mapDB.GetMapPieceCount(), Is.EqualTo(0));
    }

    [Test]
    public void ReturnOnlyRequestedPiecesFromPositionsAcrossBatchBoundaries()
    {
        using ServerMapDB mapDB = OpenNewMapDB();

        Dictionary<FastVec2i, MapPieceDB> stored = MakePieces(1000);
        mapDB.SetMapPieces(stored);
        mapDB.RegisterMapPieces(stored.Keys);

        // More than the 256-per-query batching boundary, and including misses.
        List<FastVec2i> requested = [.. stored.Keys.Take(600)];
        requested.Add(new FastVec2i(999999, 999999));

        Dictionary<FastVec2i, MapPieceDB> fetched = mapDB.GetMapPiecesFromPositions(requested);

        Assert.That(fetched, Has.Count.EqualTo(600));
        Assert.That(fetched.Keys, Is.EquivalentTo(stored.Keys.Take(600)));
    }

    [Test]
    public void HandleEmptyPositionLists()
    {
        using ServerMapDB mapDB = OpenNewMapDB();

        Assert.That(mapDB.GetMapPiecesFromPositions([]), Is.Empty);
        Assert.That(mapDB.GetMapPiecesFromPositions(null), Is.Empty);
    }

    /// <summary>
    /// The Stage 1 hot-path guard: processing a 50 piece upload batch must not become
    /// dramatically slower just because the database already holds a lot of pieces.
    /// With the pre-fix code (full GetAllMapPiecesIds scan per packet) this took
    /// seconds once the table grew; it must stay in the milliseconds range now.
    /// </summary>
    [Test]
    [Category("Performance")]
    public void KeepSmallUploadBatchesCheapOnALargeDatabase()
    {
        const int preExistingPieces = 100_000;
        const int batchPieces = 50;

        using (ServerMapDB mapDB = OpenNewMapDB())
        {
            // Fill the table in chunks of 10k pieces (one transaction each, like
            // many uploaded packets).
            for (int uploaded = 0; uploaded < preExistingPieces; uploaded += 10_000)
            {
                Dictionary<FastVec2i, MapPieceDB> chunk = MakePieces(10_000, startX: uploaded);
                mapDB.SetMapPieces(chunk);
                mapDB.RegisterMapPieces(chunk.Keys);
            }
        }

        using (ServerMapDB mapDB = OpenNewMapDB())
        {
            Assert.That(mapDB.KnownMapPieceCount, Is.EqualTo(preExistingPieces));

            Dictionary<FastVec2i, MapPieceDB> batch = MakePieces(batchPieces, startX: 5_000_000);
            Stopwatch stopwatch = Stopwatch.StartNew();

            mapDB.SetMapPieces(batch);
            mapDB.RegisterMapPieces(batch.Keys);
            mapDB.SetMapPiecesForPlayer(batch, player);

            stopwatch.Stop();
            TestContext.Out.WriteLine($"[KCT Perf] {batchPieces} piece batch on {preExistingPieces} piece database took {stopwatch.Elapsed.TotalMilliseconds:F1} ms");

            Assert.That(mapDB.KnownMapPieceCount, Is.EqualTo(preExistingPieces + batchPieces));
            // Generous bound (CI machines vary), but orders of magnitude below the
            // seconds a full-database rescan costs at this size.
            Assert.That(stopwatch.Elapsed.TotalMilliseconds, Is.LessThan(2000));
        }
    }
}
