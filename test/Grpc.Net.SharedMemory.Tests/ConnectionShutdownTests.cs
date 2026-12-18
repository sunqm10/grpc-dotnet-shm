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

using System.Reflection;
using NUnit.Framework;

namespace Grpc.Net.SharedMemory.Tests;

/// <summary>
/// In-flight streams when the peer shuts down (gRFC G3 "Stream lifecycle",
/// "Connection shutdown"): a GOAWAY's Last-Stream-ID marks the streams the
/// peer never started (unprocessed, safe to retry); a connection that ends
/// without such evidence leaves its in-flight streams' outcome unknown. In
/// both cases they must end, as gRPC Unavailable, instead of waiting forever.
/// </summary>
[TestFixture]
public class ConnectionShutdownTests
{
    [Test]
    [CancelAfter(30_000)]
    public async Task GoAway_CarriesLastStreamId_AndFailsOnlyLaterStreamsAsUnprocessed()
    {
        var name = $"grpc_test_{Guid.NewGuid():N}";
        using var server = ShmConnection.CreateAsServer(name, ringCapacity: 64 * 1024, maxStreams: 100);
        using var client = ShmConnection.ConnectAsClient(name);

        var started1 = client.CreateStream();
        var started3 = client.CreateStream();
        await started1.SendRequestHeadersAsync("/test/A", "localhost");
        await started3.SendRequestHeadersAsync("/test/B", "localhost");
        Assert.That((await server.AcceptStreamAsync())!.StreamId, Is.EqualTo(1));
        Assert.That((await server.AcceptStreamAsync())!.StreamId, Is.EqualTo(3));
        var notStarted5 = client.CreateStream(); // never sent to the server

        var goAway = new TaskCompletionSource<GoAwayEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.GoAwayReceived += (_, e) => goAway.TrySetResult(e);
        server.SendGoAway("shutting down");

        var args = await goAway.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(args.LastStreamId, Is.EqualTo(3u), "GOAWAY must carry the highest stream the server accepted.");

        Assert.That(Loss(notStarted5), Is.Not.Null, "A stream above Last-Stream-ID must end.");
        Assert.That(Loss(notStarted5)!.Unprocessed, Is.True, "...as unprocessed: the server never started it.");
        Assert.That(Loss(started1), Is.Null, "Streams at or below Last-Stream-ID may finish.");
        Assert.That(Loss(started3), Is.Null, "Streams at or below Last-Stream-ID may finish.");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task PeerRingClosed_WithoutGoAway_FailsInFlightStreamsAsUnknown()
    {
        var name = $"grpc_test_{Guid.NewGuid():N}";
        using var server = ShmConnection.CreateAsServer(name, ringCapacity: 64 * 1024, maxStreams: 100);
        using var client = ShmConnection.ConnectAsClient(name);

        var stream = client.CreateStream();
        await stream.SendRequestHeadersAsync("/test/A", "localhost");
        await server.AcceptStreamAsync();

        // The server's side goes away with no GOAWAY: close the ring it writes.
        server.TxRing.Close();

        var loss = await WaitForLossAsync(stream);
        Assert.That(loss.Unprocessed, Is.False, "Without a GOAWAY the outcome is unknown.");
        Assert.That(client.IsClosed, Is.True, "The connection must stop being used.");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task ServerDispose_FailsStartedStreamsAsUnknown_AndUnsentOnesAsUnprocessed()
    {
        var name = $"grpc_test_{Guid.NewGuid():N}";
        var server = ShmConnection.CreateAsServer(name, ringCapacity: 64 * 1024, maxStreams: 100);
        using var client = ShmConnection.ConnectAsClient(name);

        var started = client.CreateStream();
        await started.SendRequestHeadersAsync("/test/A", "localhost");
        await server.AcceptStreamAsync();
        var notStarted = client.CreateStream();

        server.Dispose(); // GOAWAY (Last-Stream-ID 1), then the rings close

        Assert.That((await WaitForLossAsync(started)).Unprocessed, Is.False);
        Assert.That((await WaitForLossAsync(notStarted)).Unprocessed, Is.True);
    }

    /// <summary>
    /// close-failure-client-never-publishes-closed: a disposing client sent
    /// GOAWAY but never set its ring's Closed flag (only the server did), and
    /// the server's peer-gone path never ended its accept loop. The server
    /// kept every dead client connection (reader, writer and stripe threads,
    /// the mapping) until some later CONNECT purged it.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    public async Task ClientDispose_PublishesClosed_AndTheServerConnectionEnds()
    {
        var name = $"grpc_test_{Guid.NewGuid():N}";
        using var server = ShmConnection.CreateAsServer(name, ringCapacity: 64 * 1024, maxStreams: 100);
        var client = ShmConnection.ConnectAsClient(name);
        var accepting = Task.Run(async () =>
        {
            await foreach (var _ in server.AcceptStreamsAsync())
            {
            }
        });

        client.Dispose();

        Assert.That(SpinWait.SpinUntil(() => server.RxRing.IsClosed, TimeSpan.FromSeconds(10)), Is.True,
            "the client must close the ring it produces");
        Assert.That(await Task.WhenAny(accepting, Task.Delay(TimeSpan.FromSeconds(10))), Is.SameAs(accepting),
            "the server's accept loop must end once the client is gone");
    }

    /// <summary>
    /// lifetimes-05: a connection disposed on its own frame-reader thread (a
    /// drained pooled connection whose last stream ends on TRAILERS, or any
    /// handler running inline on the reader) skipped unmapping its segment to
    /// avoid unmapping under the reader, and nothing unmapped it later: the
    /// mapping, file handle and eventfds leaked for good.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    public async Task DisposeOnTheReaderThread_StillUnmapsTheSegment()
    {
        var name = $"grpc_test_{Guid.NewGuid():N}";
        using var server = ShmConnection.CreateAsServer(name, ringCapacity: 64 * 1024, maxStreams: 100);
        var client = ShmConnection.ConnectAsClient(name);
        var disposedOnReader = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.GoAwayReceived += (_, _) =>
        {
            disposedOnReader.TrySetResult(Thread.CurrentThread.Name?.StartsWith("ShmFrameReader", StringComparison.Ordinal) == true);
            client.Dispose();
        };

        server.SendGoAway("going away");

        Assert.That(await disposedOnReader.Task.WaitAsync(TimeSpan.FromSeconds(10)), Is.True,
            "test sanity: the dispose must run on the reader thread");
        var segment = typeof(ShmConnection).GetField("_segment", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
        var disposed = typeof(Segment).GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.That(SpinWait.SpinUntil(() => (int)disposed.GetValue(segment)! != 0, TimeSpan.FromSeconds(10)), Is.True,
            "the segment must be unmapped once the reader has exited");
    }

    /// <summary>
    /// Found in the round-4 Linux gate: a listener disposed while its first
    /// accept was starting the control loop joined a thread that was
    /// published but not yet started, and DisposeAsync threw
    /// ThreadStateException.
    /// </summary>
    [Test]
    [CancelAfter(60_000)]
    public async Task ListenerDispose_RacingTheFirstAccept_DoesNotThrow()
    {
        for (var i = 0; i < 100; i++)
        {
            var listener = new ShmControlListener($"grpc_test_{Guid.NewGuid():N}", ringCapacity: 64 * 1024);
            using var cts = new CancellationTokenSource();
            var accept = Task.Run(() => listener.AcceptAsync(cts.Token));
            var dispose = Task.Run(async () => await listener.DisposeAsync());
            Assert.DoesNotThrowAsync(async () => await dispose);
            cts.Cancel();
            try { await accept; } catch (OperationCanceledException) { } catch (ObjectDisposedException) { }
        }
    }

    private static ShmConnectionLostException? Loss(ShmGrpcStream stream) =>
        (ShmConnectionLostException?)typeof(ShmGrpcStream)
            .GetField("_connectionLoss", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(stream);

    private static async Task<ShmConnectionLostException> WaitForLossAsync(ShmGrpcStream stream)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (Loss(stream) is { } loss)
            {
                return loss;
            }
            await Task.Delay(20);
        }
        Assert.Fail($"Stream {stream.StreamId} was still in flight 10 s after the peer went away.");
        return null!;
    }
}
