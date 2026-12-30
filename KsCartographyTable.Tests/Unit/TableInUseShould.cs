using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Kaisentlaia.KsCartographyTableMod.API.Common;
using Kaisentlaia.KsCartographyTableMod.API.Server;
using Kaisentlaia.KsCartographyTableMod.GameContent;
using NSubstitute;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace KsCartographyTable.test.Unit;

/// <summary>
/// Only one player at a time can upload, download, wipe or ponder on a table. Taking the
/// quill or putting it back is always allowed, and must not disturb who is using the table.
/// </summary>
[TestFixture]
public class TableInUseShould
{
    private ServerCartographyService service;
    private FakeCoreServerApi serverApi;
    private BlockAdvancedCartographyTable block;
    private BlockEntityCartographyTable table;
    private FakePlayer firstPlayer;
    private FakePlayer secondPlayer;

    [SetUp]
    public void Setup()
    {
        // magic: without this any attempt to use Lang will fail with a System.IO.DirectoryNotFoundException
        string vsPath = Environment.GetEnvironmentVariable("VINTAGE_STORY");
        typeof(GamePaths).GetProperty("AssetsPath").GetSetMethod(true).Invoke(null, [Path.Combine(vsPath, "assets")]);
        SQLitePCL.Batteries.Init();

        table = new BlockEntityCartographyTable { Pos = new BlockPos(0, 0, 128) };
        serverApi = new FakeCoreServerApi($"tableinuse-{Guid.NewGuid():N}", new FakeBlockAccessor(table));
        block = MakeBlock(1, "filled", serverApi);
        ((FakeServerWorldAccessor)serverApi.World).RegisteredBlocks.AddRange([block, MakeBlock(2, "empty", serverApi)]);
        table.Block = block;
        table.Initialize(serverApi);
        table.EnsureMap();

        Settings.Init(serverApi, "kscartographytable");
        Settings.Load();
        Settings.WaypointDownload = false;
        Settings.WaypointUpload = false;
        Settings.TargetPacketBytes = 524288;
        Lang.Load(serverApi.Logger, serverApi.Assets);

        service = new ServerCartographyService(serverApi);
        KsCartographyTableModSystem.ServerCartographyService = service;
        firstPlayer = new FakePlayer("first");
        secondPlayer = new FakePlayer("second");

        // Enough pieces to keep a download going: one per packet, and nothing acks them.
        UploadBatch(new FakePlayer("earlier"), 10, isFinal: true);
        Settings.TargetPacketBytes = 1;
    }

    [TearDown]
    public void TearDown()
    {
        Settings.TargetPacketBytes = 524288;
        KsCartographyTableModSystem.ServerCartographyService = null;
        service.Dispose();
        Directory.Delete(Path.Combine(GamePaths.DataPath, "ModData", serverApi.World.SavegameIdentifier), true);
    }

    private static BlockAdvancedCartographyTable MakeBlock(int id, string state, ICoreAPI api)
    {
        BlockAdvancedCartographyTable block = new()
        {
            BlockId = id,
            Code = new AssetLocation(CartographyTableConstants.MOD_ID, $"advancedcartographytable-{state}-north")
        };
        block.VariantStrict["state"] = state;
        block.VariantStrict["side"] = "north";
        typeof(CollectibleObject).GetField("api", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(block, api);
        return block;
    }

    private void UploadBatch(FakePlayer player, int count, bool isFinal)
    {
        var pieces = Enumerable.Range(0, count).ToDictionary(x => new FastVec2i(x, 7), x => new MapPieceDB { Pixels = [x] });
        service.OnMapUploadRequest(player, new MapSyncPacket(pieces, table.Pos, isFinal, null, false));
        serverApi.FinishMapWork(service);
    }

    private static void Hold(FakePlayer player, string itemCode)
    {
        ItemStack stack = itemCode == null ? null : new ItemStack(new Item(1) { Code = new AssetLocation(CartographyTableConstants.MOD_ID, itemCode) });
        ItemSlot slot = new DummySlot(stack);
        player.InventoryManager.ActiveHotbarSlot.Returns(slot);
    }

    /// <summary> Puts the right item in the player's hand, and returns where to click. </summary>
    private BlockSelection Prepare(FakePlayer player, CartographyAction action)
    {
        Hold(player, action switch
        {
            CartographyAction.UploadMap or CartographyAction.DownloadMap or CartographyAction.PutQuill => "quill",
            CartographyAction.PonderMap => "palantir",
            _ => null
        });
        EnumTool? tool = action == CartographyAction.WipeTable ? EnumTool.Knife : null;
        player.InventoryManager.ActiveTool.Returns(tool);
        player.Entity.Controls.Sprint = action == CartographyAction.DownloadMap;
        bool onQuill = action is CartographyAction.TakeQuill or CartographyAction.PutQuill;
        return new BlockSelection
        {
            Position = table.Pos,
            SelectionBoxIndex = onQuill ? CartographyTableSelectionBoxesEnum.InkAndQuill : CartographyTableSelectionBoxesEnum.MapArea
        };
    }

    private bool Start(FakePlayer player, CartographyAction action)
    {
        BlockSelection blockSel = Prepare(player, action);
        if (action == CartographyAction.UploadMap && !table.IsBusy())
        {
            // The first pieces may also arrive before the server knows that the player started.
            UploadBatch(player, 1, isFinal: false);
        }
        return block.OnBlockInteractStart(serverApi.World, player, blockSel);
    }

    [TestCase(CartographyAction.DownloadMap, CartographyAction.UploadMap)]
    [TestCase(CartographyAction.DownloadMap, CartographyAction.DownloadMap)]
    [TestCase(CartographyAction.DownloadMap, CartographyAction.WipeTable)]
    [TestCase(CartographyAction.DownloadMap, CartographyAction.PonderMap)]
    [TestCase(CartographyAction.UploadMap, CartographyAction.UploadMap)]
    [TestCase(CartographyAction.UploadMap, CartographyAction.DownloadMap)]
    [TestCase(CartographyAction.WipeTable, CartographyAction.DownloadMap)]
    [TestCase(CartographyAction.PonderMap, CartographyAction.UploadMap)]
    public void RefuseASecondPlayer(CartographyAction first, CartographyAction second)
    {
        Assert.That(Start(firstPlayer, first), Is.True);

        Assert.That(Start(secondPlayer, second), Is.False);
    }

    // The client reads its map before sending the first pieces, which can take a while.
    [Test]
    public void RefuseASecondPlayerBeforeTheFirstPiecesArrive()
    {
        block.OnBlockInteractStart(serverApi.World, firstPlayer, Prepare(firstPlayer, CartographyAction.UploadMap));

        Assert.That(Start(secondPlayer, CartographyAction.DownloadMap), Is.False);
    }

    [Test]
    public void TellTheSecondPlayerToWaitOnTheirOwnClient()
    {
        Start(firstPlayer, CartographyAction.DownloadMap);

        // What the second player's game knows about the table is what the server sends.
        TreeAttribute sentToClients = new();
        table.ToTreeAttributes(sentToClients);
        ICoreClientAPI clientApi = Substitute.For<ICoreClientAPI>();
        clientApi.Side.Returns(EnumAppSide.Client);
        BlockEntityCartographyTable clientTable = new() { Pos = table.Pos, Block = block };
        clientTable.Initialize(clientApi);
        clientTable.FromTreeAttributes(sentToClients, clientApi.World);
        clientApi.World.BlockAccessor.GetBlockEntity(table.Pos).Returns(clientTable);
        BlockAdvancedCartographyTable clientBlock = MakeBlock(1, "filled", clientApi);

        bool started = clientBlock.OnBlockInteractStart(clientApi.World, secondPlayer, Prepare(secondPlayer, CartographyAction.WipeTable));

        Assert.That(started, Is.False);
        clientApi.Received().TriggerIngameError(Arg.Any<object>(), "mapfailure", Arg.Any<string>());
    }

    // allowMap is the world's own setting: it turns the map window on or off.
    [TestCase(true)]
    [TestCase(false)]
    public void LeaveTheMapWindowAsTheWorldAllowsIt(bool allowMap)
    {
        ICoreClientAPI clientApi = Substitute.For<ICoreClientAPI>();
        clientApi.Side.Returns(EnumAppSide.Client);
        TreeAttribute worldConfig = new();
        worldConfig.SetBool("allowMap", allowMap);
        clientApi.World.Config.Returns(worldConfig);
        BlockEntityCartographyTable clientTable = new() { Pos = table.Pos, Block = block };
        clientTable.Initialize(clientApi);
        void ReceiveUpdate()
        {
            TreeAttribute sentToClients = new();
            table.ToTreeAttributes(sentToClients);
            clientTable.FromTreeAttributes(sentToClients, clientApi.World);
        }

        Assert.Multiple(() =>
        {
            Start(firstPlayer, CartographyAction.DownloadMap);
            ReceiveUpdate();
            Assert.That(clientTable.Map.IsWriting, Is.True);
            Assert.That(worldConfig.GetBool("allowMap"), Is.EqualTo(allowMap), "while a nearby player uses the table");

            block.OnBlockInteractStop(1, serverApi.World, firstPlayer, Prepare(firstPlayer, CartographyAction.DownloadMap));
            ReceiveUpdate();
            Assert.That(clientTable.Map.IsWriting, Is.False);
            Assert.That(worldConfig.GetBool("allowMap"), Is.EqualTo(allowMap), "after a nearby player used the table");

            clientTable.SetWriting(true);
            Assert.That(worldConfig.GetBool("allowMap"), Is.EqualTo(allowMap), "while using the table");

            clientTable.SetWriting(false);
            Assert.That(worldConfig.GetBool("allowMap"), Is.EqualTo(allowMap), "after using the table");
        });
    }

    [Test]
    public void KeepWritingForTheFirstPlayerWhenAnotherUploadEnds()
    {
        Start(firstPlayer, CartographyAction.DownloadMap);

        // Sent before the second player's game knew that the table was in use.
        UploadBatch(secondPlayer, 0, isFinal: true);

        Assert.That(table.Map.IsWriting, Is.True);
    }

    // Right after the quill is taken or put back the button is still held, and the quill has
    // moved into or out of the hand: the next step sees the opposite action.
    [TestCase(CartographyAction.TakeQuill, CartographyAction.PutQuill)]
    [TestCase(CartographyAction.PutQuill, CartographyAction.TakeQuill)]
    public void KeepWritingForTheFirstPlayerWhenAnotherMovesTheQuill(CartographyAction action, CartographyAction seenNext)
    {
        Start(firstPlayer, CartographyAction.DownloadMap);
        if (action == CartographyAction.PutQuill)
        {
            block = (BlockAdvancedCartographyTable)serverApi.World.GetBlock(block.CodeWithVariant("state", "empty"));
        }
        secondPlayer.InventoryManager.TryGiveItemstack(Arg.Any<ItemStack>(), Arg.Any<bool>()).Returns(true);

        Assert.That(Start(secondPlayer, action), Is.True, "moving the quill is always allowed");
        block.OnBlockInteractStep(0.02f, serverApi.World, secondPlayer, Prepare(secondPlayer, seenNext));

        Assert.That(table.Map.IsWriting, Is.True);
    }

    [TestCase(CartographyAction.DownloadMap)]
    [TestCase(CartographyAction.WipeTable)]
    public void BeFreeAfterThePlayerDisconnects(CartographyAction action)
    {
        Start(firstPlayer, action);

        service.CleanupPlayerSessions(firstPlayer);

        Assert.That(table.IsBusy(), Is.False);
        Assert.That(Start(secondPlayer, CartographyAction.DownloadMap), Is.True);
    }

    [TestCase(CartographyAction.DownloadMap)]
    [TestCase(CartographyAction.WipeTable)]
    public void BeFreeAfterThePlayerStops(CartographyAction action)
    {
        Start(firstPlayer, action);

        block.OnBlockInteractStop(1, serverApi.World, firstPlayer, Prepare(firstPlayer, action));

        Assert.That(table.IsBusy(), Is.False);
        Assert.That(Start(secondPlayer, CartographyAction.DownloadMap), Is.True);
    }

    // E.g. a player who lets go of the button while aiming at the other half of the table.
    [Test]
    public void BeFreeWhenTheUserGoesQuiet()
    {
        FakeServerWorldAccessor world = (FakeServerWorldAccessor)serverApi.World;
        Start(firstPlayer, CartographyAction.DownloadMap);

        world.SkippedMilliseconds += 4000;
        block.OnBlockInteractStep(4, world, firstPlayer, Prepare(firstPlayer, CartographyAction.DownloadMap));
        world.SkippedMilliseconds += 4000;
        table.ReleaseInactiveUser(1);
        Assert.That(Start(secondPlayer, CartographyAction.DownloadMap), Is.False, "the first player is still holding the button");

        world.SkippedMilliseconds += 4000;
        table.ReleaseInactiveUser(1);
        Assert.That(Start(secondPlayer, CartographyAction.DownloadMap), Is.True);
    }

    [Test]
    public void OnlyAnimateThePlayerUsingIt()
    {
        Start(firstPlayer, CartographyAction.DownloadMap);

        Assert.That(table.GetWritingAnimation(firstPlayer.PlayerUID), Is.EqualTo("mapwrite"));
        Assert.That(table.GetWritingAnimation(secondPlayer.PlayerUID), Is.Null);
    }

    [Test]
    public void BeFreeWhenLoadedAfterTheServerStoppedMidDownload()
    {
        Start(firstPlayer, CartographyAction.DownloadMap);
        TreeAttribute saved = new();
        table.ToTreeAttributes(saved);

        BlockEntityCartographyTable loaded = new() { Pos = table.Pos, Block = block };
        Settings.VerboseDebug = true; // the game loads the data before the table can log
        try
        {
            loaded.FromTreeAttributes(saved, serverApi.World);
        }
        finally
        {
            Settings.VerboseDebug = false;
        }
        loaded.Initialize(serverApi);

        Assert.That(loaded.IsBusy(), Is.False);
    }
}
