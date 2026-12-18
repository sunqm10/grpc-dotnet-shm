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
using NUnit.Framework;

namespace Grpc.Net.SharedMemory.Tests;

/// <summary>
/// End-to-end regression tests under non-default flow-control profiles.
/// </summary>
/// <remarks>
/// The profile variables are read once per process, so each test runs its
/// scenario in a child process (this assembly, see
/// <see cref="FlowControlProfileScenarios"/>) with the variables set. The
/// child verifies the profile actually took effect before running.
/// </remarks>
[TestFixture]
[NonParallelizable]
public class FlowControlProfileTests
{
    private const string FairWindow = "65535";
    private const string FairFrame = "16384";

    /// <summary>
    /// Fair profile, 8 concurrent 64 KiB unary calls on one connection.
    /// A unary response larger than the remaining send window used to be
    /// written with a blocking write by another stream's inline writer;
    /// when its stream was disposed mid-write the tail was lost and the
    /// client failed with "Failed to deserialize response message." or hung.
    /// </summary>
    [TestCase(true, TestName = "FairProfile_ConcurrentLargeUnary_AllResponsesIntact(singleStream)")]
    [TestCase(false, TestName = "FairProfile_ConcurrentLargeUnary_AllResponsesIntact(multiplexed)")]
    public void FairProfile_ConcurrentLargeUnary_AllResponsesIntact(bool singleStream)
    {
        RunScenario("concurrent-unary",
            env: new() { ["SHM_INITIAL_WINDOW"] = FairWindow, ["SHM_FAIR_MAX_FRAME"] = FairFrame },
            "--expect-window", FairWindow,
            "--single-stream", singleStream.ToString(),
            "--concurrency", "8", "--payload", "65536", "--seconds", "5", "--min-calls", "100");
    }

    /// <summary>
    /// A stream window smaller than the message, with no frame cap. The
    /// sender used to reserve the whole message against the window in one
    /// request that could never be granted: a silent hang on the first call.
    /// </summary>
    [Test]
    public void WindowSmallerThanMessage_SingleUnary_Completes()
    {
        RunScenario("concurrent-unary",
            env: new() { ["SHM_INITIAL_WINDOW"] = FairWindow, ["SHM_FAIR_MAX_FRAME"] = null },
            "--expect-window", FairWindow,
            "--concurrency", "1", "--payload", (1024 * 1024).ToString(),
            "--seconds", "0", "--min-calls", "1", "--call-timeout-s", "15");
    }

    /// <summary>
    /// Fair profile, 8 concurrent 64 KiB unary calls, connection closed from
    /// either side while they are in flight, repeatedly; after a server-side
    /// close the client connection is then disposed locally. No caller may
    /// stay blocked and no exception may escape the transport.
    /// </summary>
    /// <remarks>
    /// Covers the writer's shutdown cleanup of per-stream parked frames
    /// (<c>ShmFrameWriter._deferred</c>), which must not race inline writers
    /// and must release every parked caller.
    /// </remarks>
    [TestCase(true, TestName = "FairProfile_CloseDuringLargeUnary_NoCallerBlocked(singleStream)")]
    [TestCase(false, TestName = "FairProfile_CloseDuringLargeUnary_NoCallerBlocked(multiplexed)")]
    public void FairProfile_CloseDuringLargeUnary_NoCallerBlocked(bool singleStream)
    {
        RunScenario("dispose-midflight",
            env: new() { ["SHM_INITIAL_WINDOW"] = FairWindow, ["SHM_FAIR_MAX_FRAME"] = FairFrame },
            "--expect-window", FairWindow,
            "--single-stream", singleStream.ToString(),
            "--concurrency", "8", "--payload", "65536", "--iterations", "40");
    }

    /// <summary>
    /// When the server goes away mid-call, the client fails its in-flight
    /// calls by itself, as Unavailable, without the application disposing the
    /// channel. It used to mark the connection closed (both rings closed) but
    /// never complete its streams, so the callers waited for their deadline,
    /// or forever without one.
    /// </summary>
    [Test]
    public void ServerClose_InFlightCallsFailWithoutLocalDispose()
    {
        RunScenario("dispose-midflight",
            env: new(),
            "--single-stream", "false",
            "--concurrency", "8", "--payload", "65536", "--iterations", "8",
            "--require-peer-close-detection", "true");
    }

    /// <summary>
    /// A 65535 stream window without the matching 16 KiB frame cap, 8
    /// concurrent 64 KiB unary calls, in single-stream and multiplexed mode.
    /// The writer used to size DATA frames from the ring alone, so a frame of
    /// 65545 bytes exceeded the receiver's window: calls hung, or failed with
    /// FLOW_CONTROL_ERROR. No DATA frame may exceed the initial window
    /// (RFC 9113 section 6.9.1), with or without a frame cap.
    /// </summary>
    [TestCase(true)]
    [TestCase(false)]
    public void SmallWindowWithoutFrameCap_ConcurrentUnary(bool singleStream)
    {
        RunScenario("concurrent-unary",
            env: new() { ["SHM_INITIAL_WINDOW"] = FairWindow, ["SHM_FAIR_MAX_FRAME"] = null },
            "--expect-window", FairWindow,
            "--single-stream", singleStream.ToString(),
            "--concurrency", "8", "--payload", "65536", "--seconds", "3", "--min-calls", "1");
    }

    /// <summary>
    /// ordering-flow-01: a server-streaming handler sends more than the window
    /// holds, fire-and-forget, and returns; its stream leaves the stream map
    /// while messages are parked for credit. Later messages used to be written
    /// ahead of the parked ones, the parked ones were then dropped, and the
    /// trailers still said OK: a reordered, truncated stream with status OK.
    /// </summary>
    [TestCase(true, TestName = "SmallWindow_ServerStreamHandlerReturnsEarly_AllMessagesInOrder(singleStream)")]
    [TestCase(false, TestName = "SmallWindow_ServerStreamHandlerReturnsEarly_AllMessagesInOrder(multiplexed)")]
    public void SmallWindow_ServerStreamHandlerReturnsEarly_AllMessagesInOrder(bool singleStream)
    {
        RunScenario("server-stream-early-return",
            env: new() { ["SHM_INITIAL_WINDOW"] = FairWindow, ["SHM_FAIR_MAX_FRAME"] = null },
            "--expect-window", FairWindow,
            "--single-stream", singleStream.ToString(),
            "--count", "200", "--payload", "32768");
    }

    /// <summary>
    /// ordering-flow-02: with a 65,535-byte window and no frame cap, a small
    /// message leaves some credit unacknowledged (the receiver returns credit
    /// in quarter-window steps), and the next 64 KiB message's first frame
    /// needed more credit than the window would ever show: a permanent hang.
    /// Two 60,000-byte messages hung the same way under the whole-message
    /// wait. A sender must send what the window allows.
    /// </summary>
    [TestCase("1024,65000,65000,1,65000", TestName = "SmallWindow_SmallThenLargeMessage_OnOneStream_Completes(mixed)")]
    [TestCase("60000,60000,60000", TestName = "SmallWindow_SmallThenLargeMessage_OnOneStream_Completes(nearWindow)")]
    public void SmallWindow_SmallThenLargeMessage_OnOneStream_Completes(string sizes)
    {
        foreach (var singleStream in new[] { false, true })
        {
            RunScenario("duplex-sequence",
                env: new() { ["SHM_INITIAL_WINDOW"] = FairWindow, ["SHM_FAIR_MAX_FRAME"] = null },
                "--expect-window", FairWindow,
                "--single-stream", singleStream.ToString(),
                "--sizes", sizes);
        }
    }

    internal static string RunScenario(string scenario, Dictionary<string, string?> env, params string[] args)
    {
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
        if (string.IsNullOrEmpty(host) || !File.Exists(host))
        {
            host = Process.GetCurrentProcess().MainModule?.FileName ?? "dotnet";
        }

        var psi = new ProcessStartInfo(host)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("exec");
        psi.ArgumentList.Add(typeof(FlowControlProfileScenarios).Assembly.Location);
        psi.ArgumentList.Add(FlowControlProfileScenarios.ScenarioArg);
        psi.ArgumentList.Add(scenario);
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        // Start from a clean SHM_* environment so an inherited tuning variable
        // cannot change what the scenario measures, then apply the profile.
        foreach (var key in psi.Environment.Keys.Where(k => k.StartsWith("SHM_", StringComparison.Ordinal)).ToList())
        {
            psi.Environment.Remove(key);
        }
        // Except the wake mechanism: the suite runs once per mechanism
        // (SHM_EVENTFD_WAKE=0 for the futex fallback on Linux), and the
        // scenarios must run under the same one.
        if (Environment.GetEnvironmentVariable("SHM_EVENTFD_WAKE") is { } wake && !env.ContainsKey("SHM_EVENTFD_WAKE"))
        {
            psi.Environment["SHM_EVENTFD_WAKE"] = wake;
        }
        foreach (var (key, value) in env)
        {
            if (value is null)
            {
                psi.Environment.Remove(key);
            }
            else
            {
                psi.Environment[key] = value;
            }
        }

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        var exited = process.WaitForExit(TimeSpan.FromMinutes(3));
        if (!exited)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            process.WaitForExit();
        }
        var output = stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
        // The child removes its segments; this catches a killed or crashed child.
        // Not after a "dial" child: it creates none, and several run at once
        // against one server, so this sweep deleted a data segment the server
        // had just accepted for a dialer in another process (the dialer then
        // failed with "Segment ... not found"; seen once in the round-4 gate).
        if (scenario != "dial")
        {
            Segment.TryRemoveSegmentsByPrefix("fcprofile_");
        }
        TestContext.Out.WriteLine(output);

        Assert.That(exited, Is.True, $"Scenario process did not exit within 3 minutes (killed).\n{output}");
        Assert.That(process.ExitCode, Is.EqualTo(FlowControlProfileScenarios.ExitOk),
            $"Scenario '{scenario}' exited with {process.ExitCode}.\n{output}");
        return output;
    }
}
