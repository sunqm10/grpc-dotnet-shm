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
/// What a data segment costs to set up and tear down. A connection's segment
/// holds two 64 MiB rings; on Windows creating it used to make NTFS write
/// zeros up to the second ring (~200 ms per connection), and disposing it
/// wrote every touched ring page back to disk (~350 ms with full rings).
/// Shared memory needs neither.
/// </summary>
[TestFixture]
[NonParallelizable] // timing
public class SegmentCostTests
{
    private const ulong DefaultRing = 64UL * 1024 * 1024;

    [Test]
    [Platform("Win")]
    public void WindowsSegmentFile_IsSparseAndTemporary()
    {
        var name = $"cost_{Guid.NewGuid():N}";
        using var segment = Segment.Create(name, DefaultRing, 100);
        var attributes = File.GetAttributes(segment.FilePath);
        Assert.That(attributes.HasFlag(FileAttributes.SparseFile), Is.True, attributes.ToString());
        Assert.That(attributes.HasFlag(FileAttributes.Temporary), Is.True, attributes.ToString());
    }

    [Test]
    public void CreateAndOpen_DefaultRings_TakeMilliseconds()
    {
        var times = Measure(7, () =>
        {
            var name = $"cost_{Guid.NewGuid():N}";
            var sw = Stopwatch.StartNew();
            var segment = Segment.Create(name, DefaultRing, 100);
            var peer = Segment.Open(name);
            var elapsed = sw.Elapsed;
            peer.Dispose();
            segment.Dispose();
            return elapsed;
        });
        Assert.That(Median(times), Is.LessThan(TimeSpan.FromMilliseconds(60)),
            $"create + open of a 2 x 64 MiB segment: {string.Join(", ", times.Select(t => $"{t.TotalMilliseconds:F1}"))} ms");
    }

    [Test]
    public void Dispose_AfterTheRingsWereTouched_DoesNotWriteThemToDisk()
    {
        var times = Measure(5, () =>
        {
            var name = $"cost_{Guid.NewGuid():N}";
            var segment = Segment.Create(name, DefaultRing, 100);
            var peer = Segment.Open(name);
            TouchEveryPage(segment);
            var sw = Stopwatch.StartNew();
            peer.Dispose();
            segment.Dispose();
            return sw.Elapsed;
        });
        Assert.That(Median(times), Is.LessThan(TimeSpan.FromMilliseconds(100)),
            $"dispose after touching 2 x 64 MiB: {string.Join(", ", times.Select(t => $"{t.TotalMilliseconds:F1}"))} ms");
    }

    private static void TouchEveryPage(Segment segment)
    {
        var memory = ((MappedMemoryManager)typeof(Segment)
            .GetField("_memoryManager", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(segment)!).Memory.Span;
        for (var i = 4096; i < memory.Length; i += 4096)
        {
            memory[i] = 1;
        }
    }

    private static List<TimeSpan> Measure(int runs, Func<TimeSpan> run)
    {
        run(); // warm up
        return Enumerable.Range(0, runs).Select(_ => run()).ToList();
    }

    private static TimeSpan Median(List<TimeSpan> times) => times.OrderBy(t => t).ElementAt(times.Count / 2);
}
