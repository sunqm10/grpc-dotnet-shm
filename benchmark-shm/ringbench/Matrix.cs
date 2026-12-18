// Copyright 2025 The gRPC Authors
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

// ============================================================================
// gRFC G3 benchmark matrix driver ("grfc-g3-bench-v1").
//
// This is the contract-shaped benchmark path, distinct from the legacy
// ringbench unary/streaming/concurrent sweep that lives in RingBench.cs.
// Differences that matter for the gRFC Performance section:
//
//   * TIME-based warmup and measurement (>= 5 s / >= 30 s) instead of the
//     legacy fixed iteration counts, so every cell gets the same steady-state
//     budget regardless of payload size.
//   * Full latency DISTRIBUTION (p50/p90/p99 + mean), not just an average.
//     Samples go into a log-linear histogram (~0.4 % relative precision) so a
//     30 s cell at microsecond latencies costs ~128 KB per worker instead of
//     tens of MB of raw samples.
//   * Concurrency is a first-class axis for BOTH workloads. The legacy path
//     only had concurrency for streaming (`--concurrent`); unary was always
//     serial.
//   * Repetitions with per-metric median aggregation.
//   * Emits the cross-language `grfc-g3-bench-v1` schema so the Go and .NET
//     sides of gRFC G3 can be diffed field-by-field.
//
// Throughput convention: single direction (payload bytes x ops / elapsed).
// `throughput_counts_both_directions` is emitted as false to make that
// explicit. NOTE this differs from the legacy ringbench sweep, which doubles
// the byte count (request + response).
// ============================================================================

using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Grpc.Net.SharedMemory;
using Grpc.Testing;

/// <summary>
/// Log-linear latency histogram (HdrHistogram-style) over nanosecond values.
/// Fixed memory, ~0.4 % relative precision, safe for millions of samples.
/// Not thread-safe by design: each worker owns one and they are merged at the
/// end of a cell, which keeps the hot recording path free of interlocks.
/// </summary>
sealed class LatencyHistogram
{
    const int SubBits = 8;
    const int SubCount = 1 << SubBits;   // 256 linear sub-buckets per octave
    const int SubHalf = SubCount >> 1;   // 128
    const int BucketCount = 40;          // covers up to ~2^47 ns (~39 h)

    readonly long[] _counts = new long[SubCount + BucketCount * SubHalf];
    long _total;
    double _sumNs;
    long _maxNs;

    public long Total => _total;
    public double MeanUs => _total == 0 ? 0 : _sumNs / _total / 1000.0;
    public double MaxUs => _maxNs / 1000.0;

    static int IndexOf(long v)
    {
        if (v < 0) v = 0;
        if (v < SubCount) return (int)v;
        int msb = 63 - BitOperations.LeadingZeroCount((ulong)v);
        int bucketIndex = msb - (SubBits - 1);               // >= 1
        if (bucketIndex >= BucketCount) bucketIndex = BucketCount - 1;
        long subIndex = v >> bucketIndex;                    // in [SubHalf, SubCount)
        if (subIndex >= SubCount) subIndex = SubCount - 1;
        return SubCount + (bucketIndex - 1) * SubHalf + (int)(subIndex - SubHalf);
    }

    static long ValueOf(int idx)
    {
        if (idx < SubCount) return idx;
        int rel = idx - SubCount;
        int bucketIndex = rel / SubHalf + 1;
        long subIndex = rel % SubHalf + SubHalf;
        return subIndex << bucketIndex;
    }

    public void Record(long ns)
    {
        _counts[IndexOf(ns)]++;
        _total++;
        _sumNs += ns;
        if (ns > _maxNs) _maxNs = ns;
    }

    public void MergeFrom(LatencyHistogram other)
    {
        for (int i = 0; i < _counts.Length; i++) _counts[i] += other._counts[i];
        _total += other._total;
        _sumNs += other._sumNs;
        if (other._maxNs > _maxNs) _maxNs = other._maxNs;
    }

    /// <summary>Percentile in microseconds. <paramref name="p"/> in [0,1].</summary>
    public double PercentileUs(double p)
    {
        if (_total == 0) return 0;
        long target = (long)Math.Ceiling(p * _total);
        if (target < 1) target = 1;
        long seen = 0;
        for (int i = 0; i < _counts.Length; i++)
        {
            seen += _counts[i];
            if (seen >= target) return ValueOf(i) / 1000.0;
        }
        return _maxNs / 1000.0;
    }
}

/// <summary>One repetition's worth of measurements for a single matrix cell.</summary>
sealed record CellSample(
    double P50Us,
    double P90Us,
    double P99Us,
    double MeanUs,
    double ThroughputMBps,
    double CpuUsPerOp,
    double RssPeakMb,
    long Ops,
    double? SystemCpuPercent)
{
    /// <summary>Measured window, seconds (rps = Ops / ElapsedS).</summary>
    public double ElapsedS { get; init; }
    public double Rps => ElapsedS > 0 ? Ops / ElapsedS : 0;
    /// <summary>UTC at the start of the measurement window.</summary>
    public string Utc { get; init; } = "";
    public double? StealPercent { get; init; }
    /// <summary>Max thread count sampled in the window (Linux), client and server process.</summary>
    public int? ClientThreads { get; init; }
    public int? ServerThreads { get; init; }
    /// <summary>{configured, observed, ...} for SHM; null for UDS.</summary>
    public Dictionary<string, object?>? Wake { get; init; }
    /// <summary>Over the repetition (warmup + window): REFUSED_STREAM sent by the server, retried by the client.</summary>
    public long? RefusedStreamsSent { get; init; }
    public long? RefusedStreamsReceived { get; init; }
    /// <summary>
    /// SHM: after the window, the largest WriteIdx - ReadIdx left on any ring
    /// of the cell's connections once traffic has stopped (0 = every byte
    /// written was consumed and published; null = not checked).
    /// </summary>
    public long? RingLagBytes { get; init; }
}

/// <summary>
/// What one matrix cell runs: arm, concurrency model, and the SHM settings
/// that depend on them.
/// </summary>
sealed record MatrixCell(string Arm, string Model, int Concurrency, bool ShmSingleStream, ulong ShmRingBytes,
    string ShmProfile = "default")
{
    public const string Multiplexed = "multiplexed";
    public const string ClientsModel = "clients";

    /// <summary>Connections, and client objects, the cell uses.</summary>
    public int Clients => Model == ClientsModel ? Concurrency : 1;

    /// <summary>
    /// Single-stream mode is only valid with one stream per connection
    /// (the gRFC's MaxStreams 1). Several concurrent calls on one connection
    /// in single-stream mode is a non-compliant configuration: refuse it.
    /// </summary>
    public void Validate()
    {
        if (ShmSingleStream && Model == Multiplexed && Concurrency > 1)
            throw new InvalidOperationException(
                $"SHM single-stream mode with {Concurrency} concurrent calls on one connection is not a valid configuration.");
    }
}

sealed class MatrixOptions
{
    public string[] Transports = ["shm", "uds"];
    public string[] Workloads = ["unary", "streaming"];
    public int[] Payloads = [1, 1024, 16384, 65536, 262144, 1048576, 4194304];
    public int[] Concurrency = [1, 10, 100, 1000];
    public double WarmupSeconds = 5;
    public double DurationSeconds = 30;
    public int Repetitions = 3;
    public string OutPath = "results.json";
    public string? CommitOverride;
    /// <summary>
    /// Keep the cells already present in <see cref="OutPath"/> and measure only
    /// what is missing. Lets a multi-hour matrix survive an interruption
    /// without redoing hours of completed work.
    /// </summary>
    public bool Resume;

    /// <summary>"default" or "equal"; see Http2Parity.cs.</summary>
    public string? Arm;

    /// <summary>SHM preset from benchmark-shm/shm_profiles.json (--shm-profile).</summary>
    public string ShmProfileName = "default";
    public ShmProfile? ShmProfile;

    /// <summary>Free text about the host, recorded as host_note (--host-note).</summary>
    public string HostNote = "";

    /// <summary>
    /// The blocks[] item run_g3_matrix.sh wrote for this block (idle baseline
    /// and anchor; --matrix-block-info). Null when run directly.
    /// </summary>
    public string? BlockInfoPath;

    /// <summary>
    /// multiplexed: one client, one connection, N concurrent calls, SHM
    /// single-stream mode off. clients: N clients in this process, each with
    /// its own channel and connection and one call in flight, SHM
    /// single-stream mode on (one stream per connection is its valid use).
    /// </summary>
    public string[] Models = [MatrixCell.Multiplexed, MatrixCell.ClientsModel];

    /// <summary>
    /// SHM ring capacity for the clients model at HighConcurrency and above.
    /// Each connection maps two rings; at the 64 MiB default, 1000 clients
    /// would need 128 GiB of shared memory. Every other cell uses the default.
    /// </summary>
    public ulong ClientsRingBytes = 1024 * 1024;

    /// <summary>At this concurrency and above only small payloads run.</summary>
    public int HighConcurrency = 100;
    public int HighConcurrencyMaxPayload = 65536;

    public const ulong DefaultRingBytes = 64UL * 1024 * 1024;
}

static class MatrixRunner
{
    static readonly double s_tickToNs = 1_000_000_000.0 / Stopwatch.Frequency;

    static long NowTicks() => Stopwatch.GetTimestamp();
    static long TicksToNs(long ticks) => (long)(ticks * s_tickToNs);

    sealed class WorkerState
    {
        public readonly LatencyHistogram Hist = new();
        public long Ops;
    }

    public static async Task RunAsync(MatrixOptions opt, Func<string, MatrixCell, Task<BenchEnv>> startEnv)
    {
        var meta = BuildMetadata(opt);
        var runs = new List<Dictionary<string, object?>>();
        var skipped = new List<string>();

        // --matrix-resume: adopt whatever a previous run already measured.
        // Cells are keyed exactly as the contract identifies them.
        var done = new HashSet<string>(StringComparer.Ordinal);
        var blocks = new List<string>();
        // Round 4: one item per run_g3_matrix.sh block that touched this file
        // (idle baseline and anchor drift), from --matrix-block-info.
        var blockItems = new List<object?>();
        var block = BlockInfo.Load(opt.BlockInfoPath);
        string? wakeConfigured = (opt.ShmProfile ?? ShmProfile.Load(opt.ShmProfileName)).ConfiguredWake;
        if (opt.Resume && File.Exists(opt.OutPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(opt.OutPath));
                var root = doc.RootElement;
                string? prevCommit = root.TryGetProperty("commit", out var c) ? c.GetString() : null;
                // A file is measured on one runtime. If the machine's .NET changed
                // since (an update mid-run), refuse to append to it.
                if (root.TryGetProperty("toolchain", out var tc) && tc.GetString() is { } prevToolchain
                    && prevToolchain != (string?)meta["toolchain"])
                {
                    Console.WriteLine($"Refusing to resume: {opt.OutPath} was measured on '{prevToolchain}', " +
                                      $"this process runs '{meta["toolchain"]}'.");
                    Environment.Exit(3);
                }
                // One file, one SHM preset (files from before presets are "default").
                var prevProfile = root.TryGetProperty("shm_profile", out var sp) && sp.TryGetProperty("name", out var spn)
                    ? spn.GetString() : "default";
                if (prevProfile != opt.ShmProfileName)
                {
                    Console.WriteLine($"Refusing to resume: {opt.OutPath} was measured with SHM profile " +
                                      $"'{prevProfile}', this run uses '{opt.ShmProfileName}'.");
                    Environment.Exit(3);
                }
                // Keep when the file was started; record when each block started.
                if (root.TryGetProperty("started_utc", out var su) && su.GetString() is { } firstStart)
                    meta["started_utc"] = firstStart;
                // Provenance notes added between runs must survive a resume.
                if (root.TryGetProperty("remeasured", out var rm))
                    meta["remeasured"] = JsonSerializer.Deserialize<object>(rm.GetRawText());
                if (root.TryGetProperty("blocks_started_utc", out var bs))
                    blocks.AddRange(bs.EnumerateArray().Select(x => x.GetString()!));
                if (root.TryGetProperty("blocks", out var bi) && bi.ValueKind == JsonValueKind.Array)
                    blockItems.AddRange(bi.EnumerateArray().Select(x => (object?)JsonSerializer.Deserialize<object>(x.GetRawText())));
                if (prevCommit != null && prevCommit != (string?)meta["commit"])
                {
                    Console.WriteLine($"NOTE: resuming a file measured at {prevCommit[..12]}, " +
                                      $"now running {((string?)meta["commit"])![..12]}. " +
                                      "Carried-over cells keep their original commit via measured_at_commit.");
                }
                foreach (var r in root.GetProperty("runs").EnumerateArray())
                {
                    var dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(r.GetRawText())!;
                    // Stamp provenance so a mixed file never misrepresents
                    // which build produced which number.
                    if (prevCommit != null && prevCommit != (string?)meta["commit"] &&
                        !dict.ContainsKey("measured_at_commit"))
                    {
                        dict["measured_at_commit"] = prevCommit;
                    }
                    runs.Add(dict);
                    string model = r.TryGetProperty("concurrency_model", out var cm) && cm.GetString() is { } cms
                        ? cms : MatrixCell.Multiplexed;
                    done.Add($"{r.GetProperty("transport").GetString()}/" +
                             $"{r.GetProperty("workload").GetString()}/" +
                             $"{r.GetProperty("payload_bytes").GetInt32()}B/" +
                             $"c{r.GetProperty("concurrency").GetInt32()}/{model}");
                }
                if (root.TryGetProperty("skipped", out var sk))
                    foreach (var s in sk.EnumerateArray())
                        if (s.GetString() is { } str) skipped.Add(str);
                Console.WriteLine($"Resuming: {done.Count} cell(s) already measured, will be kept.");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Could not resume from {opt.OutPath}: {ex.Message}");
                Console.WriteLine("Refusing to silently start over - fix or remove the file.");
                return;
            }
        }

        blocks.Add(DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        meta["blocks_started_utc"] = blocks;
        if (block != null && !blockItems.Any(b => b is JsonElement e && e.ValueKind == JsonValueKind.Object &&
                                                  e.TryGetProperty("block", out var n) && n.ValueKind == JsonValueKind.Number &&
                                                  n.GetInt32() == block.Block))
            blockItems.Add(block.Raw);
        meta["blocks"] = blockItems;

        // Checkpoint after every cell. A full matrix is hours long, and an
        // interruption (OOM reaper, Ctrl-C, reboot) must not discard everything
        // measured so far. Writing is atomic-ish via a temp file + move so a kill
        // mid-write cannot leave a truncated results.json behind.
        void Checkpoint()
        {
            meta["runs"] = runs;
            if (skipped.Count > 0) meta["skipped"] = skipped;
            meta["complete"] = false;
            WriteResults(meta, opt.OutPath);
        }

        Console.WriteLine($"=== gRFC G3 matrix ({meta["arm"]} arm) ===");
        Console.WriteLine($"commit={meta["commit"]} dirty={meta["dirty"]} os={meta["os"]} cores={meta["cores"]}");
        Console.WriteLine($"warmup={opt.WarmupSeconds}s duration={opt.DurationSeconds}s reps={opt.Repetitions}");
        Console.WriteLine();

        // Cell-major, transport-minor: each cell's SHM and UDS measurements
        // run back to back. Small-message SHM latency was seen to drift by up
        // to 2x across days on one machine while UDS barely moved; measuring
        // every SHM cell before every UDS cell would put the two halves of a
        // ratio more than an hour apart. Adjacent, any drift hits both sides.
        foreach (var model in opt.Models)
        foreach (var workload in opt.Workloads)
        foreach (var payload in opt.Payloads)
        foreach (var conc in opt.Concurrency)
        foreach (var transport in opt.Transports)
        {
            {
                string cellId = $"{transport}/{workload}/{payload}B/c{conc}/{model}";
                if (done.Contains(cellId))
                {
                    Console.WriteLine($"  {cellId}: already measured, skipping");
                    continue;
                }

                // Cells the matrix deliberately does not run, recorded so the
                // gap is explicit rather than silent.
                string? notRun = null;
                if (conc >= opt.HighConcurrency && payload > opt.HighConcurrencyMaxPayload)
                    notRun = $"not in matrix: at concurrency >= {opt.HighConcurrency} only payloads up to " +
                             $"{opt.HighConcurrencyMaxPayload} B run (total run time; scaling shows in small messages)";
                else if (model == MatrixCell.Multiplexed && workload == "streaming"
                         && conc > Http2Parity.MaxConcurrentStreams)
                    notRun = $"not runnable: one connection carries at most {Http2Parity.MaxConcurrentStreams} " +
                             $"concurrent streams on both transports, so {conc} long-lived streaming calls cannot " +
                             "all be open on it (the rest would wait for slots that never free)";
                if (notRun != null)
                {
                    if (!skipped.Any(x => x.StartsWith(cellId + ":", StringComparison.Ordinal)))
                        skipped.Add($"{cellId}: {notRun}");
                    continue;
                }

                var cell = new MatrixCell(
                    opt.Arm!, model, conc,
                    ShmSingleStream: model == MatrixCell.ClientsModel,
                    ShmRingBytes: model == MatrixCell.ClientsModel && conc >= opt.HighConcurrency
                        ? opt.ClientsRingBytes : MatrixOptions.DefaultRingBytes,
                    ShmProfile: opt.ShmProfileName);
                cell.Validate();
                var samples = new List<CellSample>();
                // Every measured repetition (repetitions_detail), including
                // any the wake check rejected (with err).
                var details = new List<Dictionary<string, object?>>();

                // One fresh client/server process pair per cell.
                //
                // Payloads at and above 85 KB land on the Large Object Heap,
                // which Server GC collects only on gen2 and never compacts by
                // default. On a 64 GB machine nothing creates the memory
                // pressure that would force that collection, so a single
                // long-lived process accumulates tens of GB of dead LOH
                // buffers: two full-matrix attempts were OOM killed, the
                // second at 43 GB RSS by the 256 KiB cells. The server runs in
                // its own process, so collecting in the client alone cannot
                // fix it - the pair has to be recycled.
                //
                // This also makes rss_peak_mb a per-cell number instead of the
                // running high-water mark of every cell measured before it.
                ReclaimHeap();
                // Segments of earlier cells: a mapped file cannot be deleted on
                // Windows, so the end-of-cell cleanup can miss a few while
                // handles close. By now they are closed. Unswept, a full matrix
                // leaves tens of GB of segment files behind.
                Segment.TryRemoveSegmentsByPrefix($"bench_shm_{Environment.ProcessId}_");
                BenchEnv? env = null;
                try
                {
                    // Starting a cell can fail transiently (a server not ready
                    // in time while the previous cell's 1000 connections are
                    // still being torn down). Retry once; if it still fails,
                    // record the cell and go on rather than end the run.
                    for (int attempt = 1; env == null; attempt++)
                    {
                        try
                        {
                            env = await startEnv(transport, cell).ConfigureAwait(false);
                        }
                        catch (Exception ex) when (attempt < 2)
                        {
                            Console.WriteLine($"  {cellId}: start failed ({ex.GetType().Name}: {ex.Message}); retrying in 10 s");
                            ReclaimHeap();
                            await Task.Delay(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine($"  {cellId}: start FAILED ({ex.GetType().Name}: {ex.Message})");
                            skipped.Add($"{cellId}: start failed twice: {ex.GetType().Name}: {ex.Message}");
                            break;
                        }
                    }
                    if (env == null)
                    {
                        Checkpoint();
                        continue;
                    }

                    // Streaming opens its streams ONCE for the whole cell.
                    //
                    // Opening a fresh set per repetition made rep2 fail with
                    // "max concurrent streams exceeded" on EVERY shm streaming
                    // c64 cell: closing a stream client-side does not release
                    // the server-side slot synchronously, so 64 new streams
                    // plus 64 still draining exceeded the 100-stream default.
                    // That cost those cells two of their three repetitions.
                    //
                    // Reusing the streams also matches what the workload is
                    // meant to measure - steady-state ping-pong, not stream
                    // establishment. Per-repetition warmup and measurement
                    // windows are unchanged.
                    List<Grpc.Core.AsyncDuplexStreamingCall<SimpleRequest, SimpleResponse>>? calls = null;
                    if (string.Equals(workload, "streaming", StringComparison.Ordinal))
                    {
                        calls = new List<Grpc.Core.AsyncDuplexStreamingCall<SimpleRequest, SimpleResponse>>();
                        for (int i = 0; i < conc; i++) calls.Add(env.Clients[i % env.Clients.Count].StreamingCall());
                    }

                    try
                    {
                    for (int rep = 0; rep < opt.Repetitions; rep++)
                    {
                        // A hung cell must not kill a multi-hour matrix run.
                        // Budget generously (3x nominal + 120 s) so only a
                        // genuine stall trips it. The remaining repetitions of
                        // this cell are abandoned; the finally below disposes
                        // the process pair, so the next cell starts clean
                        // regardless of what the stall left wedged.
                        var budget = TimeSpan.FromSeconds(
                            (opt.WarmupSeconds + opt.DurationSeconds) * 3 + 120);
                        using var cts = new CancellationTokenSource(budget);
                        try
                        {
                            var s = await MeasureCellAsync(
                                env, workload, payload, conc,
                                opt.WarmupSeconds, opt.DurationSeconds, calls, cts.Token,
                                transport == "shm" ? wakeConfigured : null)
                                .ConfigureAwait(false);
                            var err = HostProbe.WakeFailure(s.Wake);
                            var d = RepDetail(s, block, err);
                            details.Add(d);
                            var flags = (List<string>)d["flags"]!;
                            Console.WriteLine(
                                $"  {cellId} rep{rep + 1}: p50={s.P50Us:F2}us p99={s.P99Us:F2}us " +
                                $"{s.ThroughputMBps:F1}MiB/s ops={s.Ops} rps={s.Rps:F0} " +
                                $"cpu={(s.SystemCpuPercent is { } c ? c.ToString("F1", CultureInfo.InvariantCulture) + "%" : "n/a")} " +
                                (s.StealPercent is { } st ? $"steal={st:F1}% " : "") +
                                $"other={d["other_busy_cores"] ?? "n/a"}" +
                                (s.Wake != null ? $" wake={s.Wake["observed"]}" : "") +
                                (flags.Count > 0 ? $" flags={string.Join(',', flags)}" : ""));
                            if (err != null)
                            {
                                // The cell's connections chose their wake when
                                // they were opened; the next repetition would
                                // reuse them. Fail the cell.
                                Console.WriteLine($"  {cellId} rep{rep + 1}: FAILED ({err})");
                                skipped.Add($"{cellId} rep{rep + 1}: {err}");
                                break;
                            }
                            samples.Add(s);
                        }
                        catch (Exception ex)
                        {
                            string why = ex is OperationCanceledException
                                ? $"timed out after {budget.TotalSeconds:F0}s"
                                : ex.GetType().Name + ": " + ex.Message;
                            Console.WriteLine($"  {cellId} rep{rep + 1}: FAILED ({why})");
                            skipped.Add($"{cellId} rep{rep + 1}: {why}");
                            // A timeout may have left the pair wedged: abandon
                            // the cell. Any other failure (an RPC error) is
                            // recorded and the next repetition runs. Streaming
                            // cells reuse their streams, which a failure kills.
                            if (ex is OperationCanceledException || calls != null)
                                break;
                        }
                    }
                    }
                    finally
                    {
                        if (calls != null)
                        {
                            foreach (var c in calls)
                            {
                                try { await c.RequestStream.CompleteAsync().ConfigureAwait(false); }
                                catch { /* best effort */ }
                                try { c.Dispose(); }
                                catch { /* best effort */ }
                            }
                        }
                    }
                }
                finally
                {
                    if (env != null)
                    {
                        try { await env.DisposeAsync().ConfigureAwait(false); }
                        catch (Exception ex) { Console.WriteLine($"  env dispose failed: {ex.Message}"); }
                    }
                }

                if (samples.Count > 0)
                    runs.Add(BuildRun(workload, transport, payload, cell, opt, samples, env?.Connect, details,
                        transport == "shm" ? wakeConfigured : null));
                Checkpoint();
            }
        }

        ReclaimHeap();
        Segment.TryRemoveSegmentsByPrefix($"bench_shm_{Environment.ProcessId}_");
        meta["runs"] = runs;
        if (skipped.Count > 0) meta["skipped"] = skipped;
        meta["complete"] = true;
        WriteResults(meta, opt.OutPath);

        Console.WriteLine();
        Console.WriteLine($"Wrote {runs.Count} cells to {Path.GetFullPath(opt.OutPath)}");
        if (skipped.Count > 0)
            Console.WriteLine($"{skipped.Count} cell-repetition(s) failed; see \"skipped\" in results.json");
    }

    /// <summary>
    /// Forces a blocking, compacting gen2 collection and returns the freed
    /// pages to the OS. Called only between cells, never inside a measured
    /// window, so it cannot flatter or penalise any transport.
    /// </summary>
    static void ReclaimHeap()
    {
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
            System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    static void WriteResults(Dictionary<string, object?> meta, string outPath)
    {
        var full = Path.GetFullPath(outPath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true });
        var tmp = full + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, full, overwrite: true);
    }

    // ------------------------------------------------------------------
    // Cell measurement
    // ------------------------------------------------------------------

    /// <param name="calls">
    /// For the streaming workload, the streams to measure on. They are owned by
    /// the caller and span every repetition of the cell - see the note at the
    /// call site about server-side stream slots not being released
    /// synchronously. Null for unary.
    /// </param>
    static async Task<CellSample> MeasureCellAsync(
        BenchEnv env, string workload, int payloadBytes, int concurrency,
        double warmupS, double durationS,
        List<Grpc.Core.AsyncDuplexStreamingCall<SimpleRequest, SimpleResponse>>? calls,
        CancellationToken ct, string? wakeConfigured)
    {
        var req = new SimpleRequest
        {
            ResponseSize = payloadBytes,
            Payload = MatrixPayload.Make(payloadBytes),
        };

        bool unary = string.Equals(workload, "unary", StringComparison.Ordinal);
        if (!unary && !string.Equals(workload, "streaming", StringComparison.Ordinal))
            throw new ArgumentException($"Unknown workload '{workload}'", nameof(workload));
        if (!unary)
            ArgumentNullException.ThrowIfNull(calls);

        bool shm = env.Transport == "shm";
        int? serverPid = ServerPid(env.ServerProcess);
        // Refused streams over the repetition (warmup + window).
        long? retriesBefore = shm ? HostProbe.RefusedStreamRetries() : null;
        long? sentBefore = shm && serverPid is { } sp0 ? ServerReports.RefusedSent(sp0) : null;

        var rss = new RssSampler(env.ServerProcess);

        // Warmup: same shape as the measured phase, nothing recorded. The
        // caller owns the streaming calls and keeps them open across every
        // repetition; this method must not close them.
        if (unary)
            await RunUnaryPhaseAsync(env.Clients, req, concurrency, warmupS, record: false, ct).ConfigureAwait(false);
        else
            await RunStreamingPhaseAsync(calls!, req, warmupS, record: false, ct).ConfigureAwait(false);

        string utc = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        double cpuBefore = CaptureCpuUs(env.ServerProcess);
        var sysBefore = SystemCpu.Take();
        rss.Start();
        var sw = Stopwatch.StartNew();
        var states = unary
            ? await RunUnaryPhaseAsync(env.Clients, req, concurrency, durationS, record: true, ct).ConfigureAwait(false)
            : await RunStreamingPhaseAsync(calls!, req, durationS, record: true, ct).ConfigureAwait(false);
        sw.Stop();
        rss.Stop();
        var sysAfter = SystemCpu.Take();
        double cpuAfter = CaptureCpuUs(env.ServerProcess);

        // Wake read-back at the close of the window: the connections are
        // still open, and the /proc scan stays out of the timed phase.
        Dictionary<string, object?>? wake = null;
        if (shm)
        {
            if (wakeConfigured is "eventfd" or "futex")
            {
                int? clientNow = HostProbe.EventfdCount(Environment.ProcessId);
                int? serverNow = serverPid is { } sp ? HostProbe.EventfdCount(sp) : null;
                int? cd = clientNow - env.ClientEventfdBase;
                int? sd = serverNow - env.ServerEventfdBase;
                int? socks = HostProbe.FdsSockCount(env.ShmSegmentBase);
                wake = new Dictionary<string, object?>
                {
                    ["configured"] = wakeConfigured,
                    ["observed"] = HostProbe.ObserveWake(wakeConfigured, env.Clients.Count, cd, sd, socks),
                    ["client_eventfd_fds_delta"] = cd,
                    ["server_eventfd_fds_delta"] = sd,
                    ["fds_sock_files"] = socks,
                    ["connections"] = env.Clients.Count,
                    ["method"] = "eventfd fds in /proc/<pid>/fd against a baseline before the cell's connections, " +
                                 "and .fds.sock files in /dev/shm, counted at the close of the window",
                };
            }
            else
            {
                wake = new Dictionary<string, object?> { ["configured"] = wakeConfigured, ["observed"] = wakeConfigured };
            }
        }

        long? retries = null, sent = null;
        if (shm)
        {
            retries = HostProbe.RefusedStreamRetries() - retriesBefore;
            // The server prints its count every 250 ms when it changes.
            await Task.Delay(300, CancellationToken.None).ConfigureAwait(false);
            sent = serverPid is { } sp1 ? ServerReports.RefusedSent(sp1) - sentBefore : null;
        }

        return Summarize(states, sw.Elapsed, payloadBytes, cpuAfter - cpuBefore, rss.PeakMb,
            SystemCpu.BusyPercent(sysBefore, sysAfter)) with
        {
            ElapsedS = sw.Elapsed.TotalSeconds,
            Utc = utc,
            StealPercent = SystemCpu.StealPercent(sysBefore, sysAfter),
            ClientThreads = rss.MaxClientThreads,
            ServerThreads = rss.MaxServerThreads,
            Wake = wake,
            RefusedStreamsSent = sent,
            RefusedStreamsReceived = retries,
            RingLagBytes = shm ? await HostProbe.RingLagBytesAsync(env.ShmHandlers).ConfigureAwait(false) : null,
        };
    }

    static int? ServerPid(Process? p)
    {
        try { return p is { HasExited: false } ? p.Id : null; }
        catch { return null; }
    }

    /// <param name="clients">
    /// Worker i calls on clients[i % count]: one shared client in the
    /// multiplexed model, a client of its own in the clients model.
    /// </param>
    static async Task<WorkerState[]> RunUnaryPhaseAsync(
        IReadOnlyList<BenchmarkService.BenchmarkServiceClient> clients, SimpleRequest req,
        int concurrency, double seconds, bool record, CancellationToken ct)
    {
        var states = new WorkerState[concurrency];
        for (int i = 0; i < concurrency; i++) states[i] = new WorkerState();
        long deadline = NowTicks() + (long)(seconds * Stopwatch.Frequency);

        var tasks = new Task[concurrency];
        for (int i = 0; i < concurrency; i++)
        {
            var st = states[i];
            var client = clients[i % clients.Count];
            tasks[i] = Task.Run(async () =>
            {
                while (NowTicks() < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    long t0 = NowTicks();
                    // The token has to reach the call itself. Awaiting a
                    // token-less ResponseAsync is not interruptible, so a call
                    // that never completes used to hang the worker forever and
                    // the cell budget never fired - one such hang stalled a
                    // full matrix run for half an hour before it was noticed.
                    if (H2Diag.Enabled) Interlocked.Increment(ref H2Diag.ClientStarted);
                    using var call = client.UnaryCallAsync(req, cancellationToken: ct);
                    await call.ResponseAsync.WaitAsync(ct).ConfigureAwait(false);
                    if (H2Diag.Enabled) Interlocked.Increment(ref H2Diag.ClientCompleted);
                    long t1 = NowTicks();
                    if (record) st.Hist.Record(TicksToNs(t1 - t0));
                    st.Ops++;
                }
            }, ct);
        }
        // Belt and braces: even if some worker still manages to block
        // uninterruptibly, the phase gives up when the cell budget expires
        // instead of stalling the whole matrix. The abandoned workers die with
        // the channel when the caller disposes the per-cell process pair.
        await Task.WhenAll(tasks).WaitAsync(ct).ConfigureAwait(false);
        return states;
    }

    static async Task<WorkerState[]> RunStreamingPhaseAsync(
        List<Grpc.Core.AsyncDuplexStreamingCall<SimpleRequest, SimpleResponse>> calls,
        SimpleRequest req, double seconds, bool record, CancellationToken ct)
    {
        int concurrency = calls.Count;
        var states = new WorkerState[concurrency];
        for (int i = 0; i < concurrency; i++) states[i] = new WorkerState();
        long deadline = NowTicks() + (long)(seconds * Stopwatch.Frequency);

        var tasks = new Task[concurrency];
        for (int i = 0; i < concurrency; i++)
        {
            var st = states[i];
            var call = calls[i];
            tasks[i] = Task.Run(async () =>
            {
                while (NowTicks() < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    long t0 = NowTicks();
                    // WriteAsync has no token overload here, so WaitAsync is
                    // what makes the write interruptible; MoveNext takes ct.
                    await call.RequestStream.WriteAsync(req).WaitAsync(ct).ConfigureAwait(false);
                    if (!await call.ResponseStream.MoveNext(ct).ConfigureAwait(false))
                        throw new InvalidOperationException("stream ended early");
                    long t1 = NowTicks();
                    if (record) st.Hist.Record(TicksToNs(t1 - t0));
                    st.Ops++;
                }
            }, ct);
        }
        // Belt and braces: even if some worker still manages to block
        // uninterruptibly, the phase gives up when the cell budget expires
        // instead of stalling the whole matrix. The abandoned workers die with
        // the channel when the caller disposes the per-cell process pair.
        await Task.WhenAll(tasks).WaitAsync(ct).ConfigureAwait(false);
        return states;
    }

    static CellSample Summarize(
        WorkerState[] states, TimeSpan elapsed, int payloadBytes,
        double cpuDeltaUs, double rssPeakMb, double? systemCpuPercent)
    {
        var merged = new LatencyHistogram();
        long ops = 0;
        foreach (var st in states)
        {
            merged.MergeFrom(st.Hist);
            ops += st.Ops;
        }

        double secs = elapsed.TotalSeconds;
        // Single direction: payload bytes per completed op. See the file
        // header note on throughput_counts_both_directions.
        double mbps = secs > 0 ? (double)ops * payloadBytes / (1024.0 * 1024.0) / secs : 0;
        double cpuPerOp = ops > 0 ? cpuDeltaUs / ops : 0;

        return new CellSample(
            merged.PercentileUs(0.50),
            merged.PercentileUs(0.90),
            merged.PercentileUs(0.99),
            merged.MeanUs,
            mbps,
            cpuPerOp,
            rssPeakMb,
            ops,
            systemCpuPercent);
    }

    // ------------------------------------------------------------------
    // Aggregation + JSON
    // ------------------------------------------------------------------

    static double Median(IEnumerable<double> values)
    {
        var a = values.ToArray();
        Array.Sort(a);
        if (a.Length == 0) return 0;
        return a.Length % 2 == 1
            ? a[a.Length / 2]
            : (a[a.Length / 2 - 1] + a[a.Length / 2]) / 2.0;
    }

    /// <summary>One repetitions_detail item (Go field names).</summary>
    static Dictionary<string, object?> RepDetail(CellSample s, BlockInfo? block, string? err)
    {
        double? busy = s.SystemCpuPercent is { } p ? Round3(p / 100.0 * Environment.ProcessorCount) : null;
        // The benchmark's own cores: client + server process CPU over the window.
        double own = s.CpuUsPerOp * s.Rps / 1e6;
        var (other, flags) = HostProbe.RepQuiescence(busy, own, block);
        var d = new Dictionary<string, object?>
        {
            ["p50_us"] = Round3(s.P50Us),
            ["p99_us"] = Round3(s.P99Us),
            ["rps"] = Round3(s.Rps),
            ["utc"] = s.Utc,
            ["block"] = block?.Block,
            ["cpu_us_per_op"] = Round3(s.CpuUsPerOp),
            ["system_cpu_percent"] = s.SystemCpuPercent is { } c ? Round3(c) : null,
            ["system_cpu_busy_cores"] = busy,
            ["steal_pct"] = s.StealPercent is { } st ? Round3(st) : null,
            ["baseline_busy_cores"] = block?.BaselineBusyCores,
            ["other_busy_cores"] = other,
            ["anchor_drift_pct"] = block?.AnchorDriftPct,
            ["flags"] = flags,
            ["client_threads"] = s.ClientThreads,
            ["server_threads"] = s.ServerThreads,
            ["wake"] = s.Wake,
            ["refused_streams_sent"] = s.RefusedStreamsSent,
            ["refused_streams_received"] = s.RefusedStreamsReceived,
            ["ring_lag_bytes"] = s.RingLagBytes,
        };
        // A ring whose read index stays behind its write index after the
        // traffic stopped lost consumed bytes (lifetimes-02 class): flag it.
        if (s.RingLagBytes is > 0) flags.Add("ring_lag");
        if (err != null) d["err"] = err;
        return d;
    }

    static double? MedianOf(IEnumerable<Dictionary<string, object?>> reps, string key)
    {
        var xs = reps.Select(r => r[key]).Where(v => v != null).Select(v => Convert.ToDouble(v, CultureInfo.InvariantCulture)).ToList();
        return xs.Count > 0 ? Round3(Median(xs)) : null;
    }

    static long? MaxOf(IEnumerable<Dictionary<string, object?>> reps, string key)
    {
        var xs = reps.Select(r => r[key]).Where(v => v != null).Select(v => Convert.ToInt64(v, CultureInfo.InvariantCulture)).ToList();
        return xs.Count > 0 ? xs.Max() : null;
    }

    static Dictionary<string, object?> BuildRun(
        string workload, string transport, int payload, MatrixCell cell,
        MatrixOptions opt, List<CellSample> samples, Dictionary<string, object?>? connect,
        List<Dictionary<string, object?>> details, string? wakeConfigured)
    {
        var h2 = Http2Parity.Describe(transport, cell.Arm, cell.ShmRingBytes);
        var c2s = (Dictionary<string, object?>)h2["client_to_server"]!;
        var cpu = samples.Where(s => s.SystemCpuPercent.HasValue).Select(s => s.SystemCpuPercent!.Value).ToList();
        double? sysCpu = cpu.Count > 0 ? Round3(Median(cpu)) : null;
        bool shm = transport == "shm";
        // Medians and flags over the repetitions kept (not those the wake check rejected).
        var kept = details.Where(d => !d.ContainsKey("err")).ToList();
        var observed = kept.Select(d => d["wake"] as Dictionary<string, object?>).Where(w => w != null)
            .Select(w => (string?)w!["observed"]).Distinct().ToList();
        return new Dictionary<string, object?>
        {
            ["workload"] = workload,
            ["transport"] = transport,
            ["payload_bytes"] = payload,
            ["concurrency"] = cell.Concurrency,
            ["arm"] = cell.Arm,
            ["concurrency_model"] = cell.Model,
            ["connections"] = cell.Clients,
            ["shm_single_stream"] = shm ? cell.ShmSingleStream : null,
            ["warmup_s"] = opt.WarmupSeconds,
            ["duration_s"] = opt.DurationSeconds,
            ["repetitions"] = samples.Count,
            ["latency_us"] = new Dictionary<string, object?>
            {
                ["p50"] = Round3(Median(samples.Select(s => s.P50Us))),
                ["p90"] = Round3(Median(samples.Select(s => s.P90Us))),
                ["p99"] = Round3(Median(samples.Select(s => s.P99Us))),
                ["mean"] = Round3(Median(samples.Select(s => s.MeanUs))),
            },
            ["throughput_mb_per_s"] = Round3(Median(samples.Select(s => s.ThroughputMBps))),
            ["throughput_counts_both_directions"] = false,
            // Calls per second (streaming: round-trip messages per second),
            // median over repetitions of ops / measured seconds.
            ["rps"] = Round3(Median(samples.Select(s => s.Rps))),
            ["cpu_us_per_op"] = Round3(Median(samples.Select(s => s.CpuUsPerOp))),
            // Machine-wide: busy percent of all logical CPUs during the
            // measurement window (median over repetitions).
            ["system_cpu_percent"] = sysCpu,
            ["system_cpu_busy_cores"] = sysCpu is { } p ? Round3(p / 100.0 * Environment.ProcessorCount) : null,
            ["rss_peak_mb"] = Round3(Median(samples.Select(s => s.RssPeakMb))),
            ["ring_bytes"] = shm ? (long)cell.ShmRingBytes : null,
            // Contract fields, request direction; both directions are in http2.
            ["stream_window_bytes"] = c2s["stream_window"],
            ["max_frame_bytes"] = c2s["max_frame"],
            ["http2"] = h2,
            ["ops_total"] = samples.Sum(s => s.Ops),
            // Opening the cell's connections, all at once; not in latency_us.
            ["connect"] = connect,
            // Round 4: host quiescence, wake read-back, refused streams (Go names).
            ["steal_pct"] = MedianOf(kept, "steal_pct"),
            ["baseline_busy_cores"] = MedianOf(kept, "baseline_busy_cores"),
            ["other_busy_cores"] = MedianOf(kept, "other_busy_cores"),
            ["host_flags"] = kept.SelectMany(d => (List<string>)d["flags"]!).Distinct().OrderBy(f => f, StringComparer.Ordinal).ToList(),
            ["host_flagged_reps"] = kept.Count(d => ((List<string>)d["flags"]!).Count > 0),
            ["client_threads"] = MedianOf(kept, "client_threads"),
            ["server_threads"] = MedianOf(kept, "server_threads"),
            ["refused_streams_sent"] = MaxOf(kept, "refused_streams_sent"),
            ["refused_streams_received"] = MaxOf(kept, "refused_streams_received"),
            ["wake"] = shm
                ? new Dictionary<string, object?>
                {
                    ["configured"] = wakeConfigured,
                    ["observed"] = observed.Count == 1 ? observed[0] : observed.Count == 0 ? null : "mixed",
                }
                : null,
            ["repetitions_detail"] = details,
        };
    }

    static double Round3(double v) => Math.Round(v, 3);

    static Dictionary<string, object?> BuildMetadata(MatrixOptions opt)
    {
        var (commit, dirty) = ResolveCommit(opt);
        return new Dictionary<string, object?>
        {
            ["schema"] = "grfc-g3-bench-v1",
            ["lang"] = "dotnet",
            ["commit"] = commit,
            ["dirty"] = dirty,
            ["toolchain"] = $".NET {Environment.Version} / {RuntimeInformation.FrameworkDescription}",
            ["os"] = OsLabel(),
            ["arch"] = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant() switch
            {
                "x64" => "amd64",
                "arm64" => "arm64",
                var other => other,
            },
            ["cpu"] = CpuName(),
            ["cores"] = PhysicalCores(),
            ["threads"] = Environment.ProcessorCount,
            ["host_kind"] = HostProbe.HostKind(),
            ["host_note"] = opt.HostNote,
            ["arm"] = opt.Arm,
            ["process_model"] = "separate",
            ["concurrency_models"] = new Dictionary<string, object?>
            {
                ["multiplexed"] = "one client, one connection, N concurrent calls; SHM single-stream mode off; " +
                                  "above 100 calls the excess queue for stream slots on both transports",
                ["clients"] = "N clients in one client process, each with its own channel and connection and one " +
                              "call in flight; SHM single-stream mode on",
            },
            ["clients_ring_bytes_at_high_concurrency"] = (long)opt.ClientsRingBytes,
            ["high_concurrency_rule"] = $"concurrency >= {opt.HighConcurrency} runs payloads up to {opt.HighConcurrencyMaxPayload} B only",
            ["shm_profile"] = (opt.ShmProfile ?? ShmProfile.Load(opt.ShmProfileName)).ToJson(),
            ["spin"] = SpinState((opt.ShmProfile ?? ShmProfile.Load(opt.ShmProfileName)).ConfiguredWake),
            ["system_cpu_method"] = OperatingSystem.IsWindows() ? SystemCpu.MethodWindows : SystemCpu.MethodLinux,
            ["own_cores_method"] = "cpu_us_per_op * rps / 1e6: client (this process) + server process CPU " +
                                   "(Process.TotalProcessorTime) over the window; other_busy_cores = " +
                                   "system_cpu_busy_cores - own cores",
            ["throughput_unit"] = HostProbe.ThroughputUnit,
            ["quiescence"] = HostProbe.Quiescence(),
            ["baseline_quiet_rule"] = HostProbe.BaselineQuietRule,
            // When the run started. Small-message SHM latency drifted by up to
            // 2x between measurement days on the same machine while UDS barely
            // moved, so cells measured on different days must not be mixed.
            ["started_utc"] = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
        };
    }

    /// <summary>
    /// Spin and yield behaviour in effect. The run refuses to start unless the
    /// SHM_* variables are exactly those of its preset (shm_profile).
    /// </summary>
    static Dictionary<string, object?> SpinState(string? wakeConfigured) => new()
    {
        ["SHM_WRITER_SPIN_ITERATIONS"] = Environment.GetEnvironmentVariable("SHM_WRITER_SPIN_ITERATIONS"),
        ["SHM_WIN_ALLOW_SPIN"] = Environment.GetEnvironmentVariable("SHM_WIN_ALLOW_SPIN"),
        ["SHM_EVENTFD_WAKE"] = Environment.GetEnvironmentVariable("SHM_EVENTFD_WAKE"),
        ["SHM_FUTEX_SPIN_ITERATIONS"] = Environment.GetEnvironmentVariable("SHM_FUTEX_SPIN_ITERATIONS"),
        // The preset's configured wake (Go: spin.wake_mechanism); what each
        // repetition actually observed is in runs[].wake.
        ["wake_mechanism"] = wakeConfigured,
        ["writer_loop_spin_iterations"] = ShmConstants.WriterLoopSpinIterations,
        ["ring_wait_adaptive_spin"] = RingSpinState(),
        ["single_stream_idle_yield"] = "one Thread.Yield per writer idle->block transition, only on single-stream connections (clients model)",
        ["mres_default_spin"] = ".NET ManualResetEventSlim default SpinCount (35) on writer/flow-control waits; no switch",
        ["receive_striper_task_wait"] = "off by default (no stripe threads; SHM_RECEIVE_STRIPER=1 enables them): stripe " +
                                        "threads block in Task.GetAwaiter().GetResult() on WaitToReadAsync().AsTask(); " +
                                        ".NET's blocking Task wait spins briefly (SpinWait) before it parks",
        ["deferred_frame_wait"] = "blocks until a window update, refund, cancel or stream removal (no busy wait)",
        ["notes"] = SpinNotes,
    };

    /// <summary>Same text as run_official_harness.py SPIN_NOTES.</summary>
    const string SpinNotes =
        "ring pre-wait spin: futex wait only, SHM_FUTEX_SPIN_ITERATIONS (unset/0 off; spin preset 'adaptive' = " +
        "2000-10000 Thread.SpinWait(1) iterations, starting at 3000, never below 2000); eventfd and Windows named " +
        "events never spin (Windows only with SHM_WIN_ALLOW_SPIN=1). Writer loop: SHM_WRITER_SPIN_ITERATIONS (0) " +
        "plus one Thread.Yield per idle->block transition on single-stream connections. ManualResetEventSlim " +
        "default SpinCount (35) on writer and flow-control waits. ReceiveStriper: off by default (SHM_RECEIVE_STRIPER=1 " +
        "enables it); when on, each stripe thread blocks in Task.GetAwaiter().GetResult() on WaitToReadAsync().AsTask(), " +
        "and .NET's blocking Task wait spins briefly (SpinWait) before it parks. Shutdown/connect-only spins and polls are listed in " +
        "ENVIRONMENT_VARIABLES.md.";

    static string RingSpinState()
    {
        // Linux default is eventfd since round 4; SHM_EVENTFD_WAKE=0 selects futex.
        var eventfd = Environment.GetEnvironmentVariable("SHM_EVENTFD_WAKE") != "0";
        if (OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("SHM_WIN_ALLOW_SPIN") != "1")
            return "off (Windows default; SHM_WIN_ALLOW_SPIN unset)";
        if (OperatingSystem.IsLinux() && eventfd)
            return "off (eventfd wake path never spins)";
        return ShmConstants.RingSpinIterationsOverride switch
        {
            0 => "off (Linux default; SHM_FUTEX_SPIN_ITERATIONS unset or 0)",
            > 0 and var n => $"ON: fixed {n} iterations before blocking (SHM_FUTEX_SPIN_ITERATIONS={n})",
            _ => "ON: futex path spins 2000-10000 iterations (adaptive) before blocking (SHM_FUTEX_SPIN_ITERATIONS=adaptive)",
        };
    }

    static (string Commit, bool Dirty) ResolveCommit(MatrixOptions opt)
    {
        if (!string.IsNullOrWhiteSpace(opt.CommitOverride))
            return (opt.CommitOverride!, false);

        string sha = Git("rev-parse HEAD").Trim();
        string status = Git("status --porcelain --untracked-files=no").Trim();
        return (sha.Length == 40 ? sha : "unknown", status.Length > 0);
    }

    static string Git(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("git", args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            using var p = Process.Start(psi);
            if (p == null) return "";
            string o = p.StandardOutput.ReadToEnd();
            p.WaitForExit(10_000);
            return o;
        }
        catch { return ""; }
    }

    static string OsLabel()
    {
        if (OperatingSystem.IsWindows()) return "windows";
        if (OperatingSystem.IsLinux())
        {
            // WSL2 is not a native Linux host and must not be silently
            // compared against one; label it so the gRFC table can caveat it.
            // Strict detection (WSLInterop or a microsoft-standard-WSL kernel),
            // so an Azure kernel banner is not mistaken for WSL.
            return HostProbe.IsWsl() ? "linux-wsl2" : "linux";
        }
        return RuntimeInformation.OSDescription;
    }

    static string CpuName()
    {
        try
        {
            if (OperatingSystem.IsLinux() && File.Exists("/proc/cpuinfo"))
                foreach (var line in File.ReadLines("/proc/cpuinfo"))
                    if (line.StartsWith("model name", StringComparison.Ordinal))
                        return line.Split(':', 2)[1].Trim();
        }
        catch { }
        return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "unknown";
    }

    static int PhysicalCores()
    {
        try
        {
            if (OperatingSystem.IsLinux() && File.Exists("/proc/cpuinfo"))
            {
                var ids = new HashSet<string>(StringComparer.Ordinal);
                string phys = "", core = "";
                foreach (var line in File.ReadLines("/proc/cpuinfo"))
                {
                    if (line.StartsWith("physical id", StringComparison.Ordinal))
                        phys = line.Split(':', 2)[1].Trim();
                    else if (line.StartsWith("core id", StringComparison.Ordinal))
                        core = line.Split(':', 2)[1].Trim();
                    else if (line.Length == 0 && core.Length > 0)
                    { ids.Add(phys + "/" + core); phys = ""; core = ""; }
                }
                if (ids.Count > 0) return ids.Count;
            }
        }
        catch { }
        // Fall back to the logical count; `threads` carries the same number
        // and the consumer can tell they were not distinguished.
        return Environment.ProcessorCount;
    }

    static double CaptureCpuUs(Process? serverProcess)
    {
        double us = Process.GetCurrentProcess().TotalProcessorTime.TotalMicroseconds;
        if (serverProcess != null && !serverProcess.HasExited)
        {
            try
            {
                serverProcess.Refresh();
                us += serverProcess.TotalProcessorTime.TotalMicroseconds;
            }
            catch { /* raced with exit */ }
        }
        return us;
    }

    /// <summary>
    /// Samples client+server resident set during a cell. Process.PeakWorkingSet64
    /// is a process-lifetime peak, which would leak the largest earlier cell into
    /// every later one, so we poll instead.
    /// </summary>
    sealed class RssSampler
    {
        readonly Process? _server;
        readonly Process _self = Process.GetCurrentProcess();
        CancellationTokenSource? _cts;
        Task? _loop;
        long _peakBytes;

        int? _serverPid;
        int? _maxClientThreads;
        int? _maxServerThreads;

        public RssSampler(Process? server)
        {
            _server = server;
            try { _serverPid = server is { HasExited: false } ? server.Id : null; }
            catch { _serverPid = null; }
        }

        public double PeakMb => _peakBytes / (1024.0 * 1024.0);

        /// <summary>Largest thread count sampled (Linux /proc/&lt;pid&gt;/status), else null.</summary>
        public int? MaxClientThreads => _maxClientThreads;
        public int? MaxServerThreads => _maxServerThreads;

        public void Start()
        {
            _peakBytes = 0;
            _maxClientThreads = _maxServerThreads = null;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _loop = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    Sample();
                    try { await Task.Delay(250, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
                Sample();
            }, CancellationToken.None);
        }

        void Sample()
        {
            try
            {
                _self.Refresh();
                long total = _self.WorkingSet64;
                if (_server != null && !_server.HasExited)
                {
                    _server.Refresh();
                    total += _server.WorkingSet64;
                }
                if (total > _peakBytes) _peakBytes = total;
            }
            catch { /* best effort */ }
            // Threads per process (Linux only; one small file each).
            if (HostProbe.ThreadCount(Environment.ProcessId) is { } ct && !(ct <= _maxClientThreads))
                _maxClientThreads = ct;
            if (_serverPid is { } sp && HostProbe.ThreadCount(sp) is { } st && !(st <= _maxServerThreads))
                _maxServerThreads = st;
        }

        public void Stop()
        {
            try
            {
                _cts?.Cancel();
                _loop?.Wait(2000);
            }
            catch { /* best effort */ }
            finally
            {
                _cts?.Dispose();
                _cts = null;
            }
        }
    }
}

/// <summary>Payload cache for the matrix path (one buffer per distinct size).</summary>
static class MatrixPayload
{
    static readonly Dictionary<int, Payload> s_cache = [];
    static readonly object s_lock = new();

    public static Payload Make(int size)
    {
        if (size <= 0) return new Payload();
        lock (s_lock)
        {
            if (s_cache.TryGetValue(size, out var p)) return p;
            p = new Payload { Body = Google.Protobuf.UnsafeByteOperations.UnsafeWrap(new byte[size]) };
            s_cache[size] = p;
            return p;
        }
    }
}
