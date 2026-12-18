// SHM transport presets for the gRFC G3 matrix (benchmark-shm/shm_profiles.json).
// A preset is the exact set of SHM_* variables a run may have; any other
// SHM_* variable, or a preset variable with another value, is refused.

using System.Text.Json;

sealed record ShmProfile(
    string Name,
    IReadOnlyDictionary<string, string> Env,
    bool InShmH2Profile,
    string Description,
    IReadOnlyList<string>? Os,
    IReadOnlyDictionary<string, string> WakeMechanism)
{
    public const string FileName = "shm_profiles.json";

    /// <summary>Loads <paramref name="name"/> from shm_profiles.json; exits on an unknown name.</summary>
    public static ShmProfile Load(string name)
    {
        var path = FindFile();
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        if (!doc.RootElement.TryGetProperty(name, out var p) || name.StartsWith('_'))
        {
            var known = doc.RootElement.EnumerateObject().Select(o => o.Name).Where(n => !n.StartsWith('_'));
            Console.Error.WriteLine($"Unknown SHM profile '{name}' (known: {string.Join(", ", known)}).");
            Environment.Exit(2);
        }
        var env = p.GetProperty("env").EnumerateObject().ToDictionary(e => e.Name, e => e.Value.GetString()!);
        var os = p.TryGetProperty("os", out var o) ? o.EnumerateArray().Select(x => x.GetString()!).ToList() : null;
        var wake = p.TryGetProperty("wake_mechanism", out var w)
            ? w.EnumerateObject().ToDictionary(e => e.Name, e => e.Value.GetString()!)
            : new Dictionary<string, string>();
        return new ShmProfile(name, env, p.GetProperty("in_shm_h2_profile").GetBoolean(),
            p.GetProperty("description").GetString()!, os, wake);
    }

    /// <summary>
    /// Why this process may not run under the preset, or null: the SHM_*
    /// variables must be exactly the preset's, and the OS one it allows.
    /// </summary>
    public string? Violation()
    {
        var actual = Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Where(k => k.StartsWith("SHM_", StringComparison.Ordinal))
            .ToDictionary(k => k, k => Environment.GetEnvironmentVariable(k) ?? "");
        var problems = new List<string>();
        foreach (var (k, v) in actual.OrderBy(kv => kv.Key))
        {
            if (!Env.TryGetValue(k, out var want))
                problems.Add($"{k}={v} is not part of SHM profile '{Name}'");
            else if (want != v)
                problems.Add($"{k}={v}, but SHM profile '{Name}' sets {want}");
        }
        foreach (var (k, v) in Env.Where(kv => !actual.ContainsKey(kv.Key)))
            problems.Add($"SHM profile '{Name}' requires {k}={v}, which is not set");
        if (Os != null && !Os.Contains(CurrentOs))
            problems.Add($"SHM profile '{Name}' runs on {string.Join("/", Os)} only, not {CurrentOs}");
        return problems.Count == 0 ? null : string.Join("; ", problems);
    }

    public Dictionary<string, object?> ToJson() => new()
    {
        ["name"] = Name,
        ["env"] = Env.ToDictionary(kv => kv.Key, kv => (object?)kv.Value),
        ["in_shm_h2_profile"] = InShmH2Profile,
        ["description"] = Description,
    };

    /// <summary>
    /// The wake mechanism this preset configures on this OS (recorded as
    /// wake.configured and spin.wake_mechanism): "eventfd", "futex",
    /// "windows-named-event", or null if the preset does not say.
    /// </summary>
    public string? ConfiguredWake => WakeMechanism.TryGetValue(CurrentOs, out var w) ? w : null;

    static string CurrentOs => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : "other";

    static string FindFile()
    {
        // benchmark-shm/shm_profiles.json, found from the binary (bin/Release/net10.0)
        // or from the working directory (the repository root).
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var dir = new DirectoryInfo(start); dir != null; dir = dir.Parent)
            {
                foreach (var candidate in new[] { Path.Combine(dir.FullName, FileName),
                                                  Path.Combine(dir.FullName, "benchmark-shm", FileName) })
                {
                    if (File.Exists(candidate))
                        return candidate;
                }
            }
        }
        Console.Error.WriteLine($"{FileName} not found above {AppContext.BaseDirectory}.");
        Environment.Exit(2);
        return null!;
    }
}
