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
                    packets.Add(new(fakeMapPieces, fakeBlockEntity.Pos, chunk.index > 8, null, false));
                    fakeMapPieces = [];
                }
            });

        serverCartographyService = new ServerCartographyService(fakeCoreServerApi);
        KsCartographyTableModSystem ksCartographyTableModSystem = new(true, true);
        ksCartographyTableModSystem.Start(fakeCoreServerApi);
        ksCartographyTableModSystem.StartServerSide(fakeCoreServerApi);
        Settings.WaypointDownload = false;
        Settings.WaypointUpload = false;
        Settings.TargetPacketBytes = 524288;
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
        fakeCoreServerApi.FinishMapWork(serverCartographyService);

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
        fakeCoreServerApi.FinishMapWork(serverCartographyService);
        
        serverCartographyService.StartCartographyDownloadSession(CartographyAction.DownloadMap, fakeCoreServerApi.World, fakePlayer2, fakeTable, fakeBlockEntity.Pos, fakeBlockEntity);
        float seconds = 0.0f;
        while (seconds < 1.5)
        {
            fakeCoreServerApi.FinishMapWork(serverCartographyService);
            seconds += 0.1f;
            serverCartographyService.ContinueCartographyDownloadSession(fakePlayer2, seconds, fakeTable, fakeBlockEntity);
        }
        MapTransferSession downloadSession = serverCartographyService.GetMapTransferSession(fakePlayer2, fakeBlockEntity.Pos);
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
        fakeCoreServerApi.FinishMapWork(serverCartographyService);
        serverCartographyService.CleanupPlayerSessions(fakePlayer1);
        fakeCoreServerApi.FinishMapWork(serverCartographyService);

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
        fakeCoreServerApi.FinishMapWork(serverCartographyService);
        Assert.That(fakeBlockEntity.Map.IsWriting, Is.True);

        serverCartographyService.CleanupPlayerSessions(fakePlayer1);
        fakeCoreServerApi.FinishMapWork(serverCartographyService);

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
        fakeCoreServerApi.FinishMapWork(serverCartographyService);
        serverCartographyService.StartCartographyDownloadSession(CartographyAction.DownloadMap, fakeCoreServerApi.World, fakePlayer2, fakeTable, fakeBlockEntity.Pos, fakeBlockEntity);
        fakeCoreServerApi.FinishMapWork(serverCartographyService);
        Assert.That(serverCartographyService.GetMapTransferSession(fakePlayer2, fakeBlockEntity.Pos).IsComplete, Is.True);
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
        fakeCoreServerApi.FinishMapWork(serverCartographyService);
        serverCartographyService.StartCartographyDownloadSession(CartographyAction.DownloadMap, fakeCoreServerApi.World, fakePlayer1, fakeTable, fakeBlockEntity.Pos, fakeBlockEntity);
        fakeCoreServerApi.FinishMapWork(serverCartographyService);
        Assert.That(fakeBlockEntity.Map.HasWrittenData, Is.True, "still set by the upload");

        fakeBlockEntity.ClearReceivedCalls();
        HoldAfterDownload(fakePlayer1, 20);

        Assert.That(fakeBlockEntity.Map.HasWrittenData, Is.False);
        Assert.That(fakeBlockEntity.Map.IsWriting, Is.False);
        Assert.That(CountTableSyncs(), Is.InRange(1, 2), "one sync per state change (written, writing) at most");
    }

    /// <summary>
    /// Starts a download that is still waiting for acks: with one piece per batch, only
    /// the first few of the ten uploaded pieces fit in the in-flight window.
    /// </summary>
    private MapTransferSession StartUnfinishedDownload(BlockEntityCartographyTable table)
    {
        packets.ForEach(packet =>
        {
            serverCartographyService.OnMapUploadRequest(fakePlayer1, new MapSyncPacket(packet.Pieces, table.Pos, packet.IsFinalBatch, null, false));
        });
        fakeCoreServerApi.FinishMapWork(serverCartographyService);
        Settings.TargetPacketBytes = 1;
        serverCartographyService.StartCartographyDownloadSession(CartographyAction.DownloadMap, fakeCoreServerApi.World, fakePlayer2, table.Block, table.Pos, table);
        fakeCoreServerApi.FinishMapWork(serverCartographyService);
        MapTransferSession session = serverCartographyService.GetMapTransferSession(fakePlayer2, table.Pos);
        Assert.That(session.IsComplete, Is.False);
        return session;
    }

    [Test]
    public void IgnoreDownloadAcksArrivingAfterTheTableMapWasDeleted()
    {
        MapTransferSession session = StartUnfinishedDownload(fakeBlockEntity);

        serverCartographyService.CleanupMapData(fakeBlockEntity);
        fakeCoreServerApi.FinishMapWork(serverCartographyService);

        // An exception here makes a dedicated server disconnect the downloading player.
        Assert.That(() => serverCartographyService.OnDownloadAckFromClient(fakePlayer2, new MapTransferAckPacket(fakeBlockEntity.Pos, 1)), Throws.Nothing);
        Assert.That(session.IsComplete, Is.True, "the player must receive the final batch, or their download never finishes");
    }

    [Test]
    public void LetThePlayerReleaseTheButtonAfterTheTableMapWasDeleted()
    {
        StartUnfinishedDownload(fakeBlockEntity);

        serverCartographyService.CleanupMapData(fakeBlockEntity);
        fakeCoreServerApi.FinishMapWork(serverCartographyService);

        Assert.That(() => serverCartographyService.EndCartographyDownloadSession(fakePlayer2, fakeTable, fakeBlockEntity), Throws.Nothing);
        Assert.That(serverCartographyService.HasCartographyDownloadSession(fakePlayer2, fakeBlockEntity.Pos), Is.False);
        Assert.That(fakeBlockEntity.Map.IsWriting, Is.False);
    }

    [Test]
    public void KeepDownloadsFromOtherMapsGoingWhenATableMapIsDeleted()
    {
        BlockEntityCartographyTable otherTable = Substitute.For<BlockEntityCartographyTable>();
        otherTable.Pos = new BlockPos(10, 0, 128);
        otherTable.Block = fakeTable;
        otherTable.Api = fakeCoreServerApi;
        fakeBlockAccessor.OtherBlockEntities[otherTable.Pos] = otherTable;
        MapTransferSession session = StartUnfinishedDownload(otherTable);
        int sentBeforeAck = session.SentChunkCount;

        serverCartographyService.CleanupMapData(fakeBlockEntity);
        fakeCoreServerApi.FinishMapWork(serverCartographyService);
        serverCartographyService.OnDownloadAckFromClient(fakePlayer2, new MapTransferAckPacket(otherTable.Pos, 1));

        Assert.That(session.IsComplete, Is.False);
        Assert.That(session.SentChunkCount, Is.EqualTo(sentBeforeAck + 1));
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