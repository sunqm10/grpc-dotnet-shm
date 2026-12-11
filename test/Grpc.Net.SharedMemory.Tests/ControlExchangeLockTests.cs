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

using System.Text.RegularExpressions;
using Grpc.Net.SharedMemory.Synchronization;
using NUnit.Framework;

namespace Grpc.Net.SharedMemory.Tests;

/// <summary>
/// The control-segment exchange lock (gRFC G3, "Control segment") and
/// listener ownership of an endpoint.
/// </summary>
/// <remarks>
/// Every dialer writes CONNECT to the same request ring and reads its
/// response from the same response ring. Without the interprocess exchange
/// lock, separate clients dialing at once interleave their CONNECT bytes and
/// consume each other's ACCEPT, and the victims time out.
/// </remarks>
[TestFixture]
[NonParallelizable]
public class ControlExchangeLockTests
{
    [Test]
    [CancelAfter(120_000)]
    public async Task ConcurrentDials_SeparateClientsInOneProcess_AllConnectToTheirOwnSegment()
    {
        await using var endpoint = await FlowControlProfileScenarios.StartServerAsync(singleStream: false);

        var names = await FlowControlProfileScenarios.DialConcurrentlyAsync(endpoint.Name, clients: 32);

        Assert.That(names, Has.Count.EqualTo(32));
        Assert.That(names.Distinct().Count(), Is.EqualTo(32),
            "Two clients were bound to the same data segment: one consumed the other's ACCEPT.");
    }

    [Test]
    [CancelAfter(180_000)]
    public async Task ConcurrentDials_FromSeveralProcesses_AllConnectToTheirOwnSegment()
    {
        await using var endpoint = await FlowControlProfileScenarios.StartServerAsync(singleStream: false);

        // Four processes x eight clients, released at the same instant.
        var startAt = DateTimeOffset.UtcNow.AddSeconds(3).ToUnixTimeMilliseconds();
        var outputs = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            FlowControlProfileTests.RunScenario("dial", env: new(),
                "--segment", endpoint.Name, "--clients", "8", "--start-at-ms", startAt.ToString()))));

        var names = outputs.SelectMany(o => Regex.Matches(o, @"^SEGMENT (\S+)", RegexOptions.Multiline))
            .Select(m => m.Groups[1].Value).ToList();
        Assert.That(names, Has.Count.EqualTo(32));
        Assert.That(names.Distinct().Count(), Is.EqualTo(32),
            "Two clients were bound to the same data segment: one consumed the other's ACCEPT.");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task Listener_CreatesExchangeLockFile_ButNeverHoldsIt()
    {
        await using var endpoint = await FlowControlProfileScenarios.StartServerAsync(singleStream: false);
        var lockPath = ControlExchangeLock.PathFor(ControlSegmentPath(endpoint.Name));

        Assert.That(File.Exists(lockPath), Is.True, "The listener creates <control path>.lock with its control segment.");

        // A client - .NET or Go - must get the lock while the listener runs.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var held = await ControlExchangeLock.AcquireAsync(lockPath, cts.Token);
    }

    /// <summary>
    /// Dialers in one process hand the exchange lock to each other directly.
    /// They used to meet only by polling the OS lock every 5 ms, which
    /// Task.Delay rounds up to the 15.6 ms timer tick on Windows: concurrent
    /// dials completed about one per tick (1000 clients: ~16 s).
    /// </summary>
    [Test]
    [CancelAfter(60_000)]
    public async Task ExchangeLock_ReleasedInProcess_IsHandedToTheNextWaiterAtOnce()
    {
        var lockPath = Path.Combine(Path.GetTempPath(), $"grpc_shm_test_xlock_{Guid.NewGuid():N}.lock");
        try
        {
            var handoffs = new List<double>();
            var held = await ControlExchangeLock.AcquireAsync(lockPath, CancellationToken.None);
            for (var i = 0; i < 21; i++)
            {
                var next = ControlExchangeLock.AcquireAsync(lockPath, CancellationToken.None);
                await Task.Delay(20);
                Assert.That(next.IsCompleted, Is.False, "The lock was acquired while held.");
                var sw = System.Diagnostics.Stopwatch.StartNew();
                held.Dispose();
                held = await next;
                handoffs.Add(sw.Elapsed.TotalMilliseconds);
            }
            held.Dispose();
            handoffs.Sort();
            Assert.That(handoffs[handoffs.Count / 2], Is.LessThan(2.0),
                $"median hand-off {handoffs[handoffs.Count / 2]:F2} ms (all: {string.Join(", ", handoffs.Select(h => h.ToString("F1")))})");
        }
        finally
        {
            try { File.Delete(lockPath); } catch { }
        }
    }

    /// <summary>
    /// The listener must not hold up the next client while an accepted one
    /// is still opening its data segment. It used to wait (up to 30 s) for
    /// each client's ClientReady before reading the next CONNECT, which made
    /// every dial wait for the previous client's segment open: 1000
    /// concurrent dials took ~16 s, and one stalled client blocked all others.
    /// </summary>
    [Test]
    [CancelAfter(60_000)]
    public async Task AcceptedClientThatNeverMapsItsSegment_DoesNotBlockTheNextDial()
    {
        await using var endpoint = await FlowControlProfileScenarios.StartServerAsync(singleStream: false);

        // A client that completes the control exchange and then stalls.
        using (var ctl = Segment.OpenControlSegment(endpoint.Name))
        using (await ControlExchangeLock.AcquireAsync(ControlExchangeLock.PathFor(ctl.FilePath), CancellationToken.None))
        {
            var connect = ControlWire.EncodeConnectRequest(0, 0, singleStreamMode: false, ControlWire.NewConnectNonce());
            ctl.RingA.Write(new FrameHeader { Length = (uint)connect.Length, Type = FrameType.Connect }.ToBytes());
            ctl.RingA.Write(connect);
            var header = new byte[ShmConstants.FrameHeaderSize];
            for (var read = 0; read < header.Length;) read += ctl.RingB.Read(header.AsSpan(read));
            var parsed = FrameHeader.Parse(header);
            Assert.That(parsed.Type, Is.EqualTo(FrameType.Accept));
            var body = new byte[parsed.Length];
            for (var read = 0; read < body.Length;) read += ctl.RingB.Read(body.AsSpan(read));
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var names = await FlowControlProfileScenarios.DialConcurrentlyAsync(endpoint.Name, clients: 1)
            .WaitAsync(TimeSpan.FromSeconds(20));
        Assert.That(names, Has.Count.EqualTo(1));
        Assert.That(sw.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)),
            "The next dial waited for the stalled client's segment open.");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task ExchangeLock_IsExclusiveUntilReleased()
    {
        var lockPath = Path.Combine(Path.GetTempPath(), $"grpc_shm_test_xlock_{Guid.NewGuid():N}.lock");
        try
        {
            var first = await ControlExchangeLock.AcquireAsync(lockPath, CancellationToken.None);
            var second = ControlExchangeLock.AcquireAsync(lockPath, CancellationToken.None);
            await Task.Delay(200);
            Assert.That(second.IsCompleted, Is.False, "A second holder got the lock while the first held it.");

            first.Dispose();
            using var acquired = await second.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            try { File.Delete(lockPath); } catch { }
        }
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task SecondListener_OnALiveEndpoint_Fails()
    {
        await using var endpoint = await FlowControlProfileScenarios.StartServerAsync(singleStream: false);

        Assert.Throws<IOException>(() => Segment.CreateControlSegment(endpoint.Name).Dispose());
    }

    /// <summary>
    /// Tearing down many connections must not starve the ThreadPool. Each
    /// connection's dispose joins its receive-stripe threads; those used to
    /// be woken only through a ThreadPool hop, so the disposing pool threads
    /// waited on stripe threads that needed a pool thread to wake: with 32
    /// connections the pool sat on 90+ queued items for seconds.
    /// </summary>
    [Test]
    [CancelAfter(120_000)]
    public async Task DisposingManyConnections_DoesNotStarveTheThreadPool()
    {
        // Two rounds: the starvation did not hit every teardown.
        for (var round = 0; round < 2; round++)
        {
            var endpoint = await FlowControlProfileScenarios.StartServerAsync(singleStream: false);
            await FlowControlProfileScenarios.DialConcurrentlyAsync(endpoint.Name, clients: 32);

            var watch = System.Diagnostics.Stopwatch.StartNew();
            await endpoint.DisposeAsync();
            Assert.That(watch.Elapsed, Is.LessThan(TimeSpan.FromSeconds(3)),
                $"Disposing a server with 32 connections took {watch.Elapsed.TotalSeconds:F1} s (round {round + 1}); " +
                "connection teardown is starving the ThreadPool.");
        }
    }

    private static string ControlSegmentPath(string baseName)
    {
        var dir = OperatingSystem.IsLinux() && Directory.Exists("/dev/shm") ? "/dev/shm" : Path.GetTempPath();
        return Path.Combine(dir, $"grpc_shm_{baseName}{ShmConstants.ControlSegmentSuffix}");
    }
}
