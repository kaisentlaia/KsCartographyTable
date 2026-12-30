using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Kaisentlaia.KsCartographyTableMod.API.Common;
using Kaisentlaia.KsCartographyTableMod.API.Server;
using Kaisentlaia.KsCartographyTableMod.GameContent;
using Microsoft.Data.Sqlite;
using NSubstitute;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.API.Util;
using Vintagestory.GameContent;

namespace KsCartographyTable.test.Unit;

/// <summary>
/// The server must never wait for the map databases on its main thread. The tests lock a
/// database for a while, as a slow disk would, and check that the server is not held up.
/// </summary>
[TestFixture]
public class BackgroundMapWorkShould
{
    private const int LockMs = 1500;

    // The game logs "Server overloaded" when a tick takes longer than this.
    private const int OverloadedMs = 500;

    private const int OldMapId = 1;

    private ServerCartographyService service;
    private FakeCoreServerApi serverApi;
    private BlockEntityCartographyTable table;
    private FakePlayer player;
    private string mapFolder;
    private Task unlock;

    [SetUp]
    public void Setup()
    {
        // magic: without this any attempt to use Lang will fail with a System.IO.DirectoryNotFoundException
        string vsPath = Environment.GetEnvironmentVariable("VINTAGE_STORY");
        typeof(GamePaths).GetProperty("AssetsPath").GetSetMethod(true).Invoke(null, [Path.Combine(vsPath, "assets")]);
        SQLitePCL.Batteries.Init();

        table = new BlockEntityCartographyTable { Pos = new BlockPos(0, 0, 128) };
        serverApi = new FakeCoreServerApi($"background-{Guid.NewGuid():N}", new FakeBlockAccessor(table));
        BlockAdvancedCartographyTable block = new()
        {
            BlockId = OldMapId,
            Code = new AssetLocation(CartographyTableConstants.MOD_ID, "advancedcartographytable-filled-north")
        };
        block.VariantStrict["state"] = "filled";
        block.VariantStrict["side"] = "north";
        typeof(CollectibleObject).GetField("api", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(block, serverApi);
        ((FakeServerWorldAccessor)serverApi.World).RegisteredBlocks.Add(block);
        table.Block = block;
        table.Initialize(serverApi);
        table.EnsureMap();

        Settings.Init(serverApi, "kscartographytable");
        Settings.Load();
        Settings.WaypointDownload = false;
        Settings.WaypointUpload = false;
        Settings.TargetPacketBytes = 524288;
        Lang.Load(serverApi.Logger, serverApi.Assets);

        mapFolder = Path.Combine(GamePaths.DataPath, "ModData", serverApi.World.SavegameIdentifier, CartographyTableConstants.MOD_ID);
        Directory.CreateDirectory(mapFolder);
        service = new ServerCartographyService(serverApi);
        KsCartographyTableModSystem.ServerCartographyService = service;
        player = new FakePlayer("player");
        unlock = Task.CompletedTask;
    }

    [TearDown]
    public void TearDown()
    {
        unlock.Wait();
        KsCartographyTableModSystem.ServerCartographyService = null;
        service.Dispose();
        Directory.Delete(Path.GetDirectoryName(mapFolder), true);
    }

    private static Dictionary<FastVec2i, MapPieceDB> MakePieces(int count, int row = 0)
    {
        return Enumerable.Range(0, count).ToDictionary(x => new FastVec2i(x, row + 1), x => new MapPieceDB { Pixels = [x] });
    }

    private void Upload(int count, int row, bool isFinal)
    {
        service.OnMapUploadRequest(player, new MapSyncPacket(MakePieces(count, row), table.Pos, isFinal, null, false) { RequestAck = !isFinal });
    }

    /// <summary> Gives the table a map of 10 pieces, with everything already saved. </summary>
    private void UploadAndWait()
    {
        Upload(10, row: 0, isFinal: true);
        RunUntil(() => table.Map.ExploredAreasIds.Count == 10 && !table.IsBusy());
    }

    /// <summary> Runs the work queued for the main thread, as the game does every tick. </summary>
    private void RunUntil(Func<bool> condition)
    {
        Stopwatch timer = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.That(timer.Elapsed.TotalSeconds, Is.LessThan(10), "the background work did not finish");
            serverApi.RunMainThreadTasks();
            Thread.Sleep(5);
        }
    }

    private string TableMapPath => Path.Combine(mapFolder, $"{table.Map.MapId}.db");

    /// <summary> Blocks a database from another connection, and frees it after LockMs. </summary>
    private void LockForAWhile(string path, string mode = "IMMEDIATE")
    {
        SqliteConnection connection = new($"Data Source={path};Pooling=false");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = $"BEGIN {mode}";
        command.ExecuteNonQuery();
        unlock = Task.Run(async () =>
        {
            await Task.Delay(LockMs);
            connection.Dispose();
        });
    }

    private static void AssertDoesNotWait(TestDelegate serverWork)
    {
        Stopwatch timer = Stopwatch.StartNew();
        serverWork();
        Assert.That(timer.ElapsedMilliseconds, Is.LessThan(OverloadedMs), "the server waited for the database");
    }

    private int CountAcks()
    {
        return serverApi.Network.GetChannel(CartographyTableConstants.CHANNEL_UPLOAD_TO_SERVER).ReceivedCalls()
            .Count(call => call.GetArguments().FirstOrDefault() is MapTransferAckPacket);
    }

    private int CountDownloadedPieces()
    {
        return serverApi.Network.GetChannel(CartographyTableConstants.CHANNEL_DOWNLOAD_TO_CLIENT).ReceivedCalls()
            .Sum(call => (call.GetArguments().FirstOrDefault() as MapSyncPacket)?.Pieces.Count ?? 0);
    }

    private static int CountSavedPieces(string path)
    {
        using SqliteConnection connection = new($"Data Source={path};Pooling=false");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM mappiece";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    [Test]
    public void NotWaitForAnUploadToBeSaved()
    {
        UploadAndWait();
        LockForAWhile(TableMapPath);

        AssertDoesNotWait(() => Upload(5, row: 1, isFinal: false));

        serverApi.RunMainThreadTasks();
        Assert.That(CountAcks(), Is.Zero, "the client must not send more until the pieces are saved");
        RunUntil(() => CountAcks() == 1);
        Assert.That(CountSavedPieces(TableMapPath), Is.EqualTo(15));
    }

    [Test]
    public void ListTheUploadedPiecesOnceTheyAreSaved()
    {
        UploadAndWait();
        LockForAWhile(TableMapPath);

        AssertDoesNotWait(() => Upload(5, row: 1, isFinal: true));

        Assert.That(table.Map.ExploredAreasIds, Has.Count.EqualTo(10));
        RunUntil(() => table.Map.ExploredAreasIds.Count == 15);
        Assert.That(table.IsBusy(), Is.False);
    }

    [Test]
    public void NotWaitForADownload()
    {
        UploadAndWait();
        LockForAWhile(TableMapPath);
        FakePlayer reader = new("reader");

        AssertDoesNotWait(() => service.StartCartographyDownloadSession(CartographyAction.DownloadMap, serverApi.World, reader, table.Block, table.Pos, table));

        RunUntil(() => CountDownloadedPieces() == 10);
    }

    [Test]
    public void NotWaitForAnOldMapToBeCopied()
    {
        string oldMapPath = Path.Combine(mapFolder, $"{OldMapId}.db");
        using (ServerMapDB oldMap = new(serverApi))
        {
            string error = null;
            oldMap.OpenOrCreate(oldMapPath, ref error, true, true, false);
            oldMap.SetMapPieces(MakePieces(10));
        }
        using (SqliteConnection connection = new($"Data Source={oldMapPath};Pooling=false"))
        {
            // Without WAL the lock below also blocks reading, which is what the copy does.
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "PRAGMA journal_mode=DELETE";
            command.ExecuteNonQuery();
        }
        table.Map.ExploredAreasIds = [.. MakePieces(10).Keys.Select(position => position.ToChunkIndex())];
        LockForAWhile(oldMapPath, "EXCLUSIVE");

        AssertDoesNotWait(() => service.StartCartographyDownloadSession(CartographyAction.DownloadMap, serverApi.World, player, table.Block, table.Pos, table));

        Assert.That(table.IsUsedByAnother("someone else"), Is.True, "the table is reserved while its map is copied");
        RunUntil(() => CountDownloadedPieces() == 10);
    }

    [Test]
    public void NotWaitForAWipe()
    {
        UploadAndWait();
        LockForAWhile(TableMapPath);

        AssertDoesNotWait(() => service.WipeTableMap(table.Block, player, table));

        RunUntil(() => table.Map.Empty && !table.IsBusy());
        unlock.Wait();
        Assert.That(CountSavedPieces(TableMapPath), Is.Zero);
    }

    [Test]
    public void DeleteTheMapOfATableBrokenWhileAnUploadIsBeingSaved()
    {
        UploadAndWait();
        string path = TableMapPath;
        LockForAWhile(path);

        AssertDoesNotWait(() =>
        {
            Upload(5, row: 1, isFinal: false);
            service.CleanupMapData(table);
        });

        RunUntil(() => !File.Exists(path));
    }

    // Several packets arrive before the server can tell the table which map it got.
    [Test]
    public void KeepAllThePiecesSentWhileTheMapOfANewTableIsCreated()
    {
        Upload(5, row: 0, isFinal: false);
        Upload(5, row: 1, isFinal: false);
        Upload(5, row: 2, isFinal: true);

        RunUntil(() => table.Map.ExploredAreasIds.Count == 15);

        Assert.That(Directory.GetFiles(mapFolder, "*.db"), Is.EqualTo(new[] { TableMapPath }));
    }

    [Test]
    public void LeaveNoMapBehindWhenANewTableIsBrokenDuringItsFirstUpload()
    {
        Upload(5, row: 0, isFinal: false);

        service.CleanupMapData(table);
        serverApi.FinishMapWork(service);

        Assert.That(Directory.GetFiles(mapFolder), Is.Empty);
        Assert.That(table.Map.MapId, Is.Null, "the drop must not point to a deleted map");
    }

    [Test]
    public void LeaveNoMapBehindWhenANewTableIsPickedUpDuringItsFirstUpload()
    {
        Upload(5, row: 0, isFinal: false);

        service.ReleaseMapData(table);
        serverApi.FinishMapWork(service);

        Assert.That(Directory.GetFiles(mapFolder), Is.Empty);
    }

    [Test]
    public void EndADownloadReleasedBeforeTheMapWasReady()
    {
        UploadAndWait();
        FakePlayer reader = new("reader");
        service.StartCartographyDownloadSession(CartographyAction.DownloadMap, serverApi.World, reader, table.Block, table.Pos, table);

        service.EndCartographyDownloadSession(reader, table.Block, table);
        serverApi.FinishMapWork(service);

        // Without the final packet the client never finishes the download.
        List<MapSyncPacket> sent = [.. serverApi.Network.GetChannel(CartographyTableConstants.CHANNEL_DOWNLOAD_TO_CLIENT).ReceivedCalls()
            .Select(call => call.GetArguments().FirstOrDefault()).OfType<MapSyncPacket>()];
        Assert.That(sent, Has.Count.EqualTo(1));
        Assert.That(sent[0].IsFinalBatch, Is.True);
        Assert.That(sent[0].WaypointSyncResult, Is.Not.Null);
        Assert.That(table.IsBusy(), Is.False);
    }

    // More than one page of pieces, so the next one is read while the player is receiving.
    [Test]
    public void SendEveryPageOfALargeMap()
    {
        const int count = MapTransferSession.DefaultPageSize * 2 + 10;
        Upload(count, row: 0, isFinal: true);
        serverApi.FinishMapWork(service);
        Settings.TargetPacketBytes = 1000;
        FakePlayer reader = new("reader");

        service.StartCartographyDownloadSession(CartographyAction.DownloadMap, serverApi.World, reader, table.Block, table.Pos, table);
        MapTransferSession session = service.GetMapTransferSession(reader, table.Pos);
        for (int i = 0; i < count && !session.IsComplete; i++)
        {
            serverApi.FinishMapWork(service);
            service.OnDownloadAckFromClient(reader, new MapTransferAckPacket(table.Pos, 1));
        }

        Assert.That(session.IsComplete, Is.True);
        Assert.That(CountDownloadedPieces(), Is.EqualTo(count));
    }

    // The positions of the waypoints are saved as text.
    [Test]
    public void ReadNumbersLikeTheMainThread()
    {
        CultureInfo previous = CultureInfo.CurrentCulture;
        CultureInfo previousDefault = CultureInfo.DefaultThreadCurrentCulture;
        service.Dispose();
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.GetCultureInfo("it-IT");
            service = new ServerCartographyService(serverApi);
            using (ServerMapDB oldMap = new(serverApi))
            {
                string error = null;
                oldMap.OpenOrCreate(Path.Combine(mapFolder, $"{OldMapId}.db"), ref error, true, true, false);
                oldMap.CreateWaypoints([new CartographyWaypoint("guid", null, "owner", "Far", "palantir-manual", "1.5,2,3", 0, 0, 0, 0)]);
            }
            table.Map.WaypointCount = 1;

            Upload(1, row: 0, isFinal: true);
            serverApi.FinishMapWork(service);

            Assert.That(table.Map.PalantirWaypoints.Select(position => position.X), Is.EqualTo(new[] { 1.5 }));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
            CultureInfo.DefaultThreadCurrentCulture = previousDefault;
        }
    }

    [Test]
    public void ShareWaypointsWithoutTouchingTheGameFromTheWorker()
    {
        ServerWaypointManager manager = new(serverApi);
        FakePlayer reader = new("reader");
        using ServerMapDB mapDB = new(serverApi);
        string error = null;
        mapDB.OpenOrCreate(Path.Combine(mapFolder, "waypoints.db"), ref error, true, true, false);
        Waypoint home = new() { Guid = "home", Title = "Home", Icon = "home", OwningPlayerUid = player.PlayerUID, Position = new Vec3d(1.5, 2, 3) };
        Assert.That(manager.UpdateTableWaypoints(new WaypointSnapshot(player, DateTime.Now, [home], []), mapDB).Added, Is.EqualTo(1));

        List<Waypoint> gameWaypoints = [home];
        WaypointChanges changes = manager.GetPlayerChanges(new WaypointSnapshot(reader, DateTime.MinValue.AddYears(2000), [], []), mapDB);
        Assert.That(gameWaypoints, Has.Count.EqualTo(1), "nothing changes until the main thread applies it");
        Assert.That(manager.ApplyChanges(gameWaypoints, reader, changes).Added, Is.EqualTo(1));

        Assert.That(gameWaypoints[1].OwningPlayerUid, Is.EqualTo(reader.PlayerUID));
        Assert.That(gameWaypoints[1].Position.X, Is.EqualTo(1.5));
        // The game saves this list with the world, and only knows its own waypoint type.
        Assert.That(() => SerializerUtil.Serialize(gameWaypoints), Throws.Nothing);

        mapDB.DeleteWaypoints([new CartographyWaypoint(home)]);
        changes = manager.GetPlayerChanges(new WaypointSnapshot(reader, DateTime.Now.AddMinutes(-1), [gameWaypoints[1]], []), mapDB);
        Assert.That(manager.ApplyChanges(gameWaypoints, reader, changes).Deleted, Is.EqualTo(1));
        Assert.That(gameWaypoints, Is.EqualTo(new[] { home }));
    }

    [Test]
    public void FinishSavingWhenTheServerStops()
    {
        UploadAndWait();
        LockForAWhile(TableMapPath);
        Upload(5, row: 1, isFinal: false);

        service.Dispose();

        Assert.That(CountSavedPieces(TableMapPath), Is.EqualTo(15));
    }
}
