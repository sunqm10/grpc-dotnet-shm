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

using System.Collections;
using System.Reflection;
using NUnit.Framework;

namespace Grpc.Net.SharedMemory.Tests;

/// <summary>
/// Shutdown of <see cref="ShmFrameWriter"/> against an inline writer that
/// holds the writer lease.
/// </summary>
/// <remarks>
/// Inline writers (HALFCLOSE, TRAILERS, DrainAllQueued) park frames in the
/// per-stream <c>_deferred</c> table on the caller's thread while holding the
/// lease. The shutdown cleanups in WriterLoop and Dispose used to walk and
/// clear that table without the lease, on the assumption that only the
/// WriterLoop thread ever mutates it. With an inline writer active during
/// Dispose that could throw from the iteration, corrupt the dictionary, or
/// clear the table before the inline writer parked into it, leaving a parked
/// caller whose completion signal is never set blocked forever.
/// </remarks>
[TestFixture]
public class ShmFrameWriterShutdownTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Test]
    [CancelAfter(30_000)]
    public void Dispose_WhileInlineWriterHoldsLease_WaitsAndReleasesParkedFrames()
    {
        var name = $"test_writer_shutdown_{Guid.NewGuid():N}";
        using var connection = ShmConnection.CreateAsServer(name, ringCapacity: 64 * 1024, maxStreams: 4);
        var writer = connection.FrameWriter!;
        const uint streamId = 7;

        Assert.That(writer.TryPauseWriterLoop(), Is.True, "Test setup: take the writer lease as an inline writer.");
        var first = new ManualResetEventSlim(false);
        var second = new ManualResetEventSlim(false);
        Task dispose;
        try
        {
            // A frame already parked for the stream, as FlushBatch or
            // DrainAllQueued leaves one when the send window is short.
            SeedDeferred(writer, streamId, first);

            dispose = Task.Run(writer.Dispose);
            // Give the writer loop time to observe shutdown and reach its cleanup.
            Thread.Sleep(300);

            Assert.That(DeferredCount(writer), Is.EqualTo(1),
                "Shutdown cleanup touched _deferred while an inline writer held the lease.");
            Assert.That(first.IsSet, Is.False,
                "Shutdown released a parked frame while an inline writer held the lease.");

            // The inline writer now parks its own terminator behind the stream's
            // parked frame, as WriteInlineHalfClose / WriteInlineTrailersFrame do.
            Assert.That(TryParkBehindDeferred(writer, streamId, second), Is.True,
                "The lease holder must still be able to park behind the stream's frames.");
        }
        finally
        {
            writer.ResumeWriterLoop();
        }

        Assert.That(dispose.Wait(TimeSpan.FromSeconds(10)), Is.True, "Dispose did not return after the lease was released.");
        Assert.That(first.IsSet && second.IsSet, Is.True,
            $"Every parked frame must be released at shutdown (first={first.IsSet}, second={second.IsSet}); " +
            "a caller waiting on an unreleased one blocks forever.");
        Assert.That(DeferredCount(writer), Is.EqualTo(0), "_deferred must be empty after shutdown.");
    }

    [Test]
    [CancelAfter(30_000)]
    public void AfterDispose_InlineWritesAreRefusedWithoutBlocking()
    {
        var name = $"test_writer_shutdown_{Guid.NewGuid():N}";
        using var connection = ShmConnection.CreateAsServer(name, ringCapacity: 64 * 1024, maxStreams: 4);
        var writer = connection.FrameWriter!;

        writer.Dispose();

        Assert.That(writer.TryPauseWriterLoop(), Is.False,
            "After shutdown no inline writer may take the lease and write the ring.");

        // ExecuteInline falls back to handing the action to the writer loop,
        // which has exited; it must fail fast rather than wait forever.
        var ran = false;
        var call = Task.Run(() => writer.ExecuteInline(() => ran = true));
        Assert.That(((IAsyncResult)call).AsyncWaitHandle.WaitOne(TimeSpan.FromSeconds(10)), Is.True,
            "ExecuteInline blocked after the writer shut down.");
        Assert.That(call.IsFaulted, Is.True, "ExecuteInline after shutdown must throw.");
        Assert.That(call.Exception!.GetBaseException(), Is.InstanceOf<ObjectDisposedException>());
        Assert.That(ran, Is.False, "The action must not run after shutdown.");
    }

    // ----- Reflection helpers -----

    private static Type FrameEntryType =>
        typeof(ShmFrameWriter).GetNestedType("FrameEntry", BindingFlags.NonPublic)
        ?? throw new InvalidOperationException("ShmFrameWriter.FrameEntry not found");

    private static object NewEntry(uint streamId, ManualResetEventSlim signal)
    {
        var entry = Activator.CreateInstance(FrameEntryType)!;
        void Set(string field, object? value) =>
            FrameEntryType.GetField(field, BindingFlags.Instance | BindingFlags.Public)!.SetValue(entry, value);
        Set("Type", FrameType.HalfClose);
        Set("StreamId", streamId);
        Set("Flags", (byte)0);
        Set("Length", 0);
        Set("Payload", ReadOnlyMemory<byte>.Empty);
        Set("CompletionSignal", signal);
        return entry;
    }

    private static void SeedDeferred(ShmFrameWriter writer, uint streamId, ManualResetEventSlim signal)
    {
        var deferred = (IDictionary)typeof(ShmFrameWriter).GetField("_deferred", Private)!.GetValue(writer)!;
        var listType = typeof(LinkedList<>).MakeGenericType(FrameEntryType);
        var list = Activator.CreateInstance(listType)!;
        listType.GetMethod("AddLast", new[] { FrameEntryType })!.Invoke(list, new[] { NewEntry(streamId, signal) });
        deferred[streamId] = list;
        typeof(ShmFrameWriter).GetField("_deferredCount", Private)!.SetValue(writer, 1);
    }

    private static int DeferredCount(ShmFrameWriter writer) =>
        (int)typeof(ShmFrameWriter).GetField("_deferredCount", Private)!.GetValue(writer)!;

    private static bool TryParkBehindDeferred(ShmFrameWriter writer, uint streamId, ManualResetEventSlim signal)
    {
        var park = typeof(ShmFrameWriter).GetMethod("TryParkBehindDeferredLocked", Private)
            ?? throw new InvalidOperationException("TryParkBehindDeferredLocked not found");
        return (bool)park.Invoke(writer, new[] { NewEntry(streamId, signal) })!;
    }
}
