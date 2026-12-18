#region Copyright notice and license

// Copyright 2026 The gRPC Authors
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

#endregion

using System.Buffers.Binary;
using System.Collections.Concurrent;
using Grpc.Net.SharedMemory.Wire;
using NUnit.Framework;

namespace Grpc.Net.SharedMemory.Tests;

/// <summary>
/// Zero-copy (ZC) receive lifetimes: while a ZC view of ring memory is held the
/// reader does not publish the shared read index, and every byte the reader
/// consumed meanwhile must be published when the hold ends, no more and no
/// less. A held view must not pin the ring forever, and the mapping must
/// outlive every view.
/// </summary>
[TestFixture]
public class ZeroCopyLifetimeTests
{
    private const int MiB = 1024 * 1024;

    private static ShmRing CreateRing(int capacity)
    {
        var memory = new byte[ShmConstants.RingHeaderSize + capacity];
        return new ShmRing(memory, 0, (ulong)capacity);
    }

    private static byte[] Lpm(int bodyLength, int seed)
    {
        var lpm = new byte[5 + bodyLength];
        BinaryPrimitives.WriteUInt32BigEndian(lpm.AsSpan(1, 4), (uint)bodyLength);
        for (var i = 0; i < bodyLength; i++)
        {
            lpm[5 + i] = (byte)(seed + i * 7);
        }
        return lpm;
    }

    private static bool LpmIntact(ReadOnlySpan<byte> lpm, int seed)
    {
        var body = lpm.Slice(5);
        for (var i = 0; i < body.Length; i++)
        {
            if (body[i] != (byte)(seed + i * 7))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// lifetimes-02 (1): a frame reserved while a ZC view is held, and committed
    /// after the view's release, used to be committed against the stale shared
    /// index: its bytes were never published and the ring lost them for good.
    /// </summary>
    [Test]
    public void FrameCommittedAfterTheHoldEnds_IsPublished()
    {
        using var ring = CreateRing(2 * MiB);
        ring.Write(new byte[4096]);

        // Frame Z: a ZC view of 1000 bytes.
        var z = ring.ReserveRead(1000);
        ring.BeginSingleFrameZcCommit(z.CommitReadIdx, 1000);
        Interlocked.Add(ref ring.SpeculativeReservedBytes, 1000);
        var zView = FramePayload.FromRingMemorySpeculative(z.First, ring, 1000);

        // Frame F is reserved by the reader during the hold ...
        var f = ring.ReserveRead(300);
        // ... the consumer releases Z ...
        zView.Release();
        // ... and the reader then commits F.
        ring.CommitReadRaw(f.CommitReadIdx, 300);

        Assert.That(ring.GetState().ReadIdx, Is.EqualTo(1300UL),
            "every consumed byte (Z and F) must be published");
    }

    /// <summary>
    /// lifetimes-02 (2): a frame reserved during a hold that becomes the next ZC
    /// view used to anchor at the stale shared index, so releasing it published
    /// nothing past the previous view.
    /// </summary>
    [Test]
    public void FrameReservedDuringTheHold_BecomesTheNextView_IsPublishedOnRelease()
    {
        using var ring = CreateRing(2 * MiB);
        ring.Write(new byte[4096]);

        var z = ring.ReserveRead(1000);
        ring.BeginSingleFrameZcCommit(z.CommitReadIdx, 1000);
        Interlocked.Add(ref ring.SpeculativeReservedBytes, 1000);
        var zView = FramePayload.FromRingMemorySpeculative(z.First, ring, 1000);

        var f = ring.ReserveRead(300);
        zView.Release();
        Assert.That(ring.GetState().ReadIdx, Is.EqualTo(1000UL));

        ring.BeginSingleFrameZcCommit(f.CommitReadIdx, 300);
        Interlocked.Add(ref ring.SpeculativeReservedBytes, 300);
        var fView = FramePayload.FromRingMemorySpeculative(f.First, ring, 300);
        Assert.That(ring.GetState().ReadIdx, Is.EqualTo(1000UL), "F is held: not published yet");
        fView.Release();

        Assert.That(ring.GetState().ReadIdx, Is.EqualTo(1300UL));
    }

    /// <summary>
    /// lifetimes-01: a late or duplicate end of an earlier view must not publish
    /// the bytes of a view that started after it.
    /// </summary>
    [Test]
    public void LateEndOfAnEarlierView_DoesNotReleaseTheNextView()
    {
        using var ring = CreateRing(2 * MiB);
        ring.Write(new byte[4096]);

        var z = ring.ReserveRead(1000);
        ring.BeginSingleFrameZcCommit(z.CommitReadIdx, 1000);
        Interlocked.Add(ref ring.SpeculativeReservedBytes, 1000);
        var zAnchor = ring.CurrentZcAnchorForTest;
        var zView = FramePayload.FromRingMemorySpeculative(z.First, ring, 1000);
        zView.Release();

        var g = ring.ReserveRead(500);
        ring.BeginSingleFrameZcCommit(g.CommitReadIdx, 500);
        Interlocked.Add(ref ring.SpeculativeReservedBytes, 500);
        var gView = FramePayload.FromRingMemorySpeculative(g.First, ring, 500);

        // The end of Z arrives again (e.g. the chain-close path and a Release
        // both firing): it must not free G, which is still held.
        ring.EndZcReservation(zAnchor);
        Assert.That(ring.GetState().ReadIdx, Is.EqualTo(1000UL));

        gView.Release();
        Assert.That(ring.GetState().ReadIdx, Is.EqualTo(1500UL));
    }

    /// <summary>
    /// lifetimes-01/02 end to end: a writer streams ZC-sized and small messages
    /// through a 1 MiB ring while a consumer on another thread checks and
    /// releases them with jitter. Every message must arrive intact, the writer
    /// must never wedge, and at the end the shared read index equals the write
    /// index.
    /// </summary>
    [Test]
    public void ConcurrentReleases_NeverLoseOrCorruptBytes()
    {
        var name = $"grpc_zclife_{Guid.NewGuid():N}";
        using var seg = Segment.Create(name, ringCapacity: MiB, maxStreams: 10);
        var ring = seg.RingA;
        // Write through the opener (the client produces Ring A), read on the
        // creator, as a connection does: with the eventfd wake each side
        // signals its peer, so one side cannot wake itself.
        using var peer = Segment.Open(name);
        var tx = peer.RingA;
        const int Messages = 3000;
        var sizes = new[] { 70 * 1024, 100, 96 * 1024, 2000, 65 * 1024 };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var writer = Task.Run(() =>
        {
            for (var i = 0; i < Messages; i++)
            {
                FrameProtocol.WriteMessage(tx, streamId: 1, Lpm(sizes[i % sizes.Length], i), isLast: false,
                    cancellationToken: cts.Token);
            }
        });

        var handoff = new BlockingCollection<(int Seq, FramePayload Payload)>(boundedCapacity: 4);
        var reader = Task.Run(() =>
        {
            for (var i = 0; i < Messages; i++)
            {
                var (_, p) = FrameProtocol.ReadFramePayload(ring, cts.Token, zeroCopy: true);
                handoff.Add((i, p), cts.Token);
            }
            handoff.CompleteAdding();
        });

        var bad = 0;
        var zc = 0;
        var rnd = new Random(7);
        var consumer = Task.Run(() =>
        {
            foreach (var (seq, p) in handoff.GetConsumingEnumerable(cts.Token))
            {
                if (p.IsSpeculativeZeroCopy) zc++;
                if (rnd.Next(4) == 0) Thread.Yield();
                if (!LpmIntact(p.Memory.Span, seq)) bad++;
                p.Release();
            }
        });

        Assert.That(Task.WaitAll(new[] { writer, reader, consumer }, TimeSpan.FromSeconds(60)), Is.True,
            "the writer wedged: consumed ring bytes were never published");
        Assert.That(bad, Is.EqualTo(0), "corrupted messages");
        Assert.That(zc, Is.GreaterThan(0), "test sanity: some messages must take the ZC path");
        var state = ring.GetState();
        Assert.That(state.ReadIdx, Is.EqualTo(state.WriteIdx));
    }

    /// <summary>
    /// lifetimes-06: a ZC view nobody consumes (an abandoned call's last
    /// response) used to freeze the shared read index for the whole connection;
    /// the peer writer stopped after one ring of further traffic. The reader now
    /// copies an untouched view out when it has nothing else to do, so the
    /// writer keeps going, and the view still reads the same bytes.
    /// </summary>
    [Test]
    public void UnconsumedView_DoesNotPinTheRing()
    {
        var name = $"grpc_zcpin_{Guid.NewGuid():N}";
        using var seg = Segment.Create(name, ringCapacity: MiB, maxStreams: 10);
        var ring = seg.RingA;
        // Write through the opener (the client produces Ring A), read on the
        // creator, as a connection does: with the eventfd wake each side
        // signals its peer, so one side cannot wake itself.
        using var peer = Segment.Open(name);
        var tx = peer.RingA;

        var abandoned = Lpm(128 * 1024, 42);
        FrameProtocol.WriteMessage(tx, streamId: 1, abandoned, isLast: true);
        var (_, held) = FrameProtocol.ReadFramePayload(ring, zeroCopy: true);
        Assert.That(held.IsSpeculativeZeroCopy, Is.True, "test sanity: the view must be ZC");

        // Three rings' worth of later traffic on another stream.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        const int Later = 3 * 1024;
        var writer = Task.Run(() =>
        {
            for (var i = 0; i < Later; i++)
            {
                FrameProtocol.WriteMessage(tx, streamId: 3, Lpm(1000, i), isLast: false, cancellationToken: cts.Token);
            }
        });
        var reader = Task.Run(() =>
        {
            for (var i = 0; i < Later; i++)
            {
                var (_, p) = FrameProtocol.ReadFramePayload(ring, cts.Token, zeroCopy: true);
                p.Release();
            }
        });

        Assert.That(Task.WaitAll(new[] { writer, reader }, TimeSpan.FromSeconds(20)), Is.True,
            "an unconsumed ZC view pinned the ring");
        Assert.That(LpmIntact(held.Memory.Span, 42), Is.True, "the view must still read its own bytes");
        held.Release();
        var state = ring.GetState();
        Assert.That(state.ReadIdx, Is.EqualTo(state.WriteIdx));
    }

    /// <summary>
    /// lifetimes-03 / close-failure-zc-use-after-unmap: disposing the segment
    /// while a consumer still reads a ZC view used to unmap the view under it
    /// (ObjectDisposedException, or an access violation for a span already
    /// taken). The unmap now waits for the last view.
    /// </summary>
    [Test]
    public void SegmentDispose_WaitsForViewsInUse()
    {
        var name = $"grpc_zcunmap_{Guid.NewGuid():N}";
        var seg = Segment.Create(name, ringCapacity: 2 * MiB, maxStreams: 10);
        var ring = seg.RingA;
        FrameProtocol.WriteMessage(ring, streamId: 1, Lpm(128 * 1024, 9), isLast: true);
        var (_, view) = FrameProtocol.ReadFramePayload(ring, zeroCopy: true);
        Assert.That(view.IsSpeculativeZeroCopy, Is.True, "test sanity: the view must be ZC");
        var memory = view.Memory; // the consumer starts using the view

        seg.Dispose();

        Assert.That(() => LpmIntact(memory.Span, 9), Is.True, "the view must stay mapped while in use");
        Assert.DoesNotThrow(() => view.Release());
    }

    private static void WriteData(ShmRing ring, uint streamId, ReadOnlySpan<byte> payload)
    {
        var frame = new byte[Http2FrameHeader.Size + payload.Length];
        Http2FrameHeader.Encode(frame, Http2FrameType.Data, 0, streamId, payload.Length);
        payload.CopyTo(frame.AsSpan(Http2FrameHeader.Size));
        ring.Write(frame);
    }

    /// <summary>
    /// conformance chainzc-anchor-leak-on-local-reset: a zero-copy chain (one
    /// message over many DATA frames) whose stream was reset or disposed
    /// locally mid-message kept its hold until the message's last frame. A
    /// peer that stops a stream's DATA after our RST_STREAM (grpc-go does)
    /// therefore froze the ring for good. The reader now drops such a chain
    /// when it idles: the hold ends, the rest of the message is discarded, and
    /// other streams carry on.
    /// </summary>
    [Test]
    public void ChainOfAStreamGoneLocally_ReleasesTheRing()
    {
        var name = $"grpc_zcchain_{Guid.NewGuid():N}";
        using var seg = Segment.Create(name, ringCapacity: 4 * MiB, maxStreams: 10);
        var ring = seg.RingA;
        // Write through the opener (the client produces Ring A), read on the
        // creator, as a connection does: with the eventfd wake each side
        // signals its peer, so one side cannot wake itself.
        using var peer = Segment.Open(name);
        var tx = peer.RingA;
        ring.SingleStreamMode = true;
        Http2Codec.SetStreamLiveness(ring, id => id != 1); // stream 1 was reset locally

        const int Body = 2 * MiB;
        const int First = 512 * 1024;
        var first = new byte[5 + First];
        BinaryPrimitives.WriteUInt32BigEndian(first.AsSpan(1, 4), Body);
        WriteData(tx, 1, first);

        var (h, chunk) = FrameProtocol.ReadFramePayload(ring, zeroCopy: true);
        Assert.That((h.Flags & MessageFlags.More) != 0 && chunk.IsSpeculativeZeroCopy, Is.True,
            "test sanity: the first frame must open a zero-copy chain");
        Assert.That(ring.IsZcChainActive, Is.True);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var next = Task.Run(() => FrameProtocol.ReadFramePayload(ring, cts.Token, zeroCopy: true));

        Assert.That(SpinWait.SpinUntil(() =>
        {
            var st = ring.GetState();
            return !ring.IsZcChainActive && st.ReadIdx == st.WriteIdx;
        }, TimeSpan.FromSeconds(5)), Is.True, "the dead stream's chain kept the ring frozen");

        // The peer finishes the message after all; it is dropped, and the next
        // stream's message comes through.
        var rest = Body - First;
        for (var sent = 0; sent < rest; sent += 256 * 1024)
        {
            WriteData(tx, 1, new byte[Math.Min(256 * 1024, rest - sent)]);
        }
        FrameProtocol.WriteMessage(tx, streamId: 3, Lpm(100, 5), isLast: true);

        Assert.That(next.Wait(TimeSpan.FromSeconds(10)), Is.True);
        var (h3, p3) = next.Result;
        Assert.That(h3.StreamId, Is.EqualTo(3u));
        Assert.That(LpmIntact(p3.Memory.Span, 5), Is.True);
        p3.Release();
        chunk.Release();
        var state = ring.GetState();
        Assert.That(state.ReadIdx, Is.EqualTo(state.WriteIdx));
    }

    /// <summary>
    /// lifetimes-06 through a connection: a client never reads the last
    /// response of a call (an abandoned, undisposed call), received as a
    /// zero-copy view; its trailers arrive and the stream is removed. Later
    /// calls on the same connection used to stop once the server had written
    /// one more ring of responses past it.
    /// </summary>
    [Test]
    [CancelAfter(60_000)]
    public async Task AbandonedResponse_DoesNotStopLaterCallsOnTheConnection()
    {
        var name = $"grpc_zcconn_{Guid.NewGuid():N}";
        using var server = ShmConnection.CreateAsServer(name, ringCapacity: MiB, maxStreams: 100);
        using var client = ShmConnection.ConnectAsClient(name);
        client.ZeroCopyRead = true;

        // The abandoned call: a 128 KiB response nobody reads.
        var abandoned = client.CreateStream();
        await abandoned.SendRequestHeadersAsync("/test/Abandoned", "localhost");
        await abandoned.SendHalfCloseAsync();
        var serverAbandoned = (await server.AcceptStreamAsync())!;
        await serverAbandoned.SendResponseHeadersAsync();
        await serverAbandoned.SendMessageAsync(Lpm(128 * 1024, 1));
        await serverAbandoned.SendTrailersAsync(Grpc.Core.StatusCode.OK);

        // Then three rings' worth of responses on another call.
        var next = client.CreateStream();
        await next.SendRequestHeadersAsync("/test/Next", "localhost");
        await next.SendHalfCloseAsync();
        var serverNext = (await server.AcceptStreamAsync())!;
        await serverNext.SendResponseHeadersAsync();
        const int Count = 3 * 1024;
        var send = Task.Run(async () =>
        {
            for (var i = 0; i < Count; i++)
            {
                await serverNext.SendMessageAsync(Lpm(1000, i));
            }
            await serverNext.SendTrailersAsync(Grpc.Core.StatusCode.OK);
        });
        var received = 0;
        while (received < Count)
        {
            var frame = await next.ReceiveFrameAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.That(frame, Is.Not.Null, $"stream ended after {received} messages");
            if (frame!.Value.Type == FrameType.Message)
            {
                received++;
            }
            frame.Value.ReturnToPool();
        }
        await send.WaitAsync(TimeSpan.FromSeconds(20));
        GC.KeepAlive(abandoned);
    }
}
