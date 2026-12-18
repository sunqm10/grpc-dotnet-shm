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
/// Client in the test process, server in a child process, under the wake
/// mechanism this test run is configured for: on Linux eventfd by default
/// (the pair travels over SCM_RIGHTS between the processes), the futex
/// fallback with <c>SHM_EVENTFD_WAKE=0</c>; named events on Windows. The
/// zero-length-message, shutdown, stream-limit and flow-control cases of the
/// in-process suites, rerun across processes (round 4: the round-3 fixes had
/// no end-to-end coverage on the eventfd path), plus a check that both ends
/// really selected the configured mechanism.
/// </summary>
[TestFixture]
[NonParallelizable]
public class CrossProcessTests
{
    private static readonly Marshaller<BytesValue> s_marshaller =
        Marshallers.Create<BytesValue>(m => m.ToByteArray(), b => BytesValue.Parser.ParseFrom(b));
    private static readonly Method<BytesValue, BytesValue> s_echo =
        new(MethodType.Unary, "test.FlowControlProfile", "Echo", s_marshaller, s_marshaller);
    private static readonly Method<BytesValue, BytesValue> s_duplex =
        new(MethodType.DuplexStreaming, "test.FlowControlProfile", "Duplex", s_marshaller, s_marshaller);

    /// <summary>The mechanism this run is configured for.</summary>
    internal static string ExpectedWake =>
        OperatingSystem.IsWindows() ? "windows-named-event"
        : Environment.GetEnvironmentVariable("SHM_EVENTFD_WAKE") == "0" ? "futex" : "eventfd";

    private static (ShmControlHandler Handler, GrpcChannel Channel) Connect(string name, bool singleStream, int maxConnections = 0)
    {
        var handler = new ShmControlHandler(name, new ShmClientTransportOptions
        {
            SingleStreamMode = singleStream,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            MaxConnectionCount = maxConnections,
        });
        var channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = handler,
            DisposeHttpClient = false,
        });
        return (handler, channel);
    }

    private static List<ShmConnection> ClientConnections(ShmControlHandler handler)
    {
        const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic;
        var list = new List<ShmConnection>();
        if (typeof(ShmControlHandler).GetField("_directConnection", F)?.GetValue(handler) is ShmConnection direct)
        {
            list.Add(direct);
        }
        if (typeof(ShmControlHandler).GetField("_pool", F)!.GetValue(handler) is { } pool)
        {
            var conns = (System.Collections.IEnumerable)pool.GetType().GetField("_connections", F)!.GetValue(pool)!;
            list.AddRange(conns.Cast<object>().Select(pc => (ShmConnection)pc.GetType().GetField("_connection", F)!.GetValue(pc)!));
        }
        return list;
    }

    private static string NewName() => $"xproc_{Guid.NewGuid():N}";

    [TestCase(false)]
    [TestCase(true)]
    [CancelAfter(60_000)]
    public async Task BothEnds_UseTheConfiguredWakeMechanism(bool singleStream)
    {
        var name = NewName();
        await using var server = await FlowControlProfileScenarios.ServerProcess.StartAsync(name, singleStream);
        var (handler, channel) = Connect(name, singleStream);
        using var _h = handler;
        using var _c = channel;

        await channel.CreateCallInvoker().AsyncUnaryCall(s_echo, null, new CallOptions(),
            new BytesValue { Value = ByteString.CopyFrom(new byte[] { 1, 2, 3 }) }).ResponseAsync;

        Assert.That(ClientConnections(handler).Select(c => c.WakeMechanism), Is.All.EqualTo(ExpectedWake).And.Not.Empty,
            "client side selected another wake mechanism than configured");
        Assert.That(await server.WakeMechanismsAsync(), Is.All.EqualTo(ExpectedWake).And.Not.Empty,
            "server side selected another wake mechanism than configured");
    }

    /// <summary>ZeroLengthMessageTests across processes: empty messages both ways.</summary>
    [TestCase(false)]
    [TestCase(true)]
    [CancelAfter(60_000)]
    public async Task ZeroLengthMessages_UnaryAndDuplex(bool singleStream)
    {
        var name = NewName();
        await using var server = await FlowControlProfileScenarios.ServerProcess.StartAsync(name, singleStream);
        var (handler, channel) = Connect(name, singleStream);
        using var _h = handler;
        using var _c = channel;
        var invoker = channel.CreateCallInvoker();

        var empty = new BytesValue(); // serializes to 0 bytes
        var response = await invoker.AsyncUnaryCall(s_echo, null, new CallOptions(deadline: DateTime.UtcNow.AddSeconds(20)), empty).ResponseAsync;
        Assert.That(response.Value.Length, Is.EqualTo(0));

        using var call = invoker.AsyncDuplexStreamingCall(s_duplex, null, new CallOptions(deadline: DateTime.UtcNow.AddSeconds(20)));
        var sent = new[] { 0, 5, 0, 0, 100, 0 };
        foreach (var n in sent)
        {
            await call.RequestStream.WriteAsync(new BytesValue { Value = ByteString.CopyFrom(new byte[n]) });
            Assert.That(await call.ResponseStream.MoveNext(CancellationToken.None), Is.True);
            Assert.That(call.ResponseStream.Current.Value.Length, Is.EqualTo(n));
        }
        await call.RequestStream.CompleteAsync();
        Assert.That(await call.ResponseStream.MoveNext(CancellationToken.None), Is.False);
        Assert.That(call.GetStatus().StatusCode, Is.EqualTo(StatusCode.OK));
    }

    /// <summary>
    /// ConnectionShutdownTests across processes: the server shuts down while
    /// a call is in flight; the call must end as Unavailable, not hang.
    /// </summary>
    [Test]
    [CancelAfter(60_000)]
    public async Task ServerShutdown_InFlightCallEndsUnavailable()
    {
        var name = NewName();
        var server = await FlowControlProfileScenarios.ServerProcess.StartAsync(name, singleStream: false);
        var (handler, channel) = Connect(name, singleStream: false);
        using var _h = handler;
        using var _c = channel;

        using var call = channel.CreateCallInvoker().AsyncDuplexStreamingCall(s_duplex, null, new CallOptions());
        await call.RequestStream.WriteAsync(new BytesValue { Value = ByteString.CopyFrom(new byte[] { 7 }) });
        Assert.That(await call.ResponseStream.MoveNext(CancellationToken.None), Is.True);

        await server.DisposeAsync(); // GOAWAY, then the rings and segment close

        var ex = Assert.ThrowsAsync<RpcException>(async () =>
            await call.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.That(ex!.StatusCode, Is.EqualTo(StatusCode.Unavailable));
    }

    /// <summary>
    /// StreamLimitTests across processes: 300 concurrent calls on one
    /// connection with 100 stream slots; the excess queues and every call
    /// succeeds.
    /// </summary>
    [Test]
    [CancelAfter(120_000)]
    public async Task QueueBeyondTheStreamLimit_AllCallsSucceed()
    {
        var name = NewName();
        await using var server = await FlowControlProfileScenarios.ServerProcess.StartAsync(name, singleStream: false, maxStreams: 100);
        var (handler, channel) = Connect(name, singleStream: false, maxConnections: 1);
        using var _h = handler;
        using var _c = channel;
        var invoker = channel.CreateCallInvoker();

        var calls = Enumerable.Range(0, 300).Select(i => Task.Run(async () =>
        {
            var request = new BytesValue { Value = ByteString.CopyFrom(BitConverter.GetBytes(i)) };
            for (var k = 0; k < 10; k++)
            {
                var r = await invoker.AsyncUnaryCall(s_echo, null, new CallOptions(deadline: DateTime.UtcNow.AddSeconds(60)), request).ResponseAsync;
                Assert.That(r.Value, Is.EqualTo(request.Value));
            }
        })).ToArray();
        await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(90));
        Assert.That(ClientConnections(handler), Has.Count.EqualTo(1));
    }

    /// <summary>FlowControlProfileTests across processes (small window, no frame cap).</summary>
    [TestCase("concurrent-unary", "--concurrency", "8", "--payload", "65536", "--seconds", "3", "--min-calls", "1")]
    [TestCase("duplex-sequence", "--sizes", "1024,65000,65000,1,65000")]
    [TestCase("server-stream-early-return", "--count", "200", "--payload", "32768")]
    public void SmallWindow_FlowControl(string scenario, params string[] args)
    {
        foreach (var singleStream in new[] { false, true })
        {
            FlowControlProfileTests.RunScenario(scenario,
                env: new() { ["SHM_INITIAL_WINDOW"] = "65535", ["SHM_FAIR_MAX_FRAME"] = null },
                new[] { "--expect-window", "65535", "--single-stream", singleStream.ToString(), "--server-process", "true" }
                    .Concat(args).ToArray());
        }
    }

    /// <summary>
    /// A side's reader (waiting for data) and writer (waiting for ring space)
    /// share one eventfd. A peer update that satisfied both, drained by the
    /// reader just after the writer had checked its condition, left the
    /// writer asleep for good: forwarding only "when my own condition is
    /// unmet" missed it (the Go implementation hit this in its round-4 Linux
    /// gate: 1 MiB ring, 32 streaming calls, 8 KiB and 400 KiB messages).
    /// Every drain is now broadcast to the side's other waiters.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void SharedWake_ReaderAndBlockedWriters_NoLostWake(bool serverProcess)
    {
        for (var round = 0; round < 3; round++)
        {
            FlowControlProfileTests.RunScenario("duplex-heavy", env: new(),
                "--concurrency", "32", "--sizes", "8192,409600", "--seconds", "5",
                "--ring-bytes", (1024 * 1024).ToString(), "--server-process", serverProcess.ToString());
        }
    }

    /// <summary>
    /// linux-paths-01 / conformance-control-segment-eventfd: the control
    /// segment uses the shared-word futex path and exchanges no eventfds
    /// (gRFC G3), whatever the data segments use. With eventfds enabled it
    /// used to allocate a pair and serve them over a control .fds.sock, so a
    /// futex-signalling dialer (Go, or a .NET dialer whose handoff failed)
    /// never woke the listener and stalled every dial behind the lock.
    /// </summary>
    [Test]
    public void ControlSegment_ExchangesNoEventfds()
    {
        var baseName = NewName();
        using var control = Segment.CreateControlSegment(baseName);
        Assert.That(control.WakeMechanism, Is.EqualTo(OperatingSystem.IsWindows() ? "windows-named-event" : "futex"));
        Assert.That(File.Exists(control.FilePath + ".fds.sock"), Is.False, "no fd-pass socket for a control segment");
        using var opened = Segment.OpenControlSegment(baseName);
        Assert.That(opened.WakeMechanism, Is.EqualTo(OperatingSystem.IsWindows() ? "windows-named-event" : "futex"));
    }

    /// <summary>
    /// linux-paths-06: segment, control and .owner files were created
    /// 0666 &amp; ~umask, readable by any local user (gRFC G3: SHOULD be 0600).
    /// </summary>
    [Test]
    [Platform("Linux")]
    public void SegmentFiles_AreOwnerOnly()
    {
        var baseName = NewName();
        using var control = Segment.CreateControlSegment(baseName);
        using var data = Segment.Create(baseName + "_conn_1", ringCapacity: 64 * 1024, maxStreams: 10);
        const UnixFileMode OwnerRw = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.That(File.GetUnixFileMode(control.FilePath), Is.EqualTo(OwnerRw));
        Assert.That(File.GetUnixFileMode(control.FilePath + ".owner"), Is.EqualTo(OwnerRw));
        Assert.That(File.GetUnixFileMode(Synchronization.ControlExchangeLock.PathFor(control.FilePath)), Is.EqualTo(OwnerRw));
        Assert.That(File.GetUnixFileMode(data.FilePath), Is.EqualTo(OwnerRw));
    }

    /// <summary>
    /// linux-paths-05: the listener created its exchange lock file with a
    /// .NET FileStream, which takes flock(LOCK_SH) on Linux, so a listener
    /// starting while a dialer held the lock (the dialer re-creates a missing
    /// lock file) failed, and leaked its fresh control segment.
    /// </summary>
    [Test]
    [CancelAfter(30_000)]
    public async Task ListenerStarts_WhileADialerHoldsTheExchangeLock()
    {
        var baseName = NewName();
        string controlPath;
        using (var first = Segment.CreateControlSegment(baseName))
        {
            controlPath = first.FilePath;
        }
        using var held = await Synchronization.ControlExchangeLock.AcquireAsync(
            Synchronization.ControlExchangeLock.PathFor(controlPath), CancellationToken.None);

        using var control = Segment.CreateControlSegment(baseName);
        Assert.That(control.FilePath, Is.EqualTo(controlPath));
    }
}
