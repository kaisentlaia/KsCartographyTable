using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Kaisentlaia.KsCartographyTableMod.API.Client;
using Kaisentlaia.KsCartographyTableMod.API.Common;
using Kaisentlaia.KsCartographyTableMod.GameContent;
using Microsoft.Data.Sqlite;
using NSubstitute;
using NSubstitute.Extensions;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace KsCartographyTable.test.Unit;

/// <summary>
/// The client must never wait for the player's map database on its main thread, or the game
/// freezes. The database is locked for a while, as a slow disk would. The game keeps it open
/// too, and uses it from a thread of its own.
/// </summary>
[TestFixture]
public class ClientBackgroundMapWorkShould
{
    private const int LockMs = 1500;
    private const int FreezeMs = 500;

    private ClientCartographyService service;
    private ICoreClientAPI clientApi;
    private IClientPlayer player;
    private BlockEntityCartographyTable table;
    private string mapPath;
    private MapDB gameMap;
    private Task unlock;
    private ConcurrentQueue<Action> mainThreadTasks;

    [SetUp]
    public void Setup()
    {
        // magic: without this any attempt to use Lang will fail with a System.IO.DirectoryNotFoundException
        string vsPath = Environment.GetEnvironmentVariable("VINTAGE_STORY");
        typeof(GamePaths).GetProperty("AssetsPath").GetSetMethod(true).Invoke(null, [Path.Combine(vsPath, "assets")]);
        SQLitePCL.Batteries.Init();

        string savegameIdentifier = $"clientmap-{Guid.NewGuid():N}";
        FakeCoreServerApi settingsApi = new(savegameIdentifier);
        Settings.Init(settingsApi, "kscartographytable");
        Settings.Load();
        Settings.WaypointDownload = false;
        Settings.WaypointUpload = false;
        Settings.TargetPacketBytes = 524288;
        Lang.Load(settingsApi.Logger, settingsApi.Assets);

        clientApi = Substitute.For<ICoreClientAPI>();
        clientApi.Side.Returns(EnumAppSide.Client);
        clientApi.World.SavegameIdentifier.Returns(savegameIdentifier);
        player = new FakeClientPlayer("player");
        // Set by type: reading the property would try to mock the player, which is not possible.
        clientApi.World.ReturnsForAll<IClientPlayer>(player);
        mainThreadTasks = new ConcurrentQueue<Action>();
        clientApi.Event.When(e => e.EnqueueMainThreadTask(Arg.Any<Action>(), Arg.Any<string>()))
            .Do(call => mainThreadTasks.Enqueue(call.Arg<Action>()));

        table = new BlockEntityCartographyTable { Pos = new BlockPos(0, 0, 128), Block = new BlockAdvancedCartographyTable() };
        table.Initialize(clientApi);
        table.EnsureMap();
        clientApi.World.BlockAccessor.GetBlockEntity(table.Pos).Returns(table);

        mapPath = Path.Combine(GamePaths.DataPath, "Maps", savegameIdentifier + ".db");
        Directory.CreateDirectory(Path.GetDirectoryName(mapPath));
        gameMap = new MapDB(settingsApi.Logger);
        string error = null;
        gameMap.OpenOrCreate(mapPath, ref error, true, true, false);
        Assert.That(error, Is.Null.Or.Empty);
        gameMap.SetMapPieces(MakePieces(10, row: 1));

        ChunkMapLayer layer = (ChunkMapLayer)RuntimeHelpers.GetUninitializedObject(typeof(ChunkMapLayer));
        typeof(ChunkMapLayer).GetField("mapdb", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(layer, gameMap);
        WorldMapManager mapManager = (WorldMapManager)RuntimeHelpers.GetUninitializedObject(typeof(WorldMapManager));
        mapManager.MapLayers = [layer];
        clientApi.ModLoader.GetModSystem<WorldMapManager>().Returns(mapManager);

        KsCartographyTableModSystem.ModCompatibilityManager = new ModCompatibilityManager(clientApi);
        service = new ClientCartographyService(clientApi);
        unlock = Task.CompletedTask;
    }

    [TearDown]
    public void TearDown()
    {
        unlock.Wait();
        service.Dispose();
        gameMap.Dispose();
        KsCartographyTableModSystem.ModCompatibilityManager = null;
        foreach (string file in Directory.GetFiles(Path.GetDirectoryName(mapPath), Path.GetFileName(mapPath) + "*"))
        {
            File.Delete(file);
        }
    }

    private static Dictionary<FastVec2i, MapPieceDB> MakePieces(int count, int row)
    {
        return Enumerable.Range(0, count).ToDictionary(x => new FastVec2i(x, row), x => new MapPieceDB { Pixels = [x] });
    }

    private void ReceivePieces(int count, bool isFinal)
    {
        service.OnMapDownloadRequest(new MapSyncPacket(MakePieces(count, row: 2), table.Pos, isFinal, new WaypointSyncResult(0, 0, 0, 0), false) { RequestAck = !isFinal });
    }

    private void StartUpload()
    {
        service.StartCartographyUploadSession(CartographyAction.UploadMap, clientApi.World, player, table.Pos, table.Block, table);
    }

    /// <summary> Runs the work queued for the main thread, as the game does every frame. </summary>
    private void RunMainThreadTasks()
    {
        while (mainThreadTasks.TryDequeue(out Action task))
        {
            task();
        }
    }

    private void RunUntil(Func<bool> condition)
    {
        Stopwatch timer = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.That(timer.Elapsed.TotalSeconds, Is.LessThan(10), "the background work did not finish");
            RunMainThreadTasks();
            Thread.Sleep(5);
        }
    }

    /// <summary> Blocks the map from another connection, and frees it after LockMs. </summary>
    private void LockForAWhile()
    {
        SqliteConnection connection = new($"Data Source={mapPath};Pooling=false");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "BEGIN IMMEDIATE";
        command.ExecuteNonQuery();
        unlock = Task.Run(async () =>
        {
            await Task.Delay(LockMs);
            connection.Dispose();
        });
    }

    private static void AssertDoesNotFreeze(TestDelegate clientWork)
    {
        Stopwatch timer = Stopwatch.StartNew();
        clientWork();
        Assert.That(timer.ElapsedMilliseconds, Is.LessThan(FreezeMs), "the game froze waiting for the database");
    }

    private int CountAcks()
    {
        return clientApi.Network.GetChannel(CartographyTableConstants.CHANNEL_DOWNLOAD_TO_CLIENT).ReceivedCalls()
            .Count(call => call.GetArguments().FirstOrDefault() is MapTransferAckPacket);
    }

    private List<MapSyncPacket> GetUploadedPackets()
    {
        return [.. clientApi.Network.GetChannel(CartographyTableConstants.CHANNEL_UPLOAD_TO_SERVER).ReceivedCalls()
            .Select(call => call.GetArguments().FirstOrDefault()).OfType<MapSyncPacket>()];
    }

    private int CountSavedPieces()
    {
        using SqliteConnection connection = new($"Data Source={mapPath};Pooling=false");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM mappiece";
        return Convert.ToInt32(command.ExecuteScalar());
    }

    [Test]
    public void NotFreezeWhileDownloadedPiecesAreSaved()
    {
        LockForAWhile();

        AssertDoesNotFreeze(() => ReceivePieces(5, isFinal: false));

        RunMainThreadTasks();
        Assert.That(CountAcks(), Is.Zero, "the server must not send more until the pieces are saved");
        RunUntil(() => CountAcks() == 1);
        Assert.That(CountSavedPieces(), Is.EqualTo(15));
    }

    [Test]
    public void EndTheDownloadOnlyWhenEverythingIsSaved()
    {
        table.SetWriting(true);
        LockForAWhile();

        AssertDoesNotFreeze(() => ReceivePieces(5, isFinal: true));

        RunMainThreadTasks();
        Assert.That(table.Map.IsWriting, Is.True);
        RunUntil(() => !table.Map.IsWriting);
        Assert.That(CountSavedPieces(), Is.EqualTo(15));
    }

    [Test]
    public void NotFreezeWhileTheMapIsReadForAnUpload()
    {
        // The first upload also adds an index to the map, and has to wait for the lock.
        LockForAWhile();

        AssertDoesNotFreeze(StartUpload);

        Assert.That(table.Map.IsWriting, Is.True, "the player sees that the upload has started");
        RunUntil(() => GetUploadedPackets().Any(packet => packet.IsFinalBatch));
        Assert.That(GetUploadedPackets().Sum(packet => packet.Pieces.Count), Is.EqualTo(10));
    }

    [Test]
    public void SavePiecesWhileTheGameIsSavingItsOwn()
    {
        SqliteConnection gameConnection = (SqliteConnection)typeof(MapDB).GetField("sqliteConn", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(gameMap);
        using (SqliteTransaction gameSave = gameConnection.BeginTransaction())
        {
            Assert.That(() => ReceivePieces(5, isFinal: false), Throws.Nothing);
            gameSave.Commit();
        }

        RunUntil(() => CountAcks() == 1);
        Assert.That(CountSavedPieces(), Is.EqualTo(15));
    }

    [Test]
    public void LeaveTheMapOpenForTheGame()
    {
        ReceivePieces(5, isFinal: true);
        RunUntil(() => CountSavedPieces() == 15);

        service.Dispose();

        Assert.That(() => gameMap.GetMapPiece(new FastVec2i(0, 1)), Throws.Nothing);
    }

    [Test]
    public void EndAnUploadReleasedRightAway()
    {
        StartUpload();
        service.EndCartographyUploadSession(player, table.Block, table);

        // Without the final packet the server never finishes the upload.
        RunUntil(() => GetUploadedPackets().Any(packet => packet.IsFinalBatch));
        Assert.That(GetUploadedPackets().Count(packet => packet.IsFinalBatch), Is.EqualTo(1));
        Assert.That(table.IsBusy(), Is.False);
    }

    [Test]
    public void FinishSavingWhenLeavingTheWorld()
    {
        LockForAWhile();
        ReceivePieces(5, isFinal: false);

        service.Dispose();

        Assert.That(CountSavedPieces(), Is.EqualTo(15));
    }

    // What the patch below received, and whether it takes over saving the pieces.
    private static int piecesGivenToFastMap;
    private static bool fastMapSavesThePieces;
    private static PropertyInfo piecesProperty;

    /// <summary>
    /// Patches the mod exactly as FastMap (122.6.0) does. The names of the class, the method,
    /// its parameter and the Pieces property all matter: FastMap looks for them.
    /// </summary>
    private static void InstallFastMapPatch(Harmony harmony)
    {
        Type type = AccessTools.TypeByName("Kaisentlaia.KsCartographyTableMod.GameContent.PlayerMapManager");
        MethodInfo method = type?.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(m => m.Name == "UpdateMap" && m.GetParameters().Length == 1);
        Assert.That(method, Is.Not.Null, "FastMap can't find PlayerMapManager.UpdateMap, so its compatibility patch is not installed");
        piecesProperty = method.GetParameters()[0].ParameterType.GetProperty("Pieces", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.That(piecesProperty, Is.Not.Null, "FastMap can't find the map pieces");
        harmony.Patch(method, new HarmonyMethod(typeof(ClientBackgroundMapWorkShould).GetMethod(nameof(UpdateMapPrefix), BindingFlags.Static | BindingFlags.NonPublic)));
    }

    private static bool UpdateMapPrefix(object packet)
    {
        if (piecesProperty.GetValue(packet) is IReadOnlyDictionary<FastVec2i, MapPieceDB> pieces)
        {
            piecesGivenToFastMap += pieces.Count;
        }
        return !fastMapSavesThePieces;
    }

    [TestCase(true, 10, TestName = "GiveDownloadedPiecesToFastMap")]
    [TestCase(false, 15, TestName = "SavePiecesThatFastMapDoesNotHandle")]
    public void WorkWithFastMap(bool fastMapSaves, int expectedSavedPieces)
    {
        piecesGivenToFastMap = 0;
        fastMapSavesThePieces = fastMapSaves;
        Harmony harmony = new("test.fastmap.compat.kscartographytable");
        try
        {
            InstallFastMapPatch(harmony);

            ReceivePieces(5, isFinal: false);
            RunUntil(() => CountAcks() == 1);

            Assert.That(piecesGivenToFastMap, Is.EqualTo(5));
            Assert.That(CountSavedPieces(), Is.EqualTo(expectedSavedPieces));
        }
        finally
        {
            harmony.UnpatchAll(harmony.Id);
        }
    }
}
