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

using System.Diagnostics;
using System.Reflection;
using NUnit.Framework;

namespace Grpc.Net.SharedMemory.Tests;

/// <summary>
/// A frame parked in the writer because its stream's send window is
/// exhausted. The writer must block until something can release it (a
/// WINDOW_UPDATE, a cancelled caller, a removed stream) instead of re-running
/// the drain in a loop: it used to spin a core for as long as the peer
/// withheld its window.
/// </summary>
[TestFixture]
[NonParallelizable] // measures process CPU time
public class WriterParkedFrameTests
{
    private const int PayloadLength = 100;

    [Test]
    [CancelAfter(30_000)]
    public async Task ParkedFrame_WriterBlocksUntilWindowUpdate()
    {
        using var pair = await ParkedPair.CreateAsync();

        var cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
        var passesBefore = pair.Writer.DeferredDrainPasses;
        Thread.Sleep(1000);
        var cpu = Process.GetCurrentProcess().TotalProcessorTime - cpuBefore;
        var passes = pair.Writer.DeferredDrainPasses - passesBefore;

        Assert.That(pair.Send.IsCompleted, Is.False, "The frame must stay parked while the window is empty.");
        Assert.That(passes, Is.LessThan(10),
            $"The writer re-ran the deferred drain {passes} times in 1s with nothing to release.");
        Assert.That(cpu, Is.LessThan(TimeSpan.FromMilliseconds(400)),
            $"The process used {cpu.TotalMilliseconds:F0}ms of CPU in 1s while one frame waited for a window.");

        pair.Client.AddSendQuota(pair.Stream.StreamId, PayloadLength);
        await pair.Send.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task ParkedFrame_CancelledCaller_ReturnsPromptly()
    {
        using var pair = await ParkedPair.CreateAsync();

        pair.Cancel.Cancel();

        var ex = Assert.CatchAsync(async () => await pair.Send.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.That(ex, Is.InstanceOf<OperationCanceledException>(), "The cancelled caller must be released.");
    }

    [Test]
    [CancelAfter(30_000)]
    public async Task ParkedFrame_StreamRemoved_IsReleased()
    {
        using var pair = await ParkedPair.CreateAsync();

        pair.Client.RemoveStream(pair.Stream.StreamId);

        await pair.Send.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class ParkedPair : IDisposable
    {
        public required ShmConnection Server { get; init; }
        public required ShmConnection Client { get; init; }
        public required ShmGrpcStream Stream { get; init; }
        public required Task Send { get; init; }
        public required CancellationTokenSource Cancel { get; init; }
        public ShmFrameWriter Writer => Client.FrameWriter!;

        public static async Task<ParkedPair> CreateAsync()
        {
            var name = $"grpc_test_{Guid.NewGuid():N}";
            var server = ShmConnection.CreateAsServer(name, ringCapacity: 64 * 1024, maxStreams: 16);
            var client = ShmConnection.ConnectAsClient(name);
            var stream = client.CreateStream();
            await stream.SendRequestHeadersAsync("/test/Parked", "localhost");

            // The peer has granted no window: the next DATA frame must park.
            typeof(ShmGrpcStream).GetField("_sendQuota", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(stream, 0L);

            var cancel = new CancellationTokenSource();
            var payload = new byte[PayloadLength];
            var send = Task.Factory.StartNew(
                () => client.FrameWriter!.EnqueueZeroCopyAndWait(FrameType.Message, stream.StreamId, 0, payload, cancel.Token),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            var deadline = Environment.TickCount64 + 5000;
            while (DeferredCount(client.FrameWriter!) == 0)
            {
                Assert.That(Environment.TickCount64, Is.LessThan(deadline), "Test setup: the frame never parked.");
                Assert.That(send.IsCompleted, Is.False, "Test setup: the frame was written without a window.");
                Thread.Sleep(10);
            }

            return new ParkedPair { Server = server, Client = client, Stream = stream, Send = send, Cancel = cancel };
        }

        private static int DeferredCount(ShmFrameWriter writer) =>
            (int)typeof(ShmFrameWriter).GetField("_deferredCount", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(writer)!;

        public void Dispose()
        {
            Client.Dispose();
            Server.Dispose();
            Cancel.Dispose();
        }
    }
}
