using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Kaisentlaia.KsCartographyTableMod.API.Common;
using Kaisentlaia.KsCartographyTableMod.API.Server;
using Kaisentlaia.KsCartographyTableMod.GameContent;
using Microsoft.Data.Sqlite;
using NSubstitute;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace KsCartographyTable.test.Unit;

/// <summary>
/// Two players share waypoints through a table. A player who has not downloaded the latest
/// changes must not undo them by uploading, and must still receive them afterwards.
/// </summary>
[TestFixture]
public class WaypointSharingShould
{
    private ServerCartographyService service;
    private FakeCoreServerApi serverApi;
    private BlockEntityCartographyTable table;
    private List<Waypoint> gameWaypoints;
    private FakePlayer owner;
    private FakePlayer friend;

    [SetUp]
    public void Setup()
    {
        // magic: without this any attempt to use Lang will fail with a System.IO.DirectoryNotFoundException
        string vsPath = Environment.GetEnvironmentVariable("VINTAGE_STORY");
        typeof(GamePaths).GetProperty("AssetsPath").GetSetMethod(true).Invoke(null, [Path.Combine(vsPath, "assets")]);
        SQLitePCL.Batteries.Init();

        table = new BlockEntityCartographyTable { Pos = new BlockPos(0, 0, 128), Block = new BlockCartographyTable() };
        serverApi = new FakeCoreServerApi($"waypoints-{Guid.NewGuid():N}", new FakeBlockAccessor(table));
        table.Initialize(serverApi);
        table.EnsureMap();

        WaypointMapLayer layer = (WaypointMapLayer)RuntimeHelpers.GetUninitializedObject(typeof(WaypointMapLayer));
        gameWaypoints = layer.Waypoints = [];
        WorldMapManager mapManager = (WorldMapManager)RuntimeHelpers.GetUninitializedObject(typeof(WorldMapManager));
        mapManager.MapLayers = [layer];
        typeof(WorldMapManager).GetField("api", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(mapManager, serverApi);
        serverApi.ModLoader.GetModSystem<WorldMapManager>().Returns(mapManager);

        Settings.Init(serverApi, "kscartographytable");
        Settings.Load();
        Settings.WaypointDownload = true;
        Settings.WaypointUpload = true;
        Lang.Load(serverApi.Logger, serverApi.Assets);

        service = new ServerCartographyService(serverApi);
        owner = new FakePlayer("owner");
        friend = new FakePlayer("friend");

        AddWaypoint(owner, "Home", x: 1);
        Upload(owner);
        Download(friend);
        Assert.That(WaypointsOf(friend).Single().Title, Is.EqualTo("Home"));
    }

    [TearDown]
    public void TearDown()
    {
        service.Dispose();
        Settings.WaypointDownload = false;
        Settings.WaypointUpload = false;
        Directory.Delete(Path.Combine(GamePaths.DataPath, "ModData", serverApi.World.SavegameIdentifier), true);
    }

    private void AddWaypoint(FakePlayer player, string title, int x)
    {
        gameWaypoints.Add(new Waypoint { Guid = Guid.NewGuid().ToString(), Title = title, Icon = "home", OwningPlayerUid = player.PlayerUID, Position = new Vec3d(x, 2, 3) });
    }

    private List<Waypoint> WaypointsOf(FakePlayer player)
    {
        return gameWaypoints.FindAll(waypoint => waypoint.OwningPlayerUid == player.PlayerUID);
    }

    private void Upload(FakePlayer player)
    {
        service.OnMapUploadRequest(player, new MapSyncPacket([], table.Pos, true, null, true));
        FinishAndLetTimePass();
    }

    private void Download(FakePlayer player)
    {
        service.StartCartographyDownloadSession(CartographyAction.DownloadMap, serverApi.World, player, table.Block, table.Pos, table);
        FinishAndLetTimePass();
        service.EndCartographyDownloadSession(player, table.Block, table);
        FinishAndLetTimePass();
    }

    // Changes are ordered by time, to the millisecond.
    private void FinishAndLetTimePass()
    {
        serverApi.FinishMapWork(service);
        // Errors in background work are only logged.
        serverApi.Logger.DidNotReceive().Error(Arg.Any<string>());
        Thread.Sleep(20);
    }

    private List<string> TitlesOnTheTable()
    {
        string path = Path.Combine(GamePaths.DataPath, "ModData", serverApi.World.SavegameIdentifier, CartographyTableConstants.MOD_ID, $"{table.Map.MapId}.db");
        using SqliteConnection connection = new($"Data Source={path};Mode=ReadOnly;Pooling=false");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT title FROM sharedwaypoints WHERE parentGuid IS NULL AND deleted=0 ORDER BY title";
        using SqliteDataReader reader = command.ExecuteReader();
        List<string> titles = [];
        while (reader.Read())
        {
            titles.Add(reader.GetString(0));
        }
        return titles;
    }

    private void OwnerRenamesHome(string title)
    {
        WaypointsOf(owner).Single().Title = title;
        Upload(owner);
        Assert.That(TitlesOnTheTable(), Is.EqualTo(new[] { title }));
    }

    [TestCase(false, TestName = "KeepANewerChange(friend changed nothing)")]
    [TestCase(true, TestName = "KeepANewerChange(friend changed it too)")]
    public void KeepANewerChange(bool friendChangedItToo)
    {
        OwnerRenamesHome("Castle");
        if (friendChangedItToo)
        {
            WaypointsOf(friend).Single().Title = "Hut";
        }

        Upload(friend);

        Assert.Multiple(() =>
        {
            Assert.That(TitlesOnTheTable(), Is.EqualTo(new[] { "Castle" }));
            Assert.That(serverApi.IngameErrors.Select(error => error.PlayerUid), Is.EqualTo(new[] { friend.PlayerUID }), "told to update first");
        });
    }

    [Test]
    public void TellThePlayerToUpdateFirstEvenIfSomethingElseWasUploaded()
    {
        OwnerRenamesHome("Castle");
        AddWaypoint(friend, "Mine", x: 50);

        Upload(friend);

        Assert.Multiple(() =>
        {
            Assert.That(TitlesOnTheTable(), Is.EqualTo(new[] { "Castle", "Mine" }));
            Assert.That(serverApi.IngameErrors.Select(error => error.PlayerUid), Is.EqualTo(new[] { friend.PlayerUID }));
        });
    }

    [Test]
    public void DeliverAChangeMissedBeforeUploading()
    {
        OwnerRenamesHome("Castle");

        Upload(friend);
        Download(friend);

        Assert.That(WaypointsOf(friend).Select(waypoint => waypoint.Title), Is.EqualTo(new[] { "Castle" }));
    }

    [Test]
    public void DeliverADeletionMissedBeforeUploading()
    {
        Waypoint home = WaypointsOf(owner).Single();
        new ServerWaypointManager(serverApi).AddDeletedWaypointId(home, owner);
        gameWaypoints.Remove(home);
        Upload(owner);
        Assert.That(TitlesOnTheTable(), Is.Empty);

        Upload(friend);
        Download(friend);

        Assert.That(WaypointsOf(friend), Is.Empty);
    }

    [Test]
    public void AcceptAChangeMadeAfterDownloadingTheLatest()
    {
        OwnerRenamesHome("Castle");
        Download(friend);
        WaypointsOf(friend).Single().Title = "Hut";

        Upload(friend);

        Assert.That(TitlesOnTheTable(), Is.EqualTo(new[] { "Hut" }));
        Assert.That(serverApi.IngameErrors, Is.Empty);
    }

    [Test]
    public void AcceptSeveralChangesFromAPlayerWhoOnlyUploads()
    {
        OwnerRenamesHome("Castle");
        OwnerRenamesHome("Fortress");

        Assert.That(serverApi.IngameErrors, Is.Empty);
    }
}
