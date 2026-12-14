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

using Grpc.Net.SharedMemory.Synchronization;
using NUnit.Framework;

namespace Grpc.Net.SharedMemory.Tests;

/// <summary>
/// SHM_FUTEX_SPIN_ITERATIONS: the ring's pre-wait spin (the Linux futex
/// wait). Off by default on Linux; <c>adaptive</c> restores the old adaptive
/// spin, N fixes it.
/// </summary>
[TestFixture]
public class RingSpinPolicyTests
{
    private const int Capacity = 4096;

    [TestCase(null, 0)]
    [TestCase("", 0)]
    [TestCase("abc", 0)]
    [TestCase("-5", 0)]
    [TestCase("0", 0)]
    [TestCase("500", 500)]
    [TestCase("999999", ShmConstants.SpinIterationsMax)]
    [TestCase("adaptive", ShmConstants.RingSpinAdaptive)]
    [TestCase(" Adaptive ", ShmConstants.RingSpinAdaptive)]
    public void Parse_Linux(string? value, int expected)
    {
        Assert.That(ShmConstants.ParseRingSpinOverride(value, isWindows: false), Is.EqualTo(expected));
    }

    [TestCase(null, ShmConstants.RingSpinAdaptive)]
    [TestCase("0", 0)]
    [TestCase("adaptive", ShmConstants.RingSpinAdaptive)]
    public void Parse_Windows_UnsetKeepsTheLegacyAllowSpinSwitchMeaningful(string? value, int expected)
    {
        // On Windows only SHM_WIN_ALLOW_SPIN=1 makes a ring spin at all; unset
        // keeps that switch's adaptive spin.
        Assert.That(ShmConstants.ParseRingSpinOverride(value, isWindows: true), Is.EqualTo(expected));
    }

    [Test]
    public void Default_OnLinux_IsNoSpin()
    {
        using var ring = NewRing(new SpinningSync(), ShmConstants.ParseRingSpinOverride(null, isWindows: false));
        Assert.That(ring.SpinPolicyForTest.Skip, Is.True, "A futex wait must not spin unless asked to.");
    }

    [Test]
    public void Adaptive_SpinningSync_SpinsAdaptively()
    {
        using var ring = NewRing(new SpinningSync(), spinOverride: ShmConstants.RingSpinAdaptive);
        var p = ring.SpinPolicyForTest;
        Assert.That(p.Skip, Is.False);
        Assert.That(p.Adaptive, Is.True);
        Assert.That(p.DataCutoff, Is.EqualTo(ShmConstants.SpinIterationsDefault));
    }

    [Test]
    public void Zero_DisablesTheSpin()
    {
        using var ring = NewRing(new SpinningSync(), spinOverride: 0);
        Assert.That(ring.SpinPolicyForTest.Skip, Is.True);
    }

    [Test]
    public void Fixed_SetsBothCutoffs_AndStopsAdapting()
    {
        using var ring = NewRing(new SpinningSync(), spinOverride: 50);
        var p = ring.SpinPolicyForTest;
        Assert.That(p.Skip, Is.False);
        Assert.That(p.Adaptive, Is.False);
        Assert.That((p.DataCutoff, p.SpaceCutoff), Is.EqualTo((50, 50)));

        // A wait that outlasts the spin would lower an adaptive cutoff
        // toward SpinIterationsMin (and the floor is far above 50).
        var buffer = new byte[1];
        var reader = Task.Run(() => ring.Read(buffer));
        Thread.Sleep(50);
        ring.Write(new byte[] { 1 });
        Assert.That(reader.Wait(TimeSpan.FromSeconds(5)), Is.True);
        Assert.That(ring.SpinPolicyForTest.DataCutoff, Is.EqualTo(50), "A fixed spin must not adapt.");
    }

    [Test]
    public void SyncThatSkipsSpin_StillSkips_WhenAFixedSpinIsSet()
    {
        // The override only tunes primitives that spin at all; eventfd and
        // Windows events keep blocking straight away.
        using var ring = NewRing(new SkippingSync(), spinOverride: 500);
        Assert.That(ring.SpinPolicyForTest.Skip, Is.True);
    }

    [TestCase("0", "ringSpin=0")]
    [TestCase("adaptive", "ringSpin=-1")]
    [TestCase("250", "ringSpin=250")]
    public void EnvironmentVariable_IsRead(string value, string expected)
    {
        var output = FlowControlProfileTests.RunScenario("profile",
            env: new() { ["SHM_FUTEX_SPIN_ITERATIONS"] = value });
        StringAssert.Contains(expected, output);
    }

    private static ShmRing NewRing(IRingSync sync, int spinOverride)
    {
        var ring = new ShmRing(new byte[ShmConstants.RingHeaderSize + Capacity], 0, Capacity, sync);
        ring.ApplySpinPolicy(sync, spinOverride);
        return ring;
    }

    private class SpinningSync : IRingSync
    {
        private readonly SemaphoreSlim _data = new(0);
        public virtual bool SkipSpinWait => false;
        public bool WaitForData(uint expectedSeq, TimeSpan? timeout, CancellationToken cancellationToken) =>
            _data.Wait(timeout ?? TimeSpan.FromMilliseconds(10), cancellationToken) || true;
        public bool WaitForSpace(uint expectedSeq, TimeSpan? timeout, CancellationToken cancellationToken) => true;
        public bool WaitForContig(uint expectedSeq, TimeSpan? timeout, CancellationToken cancellationToken) => true;
        public void SignalData() => _data.Release();
        public void SignalSpace() { }
        public void SignalContig() { }
        public void Dispose() => _data.Dispose();
    }

    private sealed class SkippingSync : SpinningSync
    {
        public override bool SkipSpinWait => true;
    }
}
