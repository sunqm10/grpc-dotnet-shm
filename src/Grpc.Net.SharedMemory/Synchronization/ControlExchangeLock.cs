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

using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Grpc.Net.SharedMemory.Synchronization;

/// <summary>
/// The interprocess lock that serializes CONNECT/response exchanges on a
/// control segment (gRFC G3, "Control segment").
/// </summary>
/// <remarks>
/// <para>
/// Every client holds it from before it writes CONNECT until it has consumed
/// its complete response, is canceled, or reaches its setup deadline. The
/// control segment has one request ring and one response ring shared by every
/// dialer, so without it concurrent dialers interleave their CONNECT bytes on
/// Ring A and consume each other's responses from Ring B.
/// </para>
/// <para>
/// The lock is <c>&lt;control path&gt;.lock</c>. Linux takes an exclusive
/// <c>flock</c>; Windows takes an exclusive <c>LockFileEx</c> lock from offset 0
/// over the range of length 2^64 - 1. These are exactly the primitives the Go
/// implementation uses, so .NET and Go clients serialize against each other.
/// Neither is a .NET <c>FileShare</c> mode: on Linux the runtime implements
/// <c>FileShare</c> with <c>flock</c> itself (shared for any mode other than
/// None), which would hold a lock on the file for as long as it is open, so
/// the file is opened with raw <c>open(2)</c> there.
/// </para>
/// <para>
/// The listener creates the file and removes it at shutdown but never holds
/// the lock. A client creates the file if it is missing (a Go listener does
/// not create it) and never deletes it.
/// </para>
/// </remarks>
internal sealed partial class ControlExchangeLock : IDisposable
{
    /// <summary>Retry interval while another client holds the lock (as in Go).</summary>
    private static readonly TimeSpan s_pollInterval = TimeSpan.FromMilliseconds(5);

    // Dialers in one process queue on an in-process gate per lock file
    // before they poll the OS lock, so a release hands the lock to the next
    // local dialer at once. Polling alone serialised local dialers on the
    // poll interval, which Task.Delay rounds up to the 15.6 ms timer tick on
    // Windows: 1000 concurrent clients took ~16 s to connect. Dialers in
    // other processes (.NET or Go) still meet on the OS lock.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> s_localGates =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private SafeFileHandle? _windowsHandle;
    private int _linuxFd = -1;
    private SemaphoreSlim? _localGate;

    private ControlExchangeLock()
    {
    }

    /// <summary>Path of the exchange lock for a control segment file.</summary>
    internal static string PathFor(string controlSegmentPath) => controlSegmentPath + ".lock";

    /// <summary>
    /// Acquires the lock, polling while another client holds it, until
    /// <paramref name="cancellationToken"/> (the caller's setup deadline) fires.
    /// </summary>
    internal static async Task<ControlExchangeLock> AcquireAsync(string lockPath, CancellationToken cancellationToken)
    {
        var gate = s_localGates.GetOrAdd(Path.GetFullPath(lockPath), static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var exchangeLock = new ControlExchangeLock { _localGate = gate };
        try
        {
            exchangeLock.Open(lockPath);
            while (!exchangeLock.TryLock())
            {
                await Task.Delay(s_pollInterval, cancellationToken).ConfigureAwait(false);
            }
            return exchangeLock;
        }
        catch
        {
            exchangeLock.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Creates the lock file if missing, mode 0600, without taking any lock
    /// (the listener's create-at-startup). Raw open(2) on Linux for the
    /// reason above.
    /// </summary>
    internal static void CreateFile(string lockPath)
    {
        if (OperatingSystem.IsWindows())
        {
            File.OpenHandle(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite).Dispose();
            return;
        }
        const int O_RDWR = 0x2, O_CREAT = 0x40, O_CLOEXEC = 0x80000;
        int fd;
        do
        {
            fd = LinuxOpen(lockPath, O_RDWR | O_CREAT | O_CLOEXEC, 0x180 /* 0600 */);
        }
        while (fd < 0 && Marshal.GetLastPInvokeError() == EINTR);
        if (fd < 0)
        {
            throw new IOException($"Cannot create control exchange lock '{lockPath}' (errno {Marshal.GetLastPInvokeError()}).");
        }
        LinuxClose(fd);
    }

    private void Open(string lockPath)
    {
        if (OperatingSystem.IsWindows())
        {
            // Native sharing mode read|write so other clients (and Go, which
            // opens with FILE_SHARE_READ|FILE_SHARE_WRITE and fails on a
            // sharing violation) can open it while we hold the byte lock.
            _windowsHandle = File.OpenHandle(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            return;
        }

        const int O_RDWR = 0x2, O_CREAT = 0x40, O_CLOEXEC = 0x80000;
        int fd;
        do
        {
            fd = LinuxOpen(lockPath, O_RDWR | O_CREAT | O_CLOEXEC, 0x180 /* 0600 */);
        }
        while (fd < 0 && Marshal.GetLastPInvokeError() == EINTR);
        if (fd < 0)
        {
            throw new IOException($"Cannot open control exchange lock '{lockPath}' (errno {Marshal.GetLastPInvokeError()}).");
        }
        _linuxFd = fd;
    }

    private unsafe bool TryLock()
    {
        if (OperatingSystem.IsWindows())
        {
            var overlapped = default(NativeOverlapped); // offset 0
            if (LockFileEx(_windowsHandle!, LOCKFILE_EXCLUSIVE_LOCK | LOCKFILE_FAIL_IMMEDIATELY, 0,
                    uint.MaxValue, uint.MaxValue, &overlapped))
            {
                return true;
            }
            var error = Marshal.GetLastPInvokeError();
            if (error is ERROR_LOCK_VIOLATION or ERROR_IO_PENDING)
            {
                return false;
            }
            throw new IOException($"LockFileEx on the control exchange lock failed (error {error}).");
        }

        const int LOCK_EX = 2, LOCK_NB = 4;
        while (true)
        {
            if (LinuxFlock(_linuxFd, LOCK_EX | LOCK_NB) == 0)
            {
                return true;
            }
            var errno = Marshal.GetLastPInvokeError();
            if (errno == EINTR)
            {
                continue;
            }
            if (errno == EWOULDBLOCK)
            {
                return false;
            }
            throw new IOException($"flock on the control exchange lock failed (errno {errno}).");
        }
    }

    /// <summary>Releases the lock. Idempotent.</summary>
    public unsafe void Dispose()
    {
        if (_windowsHandle is { } handle)
        {
            _windowsHandle = null;
            if (!handle.IsInvalid && !handle.IsClosed)
            {
                var overlapped = default(NativeOverlapped);
                UnlockFileEx(handle, 0, uint.MaxValue, uint.MaxValue, &overlapped);
            }
            handle.Dispose();
        }

        var fd = Interlocked.Exchange(ref _linuxFd, -1);
        if (fd >= 0)
        {
            const int LOCK_UN = 8;
            LinuxFlock(fd, LOCK_UN);
            LinuxClose(fd);
        }

        Interlocked.Exchange(ref _localGate, null)?.Release();
    }

    private const int EINTR = 4;
    private const int EWOULDBLOCK = 11;
    private const uint LOCKFILE_FAIL_IMMEDIATELY = 0x1;
    private const uint LOCKFILE_EXCLUSIVE_LOCK = 0x2;
    private const int ERROR_LOCK_VIOLATION = 33;
    private const int ERROR_IO_PENDING = 997;

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int LinuxOpen(string path, int flags, int mode);

    [LibraryImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static partial int LinuxFlock(int fd, int operation);

    [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
    private static partial int LinuxClose(int fd);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool LockFileEx(SafeFileHandle hFile, uint dwFlags, uint dwReserved,
        uint nNumberOfBytesToLockLow, uint nNumberOfBytesToLockHigh, NativeOverlapped* lpOverlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool UnlockFileEx(SafeFileHandle hFile, uint dwReserved,
        uint nNumberOfBytesToUnlockLow, uint nNumberOfBytesToUnlockHigh, NativeOverlapped* lpOverlapped);
}
