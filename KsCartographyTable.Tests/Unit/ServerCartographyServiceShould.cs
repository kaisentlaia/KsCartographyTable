using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Kaisentlaia.KsCartographyTableMod.API.Common;
using Kaisentlaia.KsCartographyTableMod.API.Server;
using Kaisentlaia.KsCartographyTableMod.GameContent;
using NSubstitute;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Vintagestory.GameContent;

namespace KsCartographyTable.test.Unit;

[TestFixture("map upload")]
public class ServerCartographyServiceShould(string savegameIdentifier)
{
    private ServerCartographyService serverCartographyService;
    private FakeCoreServerApi fakeCoreServerApi;
    private FakeBlockAccessor fakeBlockAccessor;
    private FakePlayer fakePlayer1;
    private FakePlayer fakePlayer2;
    private BlockAdvancedCartographyTable fakeTable;
    private BlockEntityCartographyTable fakeBlockEntity;

    private List<MapSyncPacket> packets = [];

    private readonly List<ulong> chunkIds = [
        2137551552120,
        2137551552121,
        2137551552122,
        2137551552123,
        2137551552124,
        2137551552125,
        2137551552126,
        2137551552127,
        2137551552128,
        2137551552129
    ];

    [SetUp]
    public void Setup()
    {
        // magic: without this any attempt to use Lang will fail with a System.IO.DirectoryNotFoundException
        string vsPath = Environment.GetEnvironmentVariable("VINTAGE_STORY");
        PropertyInfo assetsPathProp = typeof(GamePaths).GetProperty("AssetsPath");
        assetsPathProp.GetSetMethod(true).Invoke(null, [Path.Combine(vsPath, "assets")]);

        fakePlayer1 = new FakePlayer(Guid.NewGuid().ToString());
        fakePlayer2 = new FakePlayer(Guid.NewGuid().ToString());
        fakeTable = Substitute.For<BlockAdvancedCartographyTable>();
        fakeBlockEntity = Substitute.For<BlockEntityCartographyTable>();
        fakeBlockEntity.Pos = new BlockPos(0, 0, 128);
        fakeBlockEntity.Block = fakeTable;
        fakeBlockAccessor = new FakeBlockAccessor(fakeBlockEntity);
        fakeCoreServerApi = new FakeCoreServerApi(savegameIdentifier, fakeBlockAccessor);
        fakeBlockEntity.Api = fakeCoreServerApi;
        Dictionary<FastVec2i, MapPieceDB> fakeMapPieces = [];
        Random r = new();
        
        chunkIds
            .Select((chunkId, index) => new { chunkId, index })
            .ToList()
            .ForEach(chunk => {            
                fakeMapPieces.Add(
                    ServerMapDB.ChunkIdToFastVect2i(chunk.chunkId),
                    new MapPieceDB { Pixels = [r.Next(0, 100), r.Next(0, 100), r.Next(0, 100), r.Next(0, 100), r.Next(0, 100)] }
                );
                if (chunk.index % 3 == 0 || chunk.index > 8)
                {
                    packets.Add(new(fakeMapPieces, fakeTable, fakeBlockEntity.Pos, chunk.index > 8, null, false));
                    fakeMapPieces = [];
                }
            });

        serverCartographyService = new ServerCartographyService(fakeCoreServerApi);
        KsCartographyTableModSystem ksCartographyTableModSystem = new(true, true);
        ksCartographyTableModSystem.Start(fakeCoreServerApi);
        ksCartographyTableModSystem.StartServerSide(fakeCoreServerApi);
        Settings.WaypointDownload = false;
        Settings.WaypointUpload = false;
        Lang.Load(fakeCoreServerApi.Logger, fakeCoreServerApi.Assets);

        SQLitePCL.Batteries.Init();

    }

    [Test]
    public void WriteMapDataToDb()
    {
        packets.ForEach(packet =>
        {
            serverCartographyService.OnMapUploadRequest(fakePlayer1, packet);
        });

        Assert.That(fakeBlockEntity.Map?.ExploredAreasIds, Is.Not.Null);
        Assert.That(fakeBlockEntity.Map?.ExploredAreasIds, Is.EqualTo(chunkIds));
    }

    [Test]
    public void SendMapDataToClient()
    {
        packets.ForEach(packet =>
        {
            serverCartographyService.OnMapUploadRequest(fakePlayer1, packet);
        });
        
        serverCartographyService.StartCartographyDownloadSession(CartographyAction.DownloadMap, fakeCoreServerApi.World, fakePlayer2, fakeTable, fakeBlockEntity.Pos, fakeBlockEntity);
        float seconds = 0.0f;
        while (seconds < 1.5)
        {
            seconds += 0.1f;
            serverCartographyService.ContinueCartographyDownloadSession(fakePlayer2, seconds, fakeTable, fakeBlockEntity);
        }
        MapTransferSession downloadSession = serverCartographyService.GetMapTransferSession(fakePlayer2, fakeTable);
        Assert.That(downloadSession.IsComplete, Is.True);
        Assert.That(downloadSession.SentChunkCount, Is.EqualTo(chunkIds.Count));
        serverCartographyService.EndCartographyDownloadSession(fakePlayer2, fakeTable, fakeBlockEntity);
    }

    [Test]
    public void ListUploadedPiecesOnTheTableWhenThePlayerDisconnectsMidUpload()
    {
        List<MapSyncPacket> packetsBeforeDisconnection = [.. packets.Where(packet => !packet.IsFinalBatch)];
        List<ulong> uploadedIds = [.. packetsBeforeDisconnection.SelectMany(packet => packet.Pieces.Keys).Select(position => position.ToChunkIndex()).Distinct()];

        packetsBeforeDisconnection.ForEach(packet =>
        {
            serverCartographyService.OnMapUploadRequest(fakePlayer1, packet);
        });
        serverCartographyService.CleanupPlayerSessions(fakePlayer1);

        Assert.That(uploadedIds, Is.Not.Empty);
        Assert.That(fakeBlockEntity.Map.ExploredAreasIds, Is.EquivalentTo(uploadedIds));
    }

    [Test]
    public void StopWritingWhenThePlayerDisconnectsMidUpload()
    {
        packets.Where(packet => !packet.IsFinalBatch).ToList().ForEach(packet =>
        {
            serverCartographyService.OnMapUploadRequest(fakePlayer1, packet);
        });
        Assert.That(fakeBlockEntity.Map.IsWriting, Is.True);

        serverCartographyService.CleanupPlayerSessions(fakePlayer1);

        Assert.That(fakeBlockEntity.Map.IsWriting, Is.False);
    }

    /// <summary>
    /// How many times the table was marked as changed. Each time, the game sends the whole
    /// table (including every explored piece id) to all the clients nearby.
    /// </summary>
    private int CountTableSyncs()
    {
        return fakeBlockEntity.ReceivedCalls().Count(call => call.GetMethodInfo().Name == nameof(fakeBlockEntity.MarkDirty));
    }

    private void HoldAfterDownload(FakePlayer player, int steps)
    {
        for (int i = 0; i < steps; i++)
        {
            serverCartographyService.ContinueCartographyDownloadSession(player, i * 0.15f, fakeTable, fakeBlockEntity);
        }
    }

    [Test]
    public void NotKeepSyncingTheTableWhileThePlayerHoldsAfterADownload()
    {
        packets.ForEach(packet =>
        {
            serverCartographyService.OnMapUploadRequest(fakePlayer1, packet);
        });
        serverCartographyService.StartCartographyDownloadSession(CartographyAction.DownloadMap, fakeCoreServerApi.World, fakePlayer2, fakeTable, fakeBlockEntity.Pos, fakeBlockEntity);
        Assert.That(serverCartographyService.GetMapTransferSession(fakePlayer2, fakeTable).IsComplete, Is.True);
        HoldAfterDownload(fakePlayer2, 1);
        Assert.That(fakeBlockEntity.Map.HasWrittenData, Is.True);
        Assert.That(fakeBlockEntity.Map.IsWriting, Is.False);

        fakeBlockEntity.ClearReceivedCalls();
        HoldAfterDownload(fakePlayer2, 20);

        Assert.That(CountTableSyncs(), Is.Zero, "nothing changes after the download is complete");
    }

    [Test]
    public void SyncTheTableOnlyWhenItChangesAfterAnUpToDateDownload()
    {
        // The player who uploaded the map already has every piece.
        packets.ForEach(packet =>
        {
            serverCartographyService.OnMapUploadRequest(fakePlayer1, packet);
        });
        serverCartographyService.StartCartographyDownloadSession(CartographyAction.DownloadMap, fakeCoreServerApi.World, fakePlayer1, fakeTable, fakeBlockEntity.Pos, fakeBlockEntity);
        Assert.That(fakeBlockEntity.Map.HasWrittenData, Is.True, "still set by the upload");

        fakeBlockEntity.ClearReceivedCalls();
        HoldAfterDownload(fakePlayer1, 20);

        Assert.That(fakeBlockEntity.Map.HasWrittenData, Is.False);
        Assert.That(fakeBlockEntity.Map.IsWriting, Is.False);
        Assert.That(CountTableSyncs(), Is.InRange(1, 2), "one sync per state change (written, writing) at most");
    }

    [TearDown]
    public void CleanUp()
    {
        serverCartographyService.Dispose();
        string path =  Path.Combine(
            GamePaths.DataPath,
            "ModData",
            fakeCoreServerApi.World.SavegameIdentifier
        );
        Directory.Delete(path, true);
    }
}