// Host quiescence, host kind and SHM wake read-back for the gRFC G3 matrix.
// The same rules as benchmark-shm/g3_host.py (used by run_g3_matrix.sh and
// run_official_harness.py); keep the two in step. Field names follow the Go
// harness (grfcbench).
//
//   * other_busy_cores per repetition = system_cpu_busy_cores - own cores,
//     own cores = cpu_us_per_op * rps / 1e6 (client + server process CPU);
//     flag "other_load" above 0.5 core.
//   * --matrix-block-info: the blocks[] item run_g3_matrix.sh wrote for this
//     block (3 s idle baseline, anchor cell drift); each repetition carries
//     its block number, baseline_busy_cores and anchor_drift_pct, and flags
//     "anchor_drift" (|drift| > 10 %) and "baseline_wait_timeout".
//   * Wake read-back (Linux, SHM): anon_inode:[eventfd] entries in
//     /proc/<pid>/fd of this (client) process and the server process, against
//     a baseline taken before the cell's connections were opened, and
//     *.fds.sock files of the cell's segment base name in /dev/shm, counted
//     once at the close of each repetition's measurement window (connections
//     still open; the scan stays outside the timed phase). observed =
//     "eventfd" when each process gained >= 2 eventfds per connection and
//     there is >= 1 .fds.sock per connection, else "futex". Windows:
//     "windows-named-event". An eventfd preset FAILS a repetition that
//     observed anything else.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Grpc.Net.SharedMemory;

static class HostProbe
{
    /// <summary>
    /// Largest WriteIdx - ReadIdx over both rings of every connection of the
    /// given handlers, after waiting up to 1 s for in-flight bytes to be
    /// consumed. Traffic has stopped, so a lasting lag means consumed bytes
    /// were never published (finding lifetimes-02). Null if not readable.
    /// </summary>
    public static async Task<long?> RingLagBytesAsync(IReadOnlyList<ShmControlHandler>? handlers)
    {
        if (handlers == null) return null;
        const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        static object? Get(object o, string name) =>
            (object?)o.GetType().GetField(name, F)?.GetValue(o) ?? o.GetType().GetProperty(name, F)?.GetValue(o);
        try
        {
            var rings = new List<ShmRing>();
            foreach (var h in handlers)
            {
                if (Get(h, "_pool") is not { } pool || Get(pool, "_connections") is not System.Collections.IEnumerable list) continue;
                foreach (var pc in list)
                {
                    if (pc == null || Get(pc, "_connection") is not { } conn) continue;
                    if (Get(conn, "TxRing") is ShmRing tx) rings.Add(tx);
                    if (Get(conn, "RxRing") is ShmRing rx) rings.Add(rx);
                }
            }
            long lag = 0;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(1);
            while (true)
            {
                lag = 0;
                foreach (var r in rings)
                {
                    var st = r.GetState();
                    if (!st.Closed) lag = Math.Max(lag, (long)(st.WriteIdx - st.ReadIdx));
                }
                if (lag == 0 || DateTime.UtcNow > deadline) return lag;
                await Task.Delay(20).ConfigureAwait(false);
            }
        }
        catch
        {
            return null;
        }
    }

    public const double OtherBusyCoresThreshold = 0.5;
    public const double AnchorDriftThresholdPct = 10;

    /// <summary>The doc-level quiescence block (Go field names and values).</summary>
    public static Dictionary<string, object?> Quiescence() => new()
    {
        ["other_busy_cores_threshold"] = OtherBusyCoresThreshold,
        ["anchor_drift_threshold_pct"] = AnchorDriftThresholdPct,
        ["anchor_cell"] = "uds/unary/1B/c1/multiplexed",
        ["anchor_arm"] = "equal",
        ["baseline_window_s"] = 3,
        ["max_wait_s"] = 600,
    };

    /// <summary>Same text as g3_host.BASELINE_QUIET_RULE.</summary>
    public const string BaselineQuietRule =
        "quiet when baseline busy cores <= 0.5, steal <= 1.0 % and no benchmark process (RingBench, GrpcClient, " +
        "GrpcAspNetCoreServer, grfcbench, benchmain) is running; re-sampled every 10 s for up to max_wait_s, then " +
        "measured anyway and flagged baseline_wait_timeout";

    public const string ThroughputUnit = "MiB/s (2^20 B), one direction";

    public static string CurrentOs => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : "other";

    /// <summary>WSL, strictly: the WSLInterop binfmt entry or a microsoft-standard-WSL kernel.</summary>
    public static bool IsWsl()
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            if (File.Exists("/proc/sys/fs/binfmt_misc/WSLInterop") || Directory.Exists("/run/WSL")) return true;
            return File.Exists("/proc/version") &&
                   File.ReadAllText("/proc/version").Contains("microsoft-standard-WSL", StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>Go's values: vm-hyperv, vm, wsl2, physical:&lt;model&gt;, unknown.</summary>
    public static string HostKind()
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                if (IsWsl()) return "wsl2";
                var vendor = File.Exists("/sys/class/dmi/id/sys_vendor") ? File.ReadAllText("/sys/class/dmi/id/sys_vendor").Trim() : "";
                if (vendor.Contains("Microsoft", StringComparison.Ordinal)) return "vm-hyperv";
                if (new[] { "VMware", "QEMU", "Xen", "Amazon", "Google" }.Any(v => vendor.Contains(v, StringComparison.Ordinal))) return "vm";
                if (File.Exists("/proc/cpuinfo") && File.ReadLines("/proc/cpuinfo")
                        .Any(l => l.StartsWith("flags", StringComparison.Ordinal) && l.Contains(" hypervisor", StringComparison.Ordinal)))
                    return "vm";
                return "unknown";
            }
            if (OperatingSystem.IsWindows())
            {
                var psi = new ProcessStartInfo("powershell", "-NoProfile -Command \"(Get-CimInstance Win32_ComputerSystem).Model\"")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                };
                using var p = Process.Start(psi);
                if (p == null) return "unknown";
                var read = p.StandardOutput.ReadToEndAsync();
                if (!p.WaitForExit(30_000)) { try { p.Kill(); } catch { } return "unknown"; }
                var model = read.Result.Trim();
                if (new[] { "Virtual", "VMware", "KVM", "Xen" }.Any(v => model.Contains(v, StringComparison.Ordinal))) return "vm";
                if (model.Length > 0) return "physical:" + string.Join(' ', model.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            }
        }
        catch { }
        return "unknown";
    }

    /// <summary>Threads of PID (Linux /proc/&lt;pid&gt;/status), else null.</summary>
    public static int? ThreadCount(int pid)
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            foreach (var line in File.ReadLines($"/proc/{pid}/status"))
                if (line.StartsWith("Threads:", StringComparison.Ordinal))
                    return int.Parse(line.AsSpan(8).Trim(), CultureInfo.InvariantCulture);
        }
        catch { }
        return null;
    }

    /// <summary>anon_inode:[eventfd] entries in /proc/&lt;pid&gt;/fd (Linux), else null.</summary>
    public static int? EventfdCount(int pid)
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            int n = 0;
            foreach (var fd in Directory.EnumerateFileSystemEntries($"/proc/{pid}/fd"))
            {
                try { if (new FileInfo(fd).LinkTarget == "anon_inode:[eventfd]") n++; }
                catch { /* closed while enumerating */ }
            }
            return n;
        }
        catch { return null; }
    }

    /// <summary>*.fds.sock files of SEGMENTBASE in /dev/shm (Linux), else null.</summary>
    public static int? FdsSockCount(string? segmentBase)
    {
        if (!OperatingSystem.IsLinux() || segmentBase == null || !Directory.Exists("/dev/shm")) return null;
        try { return Directory.EnumerateFileSystemEntries("/dev/shm", $"grpc_shm_{segmentBase}*.fds.sock").Count(); }
        catch { return null; }
    }

    /// <summary>Observed SHM wake mechanism from the read-back counts.</summary>
    public static string ObserveWake(string? configured, int connections, int? clientDelta, int? serverDelta, int? fdsSocks)
    {
        if (configured == "windows-named-event") return "windows-named-event";
        if (clientDelta is not { } cd || serverDelta is not { } sd || fdsSocks is not { } fs) return "unknown";
        int conns = Math.Max(1, connections);
        return cd >= 2 * conns && sd >= 2 * conns && fs >= conns ? "eventfd" : "futex";
    }

    /// <summary>Why a repetition with WAKE fails: an eventfd preset that did not observe eventfd.</summary>
    public static string? WakeFailure(Dictionary<string, object?>? wake)
    {
        if (wake == null || (string?)wake["configured"] != "eventfd" || (string?)wake["observed"] == "eventfd") return null;
        return $"wake: configured eventfd, observed {wake["observed"]} (client +{wake.GetValueOrDefault("client_eventfd_fds_delta")}, " +
               $"server +{wake.GetValueOrDefault("server_eventfd_fds_delta")} eventfds, {wake.GetValueOrDefault("fds_sock_files")} .fds.sock, " +
               $"{wake.GetValueOrDefault("connections")} connection(s))";
    }

    // Refused-stream counters, internal to Grpc.Net.SharedMemory: read by
    // reflection, null when the counter does not exist.
    public static long? RefusedStreamRetries() => ReadStatic("Grpc.Net.SharedMemory.ShmControlHandler", "RefusedStreamRetries");
    public static long? RefusedStreamsSent() => ReadStatic("Grpc.Net.SharedMemory.ShmConnection", "RefusedStreamsSent");

    static long? ReadStatic(string typeName, string member)
    {
        try
        {
            var type = typeof(Grpc.Net.SharedMemory.ShmControlHandler).Assembly.GetType(typeName, throwOnError: false);
            if (type == null) return null;
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            var v = type.GetProperty(member, flags)?.GetValue(null) ?? type.GetField(member, flags)?.GetValue(null);
            return v == null ? null : Convert.ToInt64(v, CultureInfo.InvariantCulture);
        }
        catch { return null; }
    }

    /// <summary>other_busy_cores and flags for one repetition.</summary>
    public static (double? Other, List<string> Flags) RepQuiescence(double? systemBusyCores, double? ownCores, BlockInfo? block)
    {
        double? other = systemBusyCores is { } s && ownCores is { } o ? Math.Round(s - o, 3) : null;
        var flags = new List<string>();
        if (other > OtherBusyCoresThreshold) flags.Add("other_load");
        if (block?.AnchorFlagged == true) flags.Add("anchor_drift");
        if (block?.BaselineWaitTimeout == true) flags.Add("baseline_wait_timeout");
        return (other, flags);
    }
}

/// <summary>The blocks[] item run_g3_matrix.sh wrote for this block (g3_host.py block).</summary>
sealed class BlockInfo
{
    public int Block { get; init; }
    public double? BaselineBusyCores { get; init; }
    public bool BaselineWaitTimeout { get; init; }
    public double? AnchorDriftPct { get; init; }
    public bool? AnchorFlagged { get; init; }
    /// <summary>The item as written, for the doc's blocks[].</summary>
    public object? Raw { get; init; }

    public static BlockInfo? Load(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        try
        {
            var text = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(text);
            var r = doc.RootElement;
            static double? D(JsonElement e, string k) =>
                e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;
            static bool? B(JsonElement e, string k) =>
                e.ValueKind == JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
            var anchor = r.TryGetProperty("anchor", out var a) ? a : default;
            return new BlockInfo
            {
                Block = r.GetProperty("block").GetInt32(),
                BaselineBusyCores = D(r, "baseline_busy_cores"),
                BaselineWaitTimeout = B(r, "baseline_wait_timeout") == true,
                AnchorDriftPct = D(anchor, "drift_pct"),
                AnchorFlagged = B(anchor, "flagged"),
                Raw = JsonSerializer.Deserialize<object>(text),
            };
        }
        catch (Exception ex)
        {
            Console.WriteLine($"WARNING: --matrix-block-info {path} unreadable ({ex.Message}); repetitions carry no block");
            return null;
        }
    }
}

/// <summary>
/// What each matrix server process reported on its output: readiness and the
/// REFUSED_STREAM count it has sent (printed at start and on every change).
/// </summary>
static class ServerReports
{
    const string RefusedPrefix = "SHM refused streams sent: ";
    static readonly ConcurrentDictionary<int, long?> s_refusedSent = new();
    static readonly ConcurrentDictionary<int, bool> s_ready = new();

    public static void Observe(int pid, string line)
    {
        if (line.Contains("ready on", StringComparison.Ordinal)) s_ready[pid] = true;
        int i = line.IndexOf(RefusedPrefix, StringComparison.Ordinal);
        if (i >= 0)
        {
            var v = line.AsSpan(i + RefusedPrefix.Length).Trim();
            s_refusedSent[pid] = long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
        }
    }

    public static bool IsReady(int pid) => s_ready.ContainsKey(pid);

    /// <summary>Latest count the server printed, or null (none yet, or n/a).</summary>
    public static long? RefusedSent(int pid) => s_refusedSent.TryGetValue(pid, out var v) ? v : null;

    public static void Forget(int pid)
    {
        s_refusedSent.TryRemove(pid, out _);
        s_ready.TryRemove(pid, out _);
    }
}
