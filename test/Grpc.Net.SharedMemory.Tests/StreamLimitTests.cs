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
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using NUnit.Framework;

namespace Grpc.Net.SharedMemory.Tests;

/// <summary>
/// The per-connection concurrent-stream limit (gRFC G3 "Stream lifecycle"):
/// streams count while open or half-closed (RFC 7540 5.1.2), a server refuses
/// an excess stream with RST_STREAM(REFUSED_STREAM) rather than failing it,
/// and a refused unary call is not processed, so it is retried.
/// </summary>
[TestFixture]
[NonParallelizable]
public class StreamLimitTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    /// <summary>
    /// Exactly as many concurrent calls as the limit, on one connection. The
    /// server used to free a finished stream's slot only after its trailers
    /// were already on the ring; the client, freeing its own slot on reading
    /// them, opened a new stream the server still counted, and the call failed
    /// with "max concurrent streams exceeded".
    /// </summary>
    [Test]
    public void ConcurrencyAtTheStreamLimit_OnOneConnection_NoCallFails()
    {
        FlowControlProfileTests.RunScenario("concurrent-unary", env: new(),
            "--concurrency", "100", "--payload", "16384", "--seconds", "5",
            "--max-connections", "1", "--min-calls", "1000");
    }

    /// <summary>
    /// 400 concurrent calls on one connection with 100 stream slots: 300
    /// queue. A freed slot must wake one queued caller, not all of them. When
    /// every waiter woke per freed slot, ~300 callers raced for one slot and
    /// all but one threw and retried: queueing cost about 3x UDS at
    /// concurrency 1000.
    /// </summary>
    [Test]
    [CancelAfter(60_000)]
    public void QueueBeyondTheStreamLimit_WakesOneWaiterPerFreedSlot()
    {
        var output = FlowControlProfileTests.RunScenario("concurrent-unary", env: new(),
            "--concurrency", "400", "--payload", "1", "--seconds", "3",
            "--max-connections", "1", "--min-calls", "1000");
        var m = System.Text.RegularExpressions.Regex.Match(output, @"OK calls=(\d+) capacityRetries=(\d+)");
        Assert.That(m.Success, Is.True, output);
        long calls = long.Parse(m.Groups[1].Value), retries = long.Parse(m.Groups[2].Value);
        Assert.That(retries, Is.LessThan(calls / 10),
            $"{retries} stream-slot races for {calls} calls: freed slots wake every queued caller.");
    }

    /// <summary>
    /// Deterministic form of the race in
    /// <see cref="ConcurrencyAtTheStreamLimit_OnOneConnection_NoCallFails"/>: the server's finished stream
    /// object is still alive (as it is for a moment after sending trailers),
    /// and the client opens its next stream the moment it reads the trailers.
    /// The server must already have freed the slot.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    public async Task ServerFreesSlot_BeforeTrailersReachTheClient()
    {
        var name = $"grpc_test_{Guid.NewGuid():N}";
        using var server = ShmConnection.CreateAsServer(name, ringCapacity: 64 * 1024, maxStreams: 1);
        using var client = ShmConnection.ConnectAsClient(name);

        var first = client.CreateStream();
        await first.SendRequestHeadersAsync("/test/A", "localhost");
        await first.SendHalfCloseAsync();
        var serverFirst = (await server.AcceptStreamAsync())!;
        await WaitUntilAsync(() => serverFirst.IsRemoteHalfClosed, "the server to see the client's END_STREAM");

        // The server answers; its stream object stays alive (not disposed).
        await serverFirst.SendTrailersAsync(StatusCode.OK);
        await WaitUntilAsync(() => client.ActiveStreamCount == 0, "the client to read the trailers");

        var second = client.CreateStream();
        await second.SendRequestHeadersAsync("/test/B", "localhost");
        var accepted = await server.AcceptStreamAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(accepted!.StreamId, Is.EqualTo(second.StreamId));
        Assert.That(second.WasRefused, Is.False, "The server still counted the finished stream and refused the new one.");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task ExcessStream_IsRefusedWithRefusedStream_NotCancelled()
    {
        var name = $"grpc_test_{Guid.NewGuid():N}";
        using var server = ShmConnection.CreateAsServer(name, ringCapacity: 64 * 1024, maxStreams: 1);
        using var client = ShmConnection.ConnectAsClient(name);
        // Make the client exceed the server's limit, as a misbehaving or
        // older peer could.
        typeof(ShmConnection).GetField("_maxConcurrentStreams", Private)!.SetValue(client, 10u);

        var first = client.CreateStream();
        await first.SendRequestHeadersAsync("/test/A", "localhost");
        await server.AcceptStreamAsync();

        var excess = client.CreateStream();
        await excess.SendRequestHeadersAsync("/test/B", "localhost");

        var completion = InboundCompletion(excess);
        var ex = Assert.ThrowsAsync<HttpProtocolException>(async () => await completion.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.That(ex!.ErrorCode, Is.EqualTo(0x7), "REFUSED_STREAM");
        Assert.That(excess.WasRefused, Is.True);
        Assert.That(excess.IsCancelled, Is.False, "A refusal is not a cancellation (it would surface as Cancelled).");
    }

    [Test]
    [CancelAfter(60_000)]
    public async Task RefusedUnaryCall_IsRetried_AndSucceeds()
    {
        var name = $"grpc_test_{Guid.NewGuid():N}";
        await using var server = new ShmGrpcServer(name, maxStreams: 1);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.MapUnary<StringValue, StringValue>("/test.Limit/Hold", async (req, _) =>
        {
            if (req.Value == "hold")
            {
                await release.Task;
            }
            return new StringValue { Value = req.Value };
        });
        using var serverCts = new CancellationTokenSource();
        var serverTask = Task.Run(() => server.RunAsync(serverCts.Token));
        try
        {
            using var handler = new ShmControlHandler(name, new ShmClientTransportOptions { MaxConnectionCount = 1 });
            using var channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = handler, DisposeHttpClient = false });
            var marshaller = Marshallers.Create<StringValue>(m => m.ToByteArray(), b => StringValue.Parser.ParseFrom(b));
            var method = new Method<StringValue, StringValue>(MethodType.Unary, "test.Limit", "Hold", marshaller, marshaller);
            var invoker = channel.CreateCallInvoker();

            // Establish the connection, then let the client exceed the server's
            // limit of one so the server has to refuse.
            await WaitForAsync(() => invoker.AsyncUnaryCall(method, null, new CallOptions(), new StringValue { Value = "warm" }).ResponseAsync);
            var connection = PooledConnections(handler).Single();
            typeof(ShmConnection).GetField("_maxConcurrentStreams", Private)!.SetValue(connection, 10u);

            var retriesBefore = ShmControlHandler.RefusedStreamRetries;
            var held = invoker.AsyncUnaryCall(method, null, new CallOptions(), new StringValue { Value = "hold" }).ResponseAsync;
            await Task.Delay(100); // the held call occupies the server's only slot
            var refusedFirst = invoker.AsyncUnaryCall(method, null, new CallOptions(), new StringValue { Value = "second" }).ResponseAsync;
            await Task.Delay(20);
            release.TrySetResult();

            Assert.That((await refusedFirst.WaitAsync(TimeSpan.FromSeconds(10))).Value, Is.EqualTo("second"));
            Assert.That((await held.WaitAsync(TimeSpan.FromSeconds(10))).Value, Is.EqualTo("hold"));
            Assert.That(ShmControlHandler.RefusedStreamRetries, Is.GreaterThan(retriesBefore),
                "The second call should have been refused once and retried.");
        }
        finally
        {
            release.TrySetResult();
            serverCts.Cancel();
            try { await serverTask; } catch { }
        }
    }

    private static int ServerSlotsInUse(ShmConnection server)
        => (int)typeof(ShmConnection).GetField("_serverStreamCount", Private)!.GetValue(server)!;

    /// <summary>
    /// ordering-flow-03: the client's END_STREAM rides on its last message
    /// (grpc-go does this, and so does the coalesced unary path). The server
    /// never counted that as the client's half-close, so after sending its
    /// trailers it still held the slot until the handler disposed the stream,
    /// and the client's next stream was refused.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    public async Task EndStreamOnTheClientsMessage_ServerFreesSlotBeforeTrailers()
    {
        var name = $"grpc_test_{Guid.NewGuid():N}";
        using var server = ShmConnection.CreateAsServer(name, ringCapacity: 64 * 1024, maxStreams: 1);
        using var client = ShmConnection.ConnectAsClient(name);

        var first = client.CreateStream();
        await first.SendRequestHeadersAsync("/test/A", "localhost");
        await first.SendMessageAndHalfCloseAsync(new byte[] { 0, 0, 0, 0, 1, 42 });
        var serverFirst = (await server.AcceptStreamAsync())!;
        await WaitUntilAsync(() => serverFirst.IsRemoteHalfClosed, "the server to see the client's END_STREAM");

        await serverFirst.SendTrailersAsync(StatusCode.OK);
        Assert.That(ServerSlotsInUse(server), Is.EqualTo(0), "the server still counts a closed stream");
        await WaitUntilAsync(() => client.ActiveStreamCount == 0, "the client to read the trailers");

        var second = client.CreateStream();
        await second.SendRequestHeadersAsync("/test/B", "localhost");
        var accepted = await server.AcceptStreamAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.That(accepted!.StreamId, Is.EqualTo(second.StreamId));
        Assert.That(second.WasRefused, Is.False);
    }

    /// <summary>
    /// ordering-flow-03: the server sends its trailers before the client's
    /// END_STREAM arrives. The stream closes when that END_STREAM arrives
    /// (RFC 7540 5.1.2), and its slot must be freed then, not when the handler
    /// eventually disposes the stream.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    public async Task ClientEndStreamAfterServerTrailers_FreesTheSlot()
    {
        var name = $"grpc_test_{Guid.NewGuid():N}";
        using var server = ShmConnection.CreateAsServer(name, ringCapacity: 64 * 1024, maxStreams: 1);
        using var client = ShmConnection.ConnectAsClient(name);

        var first = client.CreateStream();
        await first.SendRequestHeadersAsync("/test/A", "localhost");
        var serverFirst = (await server.AcceptStreamAsync())!;

        await serverFirst.SendTrailersAsync(StatusCode.OK);
        Assert.That(ServerSlotsInUse(server), Is.EqualTo(1), "half-closed (local): still counted");

        await first.SendHalfCloseAsync();
        await WaitUntilAsync(() => ServerSlotsInUse(server) == 0,
            "the server to free the slot when the client's END_STREAM arrives");
        GC.KeepAlive(serverFirst); // the handler still holds the stream, undisposed
    }

    /// <summary>
    /// ordering-flow-03: a call refused with REFUSED_STREAM had already waited
    /// its turn for a slot. Its retry used to queue again at the tail, behind
    /// every caller that arrived meanwhile (about 900 at concurrency 1000).
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    public async Task RefusedRetry_QueuesAtTheFront()
    {
        var name = $"grpc_test_{Guid.NewGuid():N}";
        using var server = ShmConnection.CreateAsServer(name, ringCapacity: 64 * 1024, maxStreams: 1);
        await using var pool = new ShmConnectionPool(
            new ShmClientTransportOptions { MaxConnectionCount = 1, ConnectTimeout = TimeSpan.FromSeconds(20) },
            _ => Task.FromResult(ShmConnection.ConnectAsClient(name)));

        var conn = await pool.GetConnectionAsync(CancellationToken.None);
        var holder = conn.CreateStream(); // the only slot

        var waiting = pool.GetConnectionAsync(CancellationToken.None).AsTask();
        await WaitUntilAsync(() => PoolWaiters(pool) == 1, "the first caller to queue");
        var retry = pool.GetConnectionAsync(CancellationToken.None, atQueueFront: true).AsTask();
        await WaitUntilAsync(() => PoolWaiters(pool) == 2, "the retried call to queue");

        holder.Dispose(); // one slot frees
        var first = await Task.WhenAny(waiting, retry).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(first, Is.SameAs(retry), "the retried call must get the freed slot first");
        Assert.That(waiting.IsCompleted, Is.False);
        (await retry).CreateStream().Dispose();
        await waiting.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static int PoolWaiters(ShmConnectionPool pool)
        => (int)typeof(ShmConnectionPool).GetField("_waiterCount", Private)!.GetValue(pool)!;

    private static async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail($"Timed out waiting for {what}.");
            }
            await Task.Delay(10);
        }
    }

    private static Task InboundCompletion(ShmGrpcStream stream)
    {
        var channel = typeof(ShmGrpcStream).GetField("_inboundFrames", Private)!.GetValue(stream)!;
        var reader = channel.GetType().GetProperty("Reader")!.GetValue(channel)!;
        return (Task)reader.GetType().GetProperty("Completion")!.GetValue(reader)!;
    }

    private static List<ShmConnection> PooledConnections(ShmControlHandler handler)
    {
        var pool = typeof(ShmControlHandler).GetField("_pool", Private)!.GetValue(handler)!;
        var list = (System.Collections.IEnumerable)pool.GetType().GetField("_connections", Private)!.GetValue(pool)!;
        return list.Cast<object>()
            .Select(pc => (ShmConnection)pc.GetType().GetField("_connection", Private)!.GetValue(pc)!)
            .ToList();
    }

    private static async Task WaitForAsync(Func<Task> call)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                await call();
                return;
            }
            catch (RpcException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }
        }
    }
}
