using System;
using System.Collections.Generic;
using System.Linq;
using Kaisentlaia.KsCartographyTableMod.API.Common;
using Kaisentlaia.KsCartographyTableMod.GameContent;
using NSubstitute;
using NUnit.Framework;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;

namespace KsCartographyTable.test.Unit;

/// <summary>
/// Tests for the Stage 2 paged transfer sessions: lazy page fetching, ack-driven
/// pacing with a graceful fallback to timer pacing for peers on older mod versions,
/// at most one batch in flight, and always delivering a final batch.
///
/// Sessions are created with a null Api: no packet is actually sent (no channel),
/// but all batching, paging and pacing logic runs, which is what these tests cover.
/// </summary>
[TestFixture]
public class MapTransferSessionShould
{
    private FakePlayer player;
    private Block block;
    private IWorldAccessor world;
    private long clockMilliseconds;
    private int fetchCalls;

    [SetUp]
    public void Setup()
    {
        Settings.Init(Substitute.For<ICoreAPI>(), "kscartographytable-sessiontests");
        Settings.Load();
        Settings.ChunksPerPacket = 25;
        Settings.TargetPacketBytes = 524288;
        Settings.PacketDelay = 0.2;
        Settings.MaxInFlightPackets = 1;
        Settings.VerboseDebug = false;

        player = new FakePlayer("sessiontestplayer");
        block = Substitute.For<Block>();
        clockMilliseconds = 0;
        fetchCalls = 0;

        world = Substitute.For<IWorldAccessor>();
        world.ElapsedMilliseconds.Returns(_ => clockMilliseconds);
    }

    private static Dictionary<ulong, MapPieceDB> MakeData(int count)
    {
        Dictionary<ulong, MapPieceDB> data = [];
        for (int i = 0; i < count; i++)
        {
            data[(ulong)(i + 1) * 1024] = new MapPieceDB { Pixels = [.. Enumerable.Range(0, 32)] };
        }
        return data;
    }

    private static FastVec2i PositionOf(ulong chunkIndex)
    {
        return new FastVec2i((int)(chunkIndex & 0x7FFFFFF), (int)(chunkIndex >> 27));
    }

    /// <summary>
    /// A fetcher that serves pieces in keyset pages from an in-memory dictionary,
    /// like the server-side SQLite page query (ordered by position, LIMIT, hasMore
    /// only when a full page came back).
    /// </summary>
    private MapPiecePageFetcher FetcherOver(Dictionary<ulong, MapPieceDB> data)
    {
        return (lastPosition, limit) =>
        {
            fetchCalls++;
            List<KeyValuePair<ulong, MapPieceDB>> page = [.. data.Where(kvp => kvp.Key > lastPosition).OrderBy(kvp => kvp.Key).Take(limit)];
            ulong last = page.Count > 0 ? page[^1].Key : lastPosition;
            bool hasMore = page.Count == limit;
            return new MapPiecePage(
                page.ToDictionary(kvp => PositionOf(kvp.Key), kvp => kvp.Value),
                last,
                hasMore);
        };
    }

    private MapTransferSession NewPagedSession(MapPiecePageFetcher pageFetcher, int pageSize = 100)
    {
        return new MapTransferSession(player, block, null, CartographyAction.DownloadMap, world, null, pageFetcher, pageSize);
    }

    private void AdvanceClockMs(long milliseconds)
    {
        clockMilliseconds += milliseconds;
    }

    [Test]
    public void LazilyFetchPagesAndDeliverEveryPieceExactlyOnce()
    {
        const int totalPieces = 1000;
        Dictionary<ulong, MapPieceDB> data = MakeData(totalPieces);

        MapTransferSession session = NewPagedSession(FetcherOver(data), pageSize: 100);

        bool alive = session.SendFirstBatch();
        int guard = 0;
        while (alive && guard++ < 10_000)
        {
            alive = session.SendNextBatch();
        }

        Assert.That(session.IsComplete, Is.True);
        Assert.That(session.SentChunkCount, Is.EqualTo(totalPieces));
        Assert.That(fetchCalls, Is.GreaterThanOrEqualTo(10), "pages must be fetched lazily, not all upfront");
        Assert.That(fetchCalls, Is.LessThanOrEqualTo(12), $"expected one fetch per 100-piece page (plus look-ahead), got {fetchCalls}");
    }

    [Test]
    public void CompleteImmediatelyWhenThereIsNothingToTransfer()
    {
        MapTransferSession session = NewPagedSession((lastPosition, limit) => new MapPiecePage([], lastPosition, hasMore: false));

        bool alive = session.SendFirstBatch();

        Assert.That(alive, Is.False);
        Assert.That(session.IsComplete, Is.True);
        Assert.That(session.SentChunkCount, Is.EqualTo(0));
    }

    [Test]
    public void SkipPagesThatReturnNoPiecesButKeepProgressing()
    {
        // A page can come back empty while the cursor still advances (e.g. pieces
        // whose data row is missing on the client side). The session must continue.
        int calls = 0;
        MapPiecePageFetcher fetcher = (lastPosition, limit) =>
        {
            fetchCalls++;
            calls++;
            if (calls == 1)
            {
                // First "page" is empty but claims more.
                return new MapPiecePage([], lastPosition + 1, hasMore: true);
            }
            if (calls == 2)
            {
                return new MapPiecePage(MakeData(50).ToDictionary(kvp => PositionOf(kvp.Key), kvp => kvp.Value), lastPosition + 2, hasMore: false);
            }
            return new MapPiecePage([], ulong.MaxValue, hasMore: false);
        };

        MapTransferSession session = NewPagedSession(fetcher, pageSize: 100);

        session.SendFirstBatch();
        int guard = 0;
        bool alive = true;
        while (alive && guard++ < 100)
        {
            alive = session.SendNextBatch();
        }

        Assert.That(session.SentChunkCount, Is.EqualTo(50), "empty pages with progress must be skipped and later pages delivered");
        Assert.That(session.IsComplete, Is.True);
    }

    [Test]
    public void StopOnFetchersThatNeverMakeProgress()
    {
        // A broken fetcher that always returns the same cursor must not loop forever.
        MapTransferSession session = NewPagedSession((lastPosition, limit) => new MapPiecePage([], lastPosition, hasMore: true));

        bool alive = session.SendFirstBatch();

        Assert.That(alive, Is.False, "no-progress fetcher must end the session");
        Assert.That(session.IsComplete, Is.True);
    }

    [Test]
    public void AlwaysSendAFinalBatchWhenDisposedMidTransfer()
    {
        MapTransferSession session = NewPagedSession(FetcherOver(MakeData(500)), pageSize: 100);

        session.SendFirstBatch();
        session.SendNextBatch();
        Assert.That(session.IsComplete, Is.False);

        // Player releases the interaction mid-transfer: the session must still send a
        // final batch so the receiving side can finalize.
        session.Dispose();

        Assert.That(session.IsComplete, Is.True);
    }

    [Test]
    public void DriveBatchesWithAcksInsteadOfTheTimer()
    {
        // Three pages of 300 pieces; with byte-only batching each page is one batch.
        MapTransferSession session = NewPagedSession(FetcherOver(MakeData(900)), pageSize: 300);

        session.SendFirstBatch();          // first batch sent, awaiting ack
        Assert.That(session.IsAwaitingAck, Is.True);
        Assert.That(session.SentChunkCount, Is.EqualTo(300));

        AdvanceClockMs(1_000);             // within the ack timeout
        Assert.That(session.TrySendNextBatch(1.0), Is.True, "must wait for the ack instead of sending");
        Assert.That(session.SentChunkCount, Is.EqualTo(300), "exactly one batch may be in flight");

        session.OnAckReceived();          // the peer absorbed the batch
        Assert.That(session.SentChunkCount, Is.EqualTo(600), "the ack must drive the next batch immediately");
        Assert.That(session.IsAwaitingAck, Is.True, "the ack-driven batch is itself awaiting its own ack");
    }

    [Test]
    public void FallBackToTimerPacingWhenThePeerNeverAcks()
    {
        // Four pages of 300 pieces so the paced sends never reach the final batch.
        MapTransferSession session = NewPagedSession(FetcherOver(MakeData(1200)), pageSize: 300);

        session.SendFirstBatch();          // awaiting ack (an old-version peer never acks)
        Assert.That(session.IsAwaitingAck, Is.True);
        Assert.That(session.SentChunkCount, Is.EqualTo(300));

        AdvanceClockMs(1_000);             // within the ack timeout: wait
        Assert.That(session.TrySendNextBatch(1.0), Is.True);
        Assert.That(session.IsAwaitingAck, Is.True);
        Assert.That(session.SentChunkCount, Is.EqualTo(300));

        AdvanceClockMs(4_000);             // beyond the ack timeout: fall back to timer pacing
        Assert.That(session.TrySendNextBatch(5.0), Is.True);
        Assert.That(session.IsAckFlowBroken, Is.True);
        Assert.That(session.SentChunkCount, Is.EqualTo(600), "the fallback send goes out immediately");

        AdvanceClockMs(100);               // still inside PacketDelay (0.2s)
        Assert.That(session.TrySendNextBatch(5.1), Is.True);
        Assert.That(session.SentChunkCount, Is.EqualTo(600));

        AdvanceClockMs(200);               // PacketDelay elapsed
        Assert.That(session.TrySendNextBatch(5.3), Is.True);
        Assert.That(session.SentChunkCount, Is.EqualTo(900));
    }

    [Test]
    public void KeepOneBatchInFlightAtMost()
    {
        // Six pages of 100 pieces (one batch per page) with a window of one.
        MapTransferSession session = NewPagedSession(FetcherOver(MakeData(600)), pageSize: 100);

        session.SendFirstBatch();
        Assert.That(session.SentChunkCount, Is.EqualTo(100));

        // However often the interaction loop ticks, only an ack may release the next batch.
        for (int i = 0; i < 15; i++)
        {
            AdvanceClockMs(100);
            session.TrySendNextBatch(clockMilliseconds / 1000.0);
        }

        Assert.That(session.SentChunkCount, Is.EqualTo(100), "no batch beyond the first may be in flight without an ack");
    }

    [Test]
    public void FillTheInFlightWindowAndPaceByAcks()
    {
        Settings.MaxInFlightPackets = 3;

        // Twelve pages of 100 pieces (one batch per page).
        MapTransferSession session = NewPagedSession(FetcherOver(MakeData(1200)), pageSize: 100);

        // The initial send fills the whole in-flight window (3 batches of 100 pieces).
        session.SendFirstBatch();
        Assert.That(session.SentChunkCount, Is.EqualTo(300));
        Assert.That(session.UnackedBatches, Is.EqualTo(3));

        // Interaction loop ticks do not open more slots while the window is full.
        for (int i = 0; i < 10; i++)
        {
            AdvanceClockMs(100);
            session.TrySendNextBatch(clockMilliseconds / 1000.0);
        }
        Assert.That(session.SentChunkCount, Is.EqualTo(300));

        // Each ack opens one slot and sends exactly one more batch.
        session.OnAckReceived();
        Assert.That(session.SentChunkCount, Is.EqualTo(400));
        Assert.That(session.UnackedBatches, Is.EqualTo(3));

        session.OnAckReceived();
        Assert.That(session.SentChunkCount, Is.EqualTo(500));
        Assert.That(session.UnackedBatches, Is.EqualTo(3));
    }

    [Test]
    public void NeverFallBackToTimerPacingOnceAnyAckWasReceived()
    {
        Settings.MaxInFlightPackets = 1;

        // Three pages of 300 pieces, so one acked batch still leaves work pending.
        MapTransferSession session = NewPagedSession(FetcherOver(MakeData(900)), pageSize: 300);

        session.SendFirstBatch();
        session.OnAckReceived();          // the peer acked once: it is alive, and the
                                          // ack itself already sent the next batch
        Assert.That(session.SentChunkCount, Is.EqualTo(600));

        // The peer is slow: no ack for a long, long time. A slow-but-alive peer must
        // keep the backpressure waiting, never fall back to timer pacing (which would
        // queue batches faster than the peer can absorb).
        AdvanceClockMs(60_000);
        Assert.That(session.TrySendNextBatch(clockMilliseconds / 1000.0), Is.True);
        Assert.That(session.IsAckFlowBroken, Is.False);
        Assert.That(session.SentChunkCount, Is.EqualTo(600), "must keep waiting for the slow peer's ack");
    }

    [Test]
    public void IgnoreLegacyPieceCountLimitsAndBatchByBytes()
    {
        // A leftover ChunksPerPacket=1 from 2.0.4-era crash workarounds must not
        // collapse paged transfers to one piece per batch.
        Settings.ChunksPerPacket = 1;

        // Two pages of 300 pieces; with byte-only batching each page is one batch.
        MapTransferSession session = NewPagedSession(FetcherOver(MakeData(600)), pageSize: 300);

        session.SendFirstBatch();

        Assert.That(session.SentChunkCount, Is.EqualTo(300), "a whole page below the byte budget is one batch, regardless of ChunksPerPacket");
        Assert.That(session.UnackedBatches, Is.EqualTo(1));
        Assert.That(session.IsComplete, Is.False);
    }
}
