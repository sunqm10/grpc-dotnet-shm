// Machine-wide CPU utilisation over an interval, for the measurement window of
// each repetition. Reported as busy percent of ALL logical CPUs (0-100; 100
// means every logical CPU was busy the whole window), so it includes the
// client, the server, and anything else on the machine.
//
//   Windows  GetSystemTimes: busy = 1 - idle / (kernel + user); kernel time
//            includes idle time. No steal counter (steal_pct null).
//   Linux    /proc/stat aggregate "cpu" line, total = user + nice + system +
//            idle + iowait + irq + softirq + steal:
//            busy = (total - idle - iowait - steal) / total. Hypervisor steal
//            (time given to other guests) is NOT busy; it is reported on its
//            own as steal = steal / total. The same rule as g3_host.py and
//            Go's grfcbench.

using System.Globalization;
using System.Runtime.InteropServices;

static partial class SystemCpu
{
    public readonly record struct Snapshot(ulong Idle, ulong Total, ulong? Steal);

    public static Snapshot? Take()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (!GetSystemTimes(out var idle, out var kernel, out var user)) return null;
                return new Snapshot(idle, kernel + user, null);
            }
            if (OperatingSystem.IsLinux())
            {
                foreach (var line in File.ReadLines("/proc/stat"))
                {
                    if (!line.StartsWith("cpu ", StringComparison.Ordinal)) continue;
                    var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    ulong V(int i) => i < f.Length ? ulong.Parse(f[i], CultureInfo.InvariantCulture) : 0;
                    ulong idleAll = V(4) + V(5);
                    ulong total = V(1) + V(2) + V(3) + V(4) + V(5) + V(6) + V(7) + V(8);
                    return new Snapshot(idleAll, total, V(8));
                }
            }
        }
        catch
        {
            // Reported as null rather than guessed.
        }
        return null;
    }

    /// <summary>Busy percent of all logical CPUs between two snapshots, steal excluded, or null.</summary>
    public static double? BusyPercent(Snapshot? a, Snapshot? b)
    {
        if (a is not { } x || b is not { } y || y.Total <= x.Total) return null;
        double total = y.Total - x.Total;
        double idle = y.Idle - x.Idle;
        double steal = x.Steal is { } s0 && y.Steal is { } s1 && s1 >= s0 ? s1 - s0 : 0;
        return Math.Clamp(100.0 * (total - idle - steal) / total, 0, 100);
    }

    /// <summary>Steal percent of all logical CPU time between two snapshots; null on Windows.</summary>
    public static double? StealPercent(Snapshot? a, Snapshot? b)
    {
        if (a is not { } x || b is not { } y || y.Total <= x.Total) return null;
        if (x.Steal is not { } s0 || y.Steal is not { } s1) return null;
        return Math.Clamp(100.0 * (s1 >= s0 ? s1 - s0 : 0) / (y.Total - x.Total), 0, 100);
    }

    public const string MethodLinux =
        "/proc/stat aggregate over all logical CPUs in the measurement window: total = user+nice+system+idle+" +
        "iowait+irq+softirq+steal; system_cpu_percent = 100*(total-idle-iowait-steal)/total, i.e. hypervisor steal " +
        "is EXCLUDED (reported separately as steal_pct = 100*steal/total); system_cpu_busy_cores = " +
        "system_cpu_percent/100 * logical CPUs";

    public const string MethodWindows =
        "GetSystemTimes, busy percent of all logical CPUs over the measurement window (no steal counter: " +
        "steal_pct is null); system_cpu_busy_cores = system_cpu_percent/100 * logical CPUs";

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out ulong idleTime, out ulong kernelTime, out ulong userTime);
}
