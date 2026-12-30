using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Kaisentlaia.KsCartographyTableMod.API.Common;
using Kaisentlaia.KsCartographyTableMod.API.Server;
using Kaisentlaia.KsCartographyTableMod.GameContent;
using Microsoft.Data.Sqlite;
using NSubstitute;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace KsCartographyTable.test.Unit;

/// <summary>
/// Every placed table owns its map. The map must follow the table when it is turned or its
/// quill is taken (both change the block, and so the block id), and must not be shared
/// with other tables, even when they are the same block.
/// </summary>
[TestFixture]
public class TableMapStorageShould
{
    private const int FilledNorthId = 101;
    private const int EmptyNorthId = 102;
    private const int FilledEastId = 103;

    private ServerCartographyService service;
    private FakeCoreServerApi serverApi;
    private BlockAdvancedCartographyTable filledNorth;
    private BlockAdvancedCartographyTable emptyNorth;
    private BlockAdvancedCartographyTable filledEast;
    private BlockEntityCartographyTable table;
    private BlockEntityCartographyTable otherTable;
    private string mapFolder;

    [SetUp]
    public void Setup()
    {
        // magic: without this any attempt to use Lang will fail with a System.IO.DirectoryNotFoundException
        string vsPath = Environment.GetEnvironmentVariable("VINTAGE_STORY");
        typeof(GamePaths).GetProperty("AssetsPath").GetSetMethod(true).Invoke(null, [Path.Combine(vsPath, "assets")]);
        SQLitePCL.Batteries.Init();

        filledNorth = MakeBlock(FilledNorthId, "filled", "north");
        emptyNorth = MakeBlock(EmptyNorthId, "empty", "north");
        filledEast = MakeBlock(FilledEastId, "filled", "east");

        table = MakeTable(filledNorth, new BlockPos(0, 0, 128));
        otherTable = MakeTable(filledNorth, new BlockPos(10, 0, 128));

        FakeBlockAccessor blockAccessor = new(table);
        blockAccessor.OtherBlockEntities[otherTable.Pos] = otherTable;
        serverApi = new FakeCoreServerApi($"tablemaps-{Guid.NewGuid():N}", blockAccessor);
        ((FakeServerWorldAccessor)serverApi.World).RegisteredBlocks.AddRange([filledNorth, emptyNorth, filledEast]);
        table.Api = serverApi;
        otherTable.Api = serverApi;

        Settings.Init(serverApi, "kscartographytable");
        Settings.Load();
        Settings.WaypointDownload = false;
        Settings.WaypointUpload = false;
        Settings.TargetPacketBytes = 524288;
        Lang.Load(serverApi.Logger, serverApi.Assets);

        service = new ServerCartographyService(serverApi);
        mapFolder = Path.Combine(GamePaths.DataPath, "ModData", serverApi.World.SavegameIdentifier, CartographyTableConstants.MOD_ID);
        Directory.CreateDirectory(mapFolder);
    }

    [TearDown]
    public void TearDown()
    {
        service.Dispose();
        Directory.Delete(Path.GetDirectoryName(mapFolder), true);
    }

    private static BlockAdvancedCartographyTable MakeBlock(int id, string state, string side)
    {
        BlockAdvancedCartographyTable block = Substitute.For<BlockAdvancedCartographyTable>();
        block.Id.Returns(id);
        block.BlockId = id;
        block.Code = new AssetLocation(CartographyTableConstants.MOD_ID, $"advancedcartographytable-{state}-{side}");
        block.VariantStrict["state"] = state;
        block.VariantStrict["side"] = side;
        return block;
    }

    private static BlockEntityCartographyTable MakeTable(Block block, BlockPos pos)
    {
        BlockEntityCartographyTable blockEntity = Substitute.For<BlockEntityCartographyTable>();
        blockEntity.Pos = pos;
        blockEntity.Block = block;
        return blockEntity;
    }

    private static Dictionary<FastVec2i, MapPieceDB> MakePieces(int count, int startX = 0)
    {
        return Enumerable.Range(startX, count).ToDictionary(x => new FastVec2i(x, 7), x => new MapPieceDB { Pixels = [x, x, x] });
    }

    private void Upload(BlockEntityCartographyTable blockEntity, Dictionary<FastVec2i, MapPieceDB> pieces)
    {
        service.OnMapUploadRequest(new FakePlayer(Guid.NewGuid().ToString()), new MapSyncPacket(pieces, blockEntity.Pos, true, null, false));
        serverApi.FinishMapWork(service);
    }

    /// <summary> How many pieces a player who has none of them gets from the table. </summary>
    private int CountDownloadablePieces(BlockEntityCartographyTable blockEntity)
    {
        FakePlayer player = new(Guid.NewGuid().ToString());
        service.StartCartographyDownloadSession(CartographyAction.DownloadMap, serverApi.World, player, blockEntity.Block, blockEntity.Pos, blockEntity);
        serverApi.FinishMapWork(service);
        int count = service.GetMapTransferSession(player, blockEntity.Pos).SentChunkCount;
        service.EndCartographyDownloadSession(player, blockEntity.Block, blockEntity);
        return count;
    }

    /// <summary> Creates a map saved by an older version, named after the block id. </summary>
    private void CreateOldMap(int blockId, Dictionary<FastVec2i, MapPieceDB> pieces)
    {
        using ServerMapDB mapDB = OpenOldMap(blockId);
        mapDB.SetMapPieces(pieces);
    }

    /// <summary> A table used with an older version already lists what is on its map. </summary>
    private static void MarkAsUsedWithAnOlderVersion(BlockEntityCartographyTable blockEntity)
    {
        blockEntity.EnsureMap();
        blockEntity.Map.ExploredAreasIds = [.. MakePieces(10).Keys.Select(position => position.ToChunkIndex())];
    }

    private ServerMapDB OpenOldMap(int blockId)
    {
        ServerMapDB mapDB = new(serverApi);
        string error = null;
        mapDB.OpenOrCreate(Path.Combine(mapFolder, $"{blockId}.db"), ref error, true, true, false);
        Assert.That(error, Is.Null.Or.Empty);
        return mapDB;
    }

    [Test]
    public void KeepTheMapWhenTheTableIsPickedUpAndPlacedFacingAnotherWay()
    {
        Upload(table, MakePieces(10));

        service.ReleaseMapData(table);
        serverApi.FinishMapWork(service);
        BlockEntityCartographyTable placedAgain = PlaceCopyOf(table, filledEast);

        Assert.That(CountDownloadablePieces(placedAgain), Is.EqualTo(10));
        Assert.That(placedAgain.Map.MapId, Is.EqualTo(table.Map.MapId), "moving a table must not duplicate its map");
    }

    /// <summary> Places an item holding the table's saved state, as its drop does. </summary>
    private BlockEntityCartographyTable PlaceCopyOf(BlockEntityCartographyTable original, Block block)
    {
        TreeAttribute itemData = new();
        original.Map.Serialize(itemData);
        BlockEntityCartographyTable placed = MakeTable(block, new BlockPos(20, 0, 128));
        placed.Api = serverApi;
        placed.EnsureMap();
        placed.Map.Deserialize(itemData);
        return placed;
    }

    [Test]
    public void KeepTheMapOfTheOriginalWhenADuplicateIsWipedOrDestroyed()
    {
        Upload(table, MakePieces(10));
        BlockEntityCartographyTable neverUsedCopy = PlaceCopyOf(table, filledNorth);
        service.CleanupMapData(neverUsedCopy);
        serverApi.FinishMapWork(service);
        Assert.That(CountDownloadablePieces(table), Is.EqualTo(10));

        BlockEntityCartographyTable usedCopy = PlaceCopyOf(table, filledNorth);
        Assert.That(CountDownloadablePieces(usedCopy), Is.EqualTo(10));
        service.WipeTableMap(usedCopy.Block, new FakePlayer("wiper"), usedCopy);
        service.CleanupMapData(usedCopy);
        serverApi.FinishMapWork(service);

        Assert.That(CountDownloadablePieces(table), Is.EqualTo(10));
    }

    [Test]
    public void DeleteTheMapFileOfADestroyedTable()
    {
        Upload(table, MakePieces(10));
        Assert.That(Directory.GetFiles(mapFolder, "*.db"), Has.Length.EqualTo(1));

        service.CleanupMapData(table);
        serverApi.FinishMapWork(service);

        Assert.That(Directory.GetFiles(mapFolder), Is.Empty);
        Assert.That(table.Map.Empty, Is.True);
    }

    [Test]
    public void CopyTheWaypointsOfAnOldTableWithoutMapPieces()
    {
        using (ServerMapDB oldMap = OpenOldMap(FilledNorthId))
        {
            oldMap.CreateWaypoints([new CartographyWaypoint("guid", null, "owner", "Home", "home", "1,2,3", 0, 0, 0, 0)]);
        }
        table.EnsureMap();
        table.Map.WaypointCount = 1;

        CountDownloadablePieces(table);
        service.Dispose(); // closes the database, so it can be opened here

        using ServerMapDB newMap = new(serverApi);
        string error = null;
        newMap.OpenOrCreate(Path.Combine(mapFolder, $"{table.Map.MapId}.db"), ref error, true, true, false);
        Assert.That(newMap.GetPlayerSharedWaypoints(new FakePlayer("owner")).Select(waypoint => waypoint.Title), Is.EqualTo(new[] { "Home" }));
    }

    [Test]
    public void CopyOldMapsThatLackSomeTables()
    {
        CreateOldMap(FilledNorthId, MakePieces(10));
        using (SqliteConnection connection = new($"Data Source={Path.Combine(mapFolder, $"{FilledNorthId}.db")};Pooling=false"))
        {
            connection.Open();
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = "DROP TABLE sharedwaypoints; DROP TABLE tableposition;";
            command.ExecuteNonQuery();
        }
        MarkAsUsedWithAnOlderVersion(table);

        Assert.That(CountDownloadablePieces(table), Is.EqualTo(10));
    }

    [Test]
    public void NotListPiecesMissingFromTheMapOfAnOldTable()
    {
        // The table was turned in the past, so the map for its current block lacks some
        // pieces. While they are listed, no player uploads them again.
        CreateOldMap(FilledNorthId, MakePieces(4));
        MarkAsUsedWithAnOlderVersion(table);

        CountDownloadablePieces(table);

        Assert.That(table.Map.ExploredAreasIds, Has.Count.EqualTo(4));
    }

    [Test]
    public void IgnoreMapIdsThatAreNotGenerated()
    {
        TreeAttribute itemData = new();
        itemData.SetString("MapId", "../../other");
        table.EnsureMap();

        table.Map.Deserialize(itemData);

        Assert.That(table.Map.MapId, Is.Null);
    }

    [Test]
    public void KeepTheMapWhenTheQuillIsTaken()
    {
        Upload(table, MakePieces(10));

        table.Block = emptyNorth;

        Assert.That(CountDownloadablePieces(table), Is.EqualTo(10));
    }

    [Test]
    public void KeepTheMapsOfOtherTablesWhenOneIsDestroyed()
    {
        Upload(table, MakePieces(10));
        Upload(otherTable, MakePieces(5, startX: 100));

        service.CleanupMapData(table);
        serverApi.FinishMapWork(service);

        Assert.That(CountDownloadablePieces(otherTable), Is.EqualTo(5));
    }

    [Test]
    public void KeepTheMapsOfOtherTablesWhenOneIsWiped()
    {
        Upload(table, MakePieces(10));
        Upload(otherTable, MakePieces(5, startX: 100));

        service.WipeTableMap(table.Block, new FakePlayer("wiper"), table);
        serverApi.FinishMapWork(service);

        Assert.That(CountDownloadablePieces(table), Is.Zero);
        Assert.That(CountDownloadablePieces(otherTable), Is.EqualTo(5));
    }

    [Test]
    public void GiveEachOldTableItsOwnCopyOfTheMapTheyShared()
    {
        CreateOldMap(FilledNorthId, MakePieces(10));
        MarkAsUsedWithAnOlderVersion(table);
        MarkAsUsedWithAnOlderVersion(otherTable);

        Assert.That(CountDownloadablePieces(table), Is.EqualTo(10));
        service.WipeTableMap(table.Block, new FakePlayer("wiper"), table);
        serverApi.FinishMapWork(service);

        Assert.That(CountDownloadablePieces(otherTable), Is.EqualTo(10));
        using ServerMapDB oldMap = OpenOldMap(FilledNorthId);
        Assert.That(oldMap.GetMapPieceCount(), Is.EqualTo(10), "the old file stays as a backup");
    }

    [Test]
    public void RecoverWhatAnOldTableSavedWithAndWithoutTheQuill()
    {
        CreateOldMap(FilledNorthId, MakePieces(10));
        CreateOldMap(EmptyNorthId, MakePieces(5, startX: 100));
        MarkAsUsedWithAnOlderVersion(table);

        Assert.That(CountDownloadablePieces(table), Is.EqualTo(15));
    }

    [Test]
    public void StartNewTablesWithAnEmptyMap()
    {
        CreateOldMap(FilledNorthId, MakePieces(10));

        Assert.That(CountDownloadablePieces(table), Is.Zero);
    }
}
