#region Copyright notice and license

// Copyright 2019 The gRPC Authors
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

#if NET
using System.Reflection;

namespace Common;

/// <summary>
/// Shared memory transport counters and wake evidence that
/// benchmark-shm/run_official_harness.py reads from the apps' output.
/// The counters are internal to Grpc.Net.SharedMemory and are read by
/// reflection; a counter that does not exist is reported as "n/a".
/// </summary>
internal static class ShmCounters
{
    private const string AssemblyName = "Grpc.Net.SharedMemory";

    /// <summary>Client: unary requests retried after REFUSED_STREAM.</summary>
    public static long? RefusedStreamRetries() =>
        ReadStatic("Grpc.Net.SharedMemory.ShmControlHandler", "RefusedStreamRetries");

    /// <summary>Server: RST_STREAM(REFUSED_STREAM) frames sent.</summary>
    public static long? RefusedStreamsSent() =>
        ReadStatic("Grpc.Net.SharedMemory.ShmConnection", "RefusedStreamsSent");

    public static string Format(long? value) =>
        value is long v ? v.ToString(System.Globalization.CultureInfo.InvariantCulture) : "n/a";

    /// <summary>anon_inode:[eventfd] descriptors of this process (Linux), else null.</summary>
    public static int? EventfdCount()
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }
        try
        {
            var n = 0;
            foreach (var fd in Directory.EnumerateFileSystemEntries("/proc/self/fd"))
            {
                try
                {
                    if (new FileInfo(fd).LinkTarget == "anon_inode:[eventfd]")
                    {
                        n++;
                    }
                }
                catch (IOException)
                {
                    // Closed while enumerating.
                }
            }
            return n;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static long? ReadStatic(string typeName, string member)
    {
        try
        {
            var type = Type.GetType(typeName + ", " + AssemblyName, throwOnError: false);
            if (type == null)
            {
                return null;
            }
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            var value = type.GetProperty(member, flags)?.GetValue(null) ?? type.GetField(member, flags)?.GetValue(null);
            return value == null ? null : Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (Exception)
        {
            return null;
        }
    }
}
#endif
