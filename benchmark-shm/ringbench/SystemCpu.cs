// Machine-wide CPU utilisation over an interval, for the measurement window of
// each repetition. Reported as busy percent of ALL logical CPUs (0-100; 100
// means every logical CPU was busy the whole window), so it includes the
// client, the server, and anything else on the machine.
//
//   Windows  GetSystemTimes: busy = 1 - idle / (kernel + user); kernel time
//            includes idle time.
//   Linux    /proc/stat aggregate "cpu" line: busy = 1 - (idle + iowait) /
//            (user + nice + system + idle + iowait + irq + softirq + steal).

using System.Globalization;
using System.Runtime.InteropServices;

static partial class SystemCpu
{
    public readonly record struct Snapshot(ulong Idle, ulong Total);

    public static Snapshot? Take()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (!GetSystemTimes(out var idle, out var kernel, out var user)) return null;
                return new Snapshot(idle, kernel + user);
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
                    return new Snapshot(idleAll, total);
                }
            }
        }
        catch
        {
            // Reported as null rather than guessed.
        }
        return null;
    }

    /// <summary>Busy percent of all logical CPUs between two snapshots, or null.</summary>
    public static double? BusyPercent(Snapshot? a, Snapshot? b)
    {
        if (a is not { } x || b is not { } y || y.Total <= x.Total) return null;
        double total = y.Total - x.Total;
        double idle = y.Idle - x.Idle;
        return Math.Clamp(100.0 * (1.0 - idle / total), 0, 100);
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out ulong idleTime, out ulong kernelTime, out ulong userTime);
}
