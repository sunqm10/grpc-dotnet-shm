#region Copyright notice and license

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

#endregion

using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using Grpc.Net.SharedMemory.Synchronization;

namespace Grpc.Net.SharedMemory;

/// <summary>
/// Segment header structure (128 bytes) that identifies and configures a shared memory segment.
/// This layout matches grpc-go-shmem for interoperability.
///
/// Layout (grpc-go-shmem compatible):
/// - Offset 0x00: magic (8 bytes) - "GRPCSHM\0"
/// - Offset 0x08: version (uint32) - protocol version
/// - Offset 0x0C: flags (uint32) - reserved flags
/// - Offset 0x10: totalSize (uint64) - total segment size
/// - Offset 0x18: ringAOff (uint64) - offset to Ring A header
/// - Offset 0x20: ringACap (uint64) - ring A capacity (power of 2)
/// - Offset 0x28: ringBOff (uint64) - offset to Ring B header
/// - Offset 0x30: ringBCap (uint64) - ring B capacity (power of 2)
/// - Offset 0x38: serverPID (uint32) - server process ID
/// - Offset 0x3C: clientPID (uint32) - client process ID
/// - Offset 0x40: serverReady (uint32) - server ready flag (0->1)
/// - Offset 0x44: clientReady (uint32) - client mapped flag (0->1)
/// - Offset 0x48: closed (uint32) - closed flag (0 open, 1 closed)
/// - Offset 0x4C: pad (uint32) - padding
/// - Offset 0x50: maxStreams (uint32) - max concurrent streams
/// - Offset 0x54: openerWakeReady (uint32) - 1 if opener established
///   eventfd waker (matches Go SegmentHeader.openerWakeReady)
/// - Offset 0x58-0x7F: reserved (40 bytes) - padding to 128B
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = 128)]
public struct SegmentHeader
{
    /// <summary>Magic bytes identifying this as a shared memory segment ("GRPCSHM\0").</summary>
    [FieldOffset(0x00)]
    public ulong MagicValue;

    /// <summary>Protocol version.</summary>
    [FieldOffset(0x08)]
    public uint Version;

    /// <summary>Reserved flags.</summary>
    [FieldOffset(0x0C)]
    public uint Flags;

    /// <summary>Total segment size in bytes.</summary>
    [FieldOffset(0x10)]
    public ulong TotalSize;

    /// <summary>Offset to Ring A (client→server) in the segment.</summary>
    [FieldOffset(0x18)]
    public ulong RingAOffset;

    /// <summary>Data area capacity for Ring A.</summary>
    [FieldOffset(0x20)]
    public ulong RingACapacity;

    /// <summary>Offset to Ring B (server→client) in the segment.</summary>
    [FieldOffset(0x28)]
    public ulong RingBOffset;

    /// <summary>Data area capacity for Ring B.</summary>
    [FieldOffset(0x30)]
    public ulong RingBCapacity;

    /// <summary>Server process ID.</summary>
    [FieldOffset(0x38)]
    public uint ServerPID;

    /// <summary>Client process ID.</summary>
    [FieldOffset(0x3C)]
    public uint ClientPID;

    /// <summary>Server ready flag.</summary>
    [FieldOffset(0x40)]
    public uint ServerReady;

    /// <summary>Client ready flag.</summary>
    [FieldOffset(0x44)]
    public uint ClientReady;

    /// <summary>Closed flag (0 = open, 1 = closed).</summary>
    [FieldOffset(0x48)]
    public uint Closed;

    /// <summary>Padding.</summary>
    [FieldOffset(0x4C)]
    public uint Pad;

    /// <summary>Maximum concurrent streams.</summary>
    [FieldOffset(0x50)]
    public uint MaxStreams;

    /// <summary>
    /// Opener wake-ready flag (Phase 2 cross-process eventfd waker).
    /// Set to 1 by the opener after it successfully obtains a
    /// <c>LinuxDataSegWaker</c> via SCM_RIGHTS / same-process stash;
    /// read by the creator after WaitForClient. When 0 the creator
    /// drops its own waker so both sides converge on the futex /
    /// Windows-events fallback, avoiding asymmetric-wake deadlock.
    /// Matches the layout of Go's SegmentHeader.openerWakeReady.
    /// </summary>
    [FieldOffset(0x54)]
    public uint OpenerWakeReady;

    // Offset 0x58-0x7F: Reserved (40 bytes) - implicitly zeroed
}

/// <summary>
/// Represents a shared memory segment containing two ring buffers for bidirectional communication.
/// Ring A is used for client→server data, Ring B for server→client data.
///
/// This implementation uses zero-copy memory access through <see cref="MappedMemoryManager"/>
/// to operate directly on the memory-mapped region without intermediate buffer copies.
/// </summary>
public sealed partial class Segment : IDisposable
{
    private const int ServerReadyOffset = 0x40;
    private const int ClientReadyOffset = 0x44;
#if LINUX
    private const int OpenerWakeReadyOffset = 0x54;
#endif

    private readonly MemoryMappedFile _mappedFile;
    private readonly MemoryMappedViewAccessor _accessor;
    private readonly MappedMemoryManager _memoryManager;
    private readonly Memory<byte> _memory;
    private readonly bool _isServer;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly object _headerWaitSync = new();
    private int _disposed;
    private readonly bool _isControl;
    private int _headerWaitCount;
    private FileStream? _lockFileStream;
#if LINUX
    // Per-data-segment eventfd waker (Phase 2 cross-process). Owned
    // here so both rings share the same kernel fds and lifetime is
    // tied to Segment.Dispose. Null when the eventfd path is
    // disabled, unavailable, or dropped by finalizeDataSegWaker.
    private Synchronization.LinuxDataSegWaker? _eventfdWaker;
    // Cross-process FD-pass server (creator only). Null if the
    // eventfd path is off or the bind / chmod failed.
    private Synchronization.LinuxFdPassServer? _fdPassServer;
#endif

    /// <summary>Gets the segment name.</summary>
    public string Name { get; }

    /// <summary>Gets the path to the backing file.</summary>
    public string FilePath { get; }

    /// <summary>Gets the Ring A (client→server) ring buffer.</summary>
    public ShmRing RingA { get; }

    /// <summary>Gets the Ring B (server→client) ring buffer.</summary>
    public ShmRing RingB { get; }

    /// <summary>Gets the segment header.</summary>
    public SegmentHeader Header => GetHeader();

    /// <summary>Gets the total segment size in bytes.</summary>
    public long Size { get; }

    /// <summary>Gets the MappedMemoryManager for direct memory access (advanced usage).</summary>
    public MappedMemoryManager MemoryManager => _memoryManager;

    /// <summary>Gets the raw memory span for the entire segment.</summary>
    public Memory<byte> Memory => _memory;

    /// <summary>Gets whether this is the server side of the segment.</summary>
    public bool IsServer => _isServer;

    private Segment(
        string name,
        string filePath,
        MemoryMappedFile mappedFile,
        MemoryMappedViewAccessor accessor,
        MappedMemoryManager memoryManager,
        bool isServer,
        ulong ringAOffset,
        ulong ringACapacity,
        ulong ringBOffset,
        ulong ringBCapacity,
        bool isControl,
#if LINUX
        Synchronization.LinuxDataSegWaker? eventfdWaker = null,
        Synchronization.LinuxFdPassServer? fdPassServer = null)
#else
        object? eventfdWaker = null,
        object? fdPassServer = null)
#endif
    {
        Name = name;
        FilePath = filePath;
        _mappedFile = mappedFile;
        _accessor = accessor;
        _memoryManager = memoryManager;
        _memory = memoryManager.Memory;
        _isServer = isServer;
        _isControl = isControl;
        Size = memoryManager.Length;
#if LINUX
        _eventfdWaker = eventfdWaker;
        _fdPassServer = fdPassServer;
#endif

        // Create ring sync primitives
        IRingSync? syncA = null;
        IRingSync? syncB = null;

        try
        {
#if LINUX
            if (eventfdWaker != null)
            {
                // Both rings on this side share the same waker; a
                // wake from the peer just means "check your ring
                // state". finalizeDataSegWaker may later replace these
                // with futex if the peer doesn't have eventfd.
                syncA = new Synchronization.LinuxEventfdRingSync(eventfdWaker);
                syncB = new Synchronization.LinuxEventfdRingSync(eventfdWaker);
            }
            else
#endif
            if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            {
                syncA = RingSyncFactory.Create(name, "A", isServer, memoryManager, (int)ringAOffset);
                syncB = RingSyncFactory.Create(name, "B", isServer, memoryManager, (int)ringBOffset);
            }
        }
        catch
        {
            // Sync primitives are optional — fall back to polling.
            // Dispose any partially created sync to avoid OS handle leak.
            syncA?.Dispose();
            syncA = null;
            syncB?.Dispose();
            syncB = null;
        }

        // Create ring buffers operating directly on mapped memory (zero-copy).
        // isOwner: who sets the ring's shared Closed flag on dispose. The
        // producer closes its ring (gRFC G3: "a producer's ring Closed means
        // no more bytes will be published in that direction"): in a data
        // segment the client produces Ring A and the server Ring B. The
        // server also closes Ring A, as it always did. In a control segment
        // only the listener does: Ring A is shared by every dialer, and one
        // dialer closing it would shut the endpoint.
        RingA = new ShmRing(_memory, (int)ringAOffset, ringACapacity, syncA, isOwner: isServer || !isControl);
        RingB = new ShmRing(_memory, (int)ringBOffset, ringBCapacity, syncB, isOwner: isServer);
    }

    /// <summary>
    /// Creates a new shared memory segment (server-side).
    /// Uses file-backed shared memory at /dev/shm/grpc_shm_{name} on Linux (preferred)
    /// or %TEMP%\grpc_shm_{name} as fallback, for grpc-go-shmem compatibility.
    /// </summary>
    /// <param name="name">The segment name for identification.</param>
    /// <param name="ringCapacity">The capacity for each ring buffer (must be power of 2).</param>
    /// <param name="maxStreams">Maximum concurrent streams.</param>
    /// <returns>The created segment.</returns>
    public static Segment Create(string name, ulong ringCapacity = 64 * 1024 * 1024, uint maxStreams = 100)
        => Create(name, ringCapacity, maxStreams, isControl: false);

    /// <summary>
    /// As <see cref="Create(string, ulong, uint)"/>. A control segment
    /// (<paramref name="isControl"/>) never uses the eventfd wake: gRFC G3
    /// "On Linux a control segment uses the shared-word futex path and
    /// exchanges no eventfds" (findings linux-paths-01,
    /// conformance-control-segment-eventfd).
    /// </summary>
    internal static Segment Create(string name, ulong ringCapacity, uint maxStreams, bool isControl)
    {
        if (string.IsNullOrEmpty(name))
        {
            throw new ArgumentException("Segment name cannot be null or empty", nameof(name));
        }

        if (ringCapacity == 0 || (ringCapacity & (ringCapacity - 1)) != 0)
        {
            throw new ArgumentException("Ring capacity must be a power of 2", nameof(ringCapacity));
        }

        // Calculate total segment size
        // Layout: [SegmentHeader (128)] [RingA Header (64)] [RingA Data] [RingB Header (64)] [RingB Data]
        var ringAOffset = (ulong)ShmConstants.SegmentHeaderSize;
        var ringBOffset = ringAOffset + (ulong)ShmConstants.RingHeaderSize + ringCapacity;
        var totalSize = ringBOffset + (ulong)ShmConstants.RingHeaderSize + ringCapacity;

        // Use file-backed shared memory like grpc-go-shmem: %TEMP%\grpc_shm_{name}
        var filePath = GenerateSegmentPath(name);

        // Create the backing file if it doesn't exist, or fail if it does (like Go's O_EXCL)
        if (File.Exists(filePath))
        {
            throw new IOException($"Segment '{name}' already exists at {filePath}");
        }

        // Create the backing file. On Windows it is sparse and temporary: a
        // plain file of 2 x 64 MiB made NTFS write zeros up to the highest
        // page touched (the second ring's header sits past the first ring),
        // which cost ~200 ms per connection, and the lazy writer kept writing
        // ring pages back to disk. A sparse file reads as zeros without
        // allocating; the temporary attribute keeps dirty pages in memory.
        // Peers still map the same path (gRFC G3 "file-backed mapping").
        using (var fs = new FileStream(filePath, OwnerOnly(FileMode.CreateNew, FileShare.ReadWrite)))
        {
#if WINDOWS
            MakeSparse(fs);
#endif
            fs.SetLength((long)totalSize);
        }
#if WINDOWS
        File.SetAttributes(filePath, File.GetAttributes(filePath) | FileAttributes.Temporary);
#endif

        // Create memory-mapped file from the backing file
        var backingFile = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        MemoryMappedFile mappedFile;
        MemoryMappedViewAccessor accessor;
        MappedMemoryManager memoryManager;
        try
        {
            mappedFile = MemoryMappedFile.CreateFromFile(
                backingFile,
                mapName: null,
                (long)totalSize,
                MemoryMappedFileAccess.ReadWrite,
                HandleInheritability.None,
                leaveOpen: false);
        }
        catch
        {
            backingFile.Dispose();
            throw;
        }

        try
        {
            accessor = mappedFile.CreateViewAccessor(0, (long)totalSize, MemoryMappedFileAccess.ReadWrite);
        }
        catch
        {
            mappedFile.Dispose();
            throw;
        }

        try
        {
            memoryManager = new MappedMemoryManager(accessor);
        }
        catch
        {
            accessor.Dispose();
            mappedFile.Dispose();
            throw;
        }
        var memory = memoryManager.Memory;

        // Initialize segment header with grpc-go-shmem compatible magic
        var header = new SegmentHeader
        {
            MagicValue = BitConverter.ToUInt64(ShmConstants.SegmentMagicBytes),
            Version = ShmConstants.ProtocolVersion,
            Flags = 0,
            TotalSize = totalSize,
            RingAOffset = ringAOffset,
            RingACapacity = ringCapacity,
            RingBOffset = ringBOffset,
            RingBCapacity = ringCapacity,
            ServerPID = (uint)Environment.ProcessId,
            ClientPID = 0,
            ServerReady = 1,  // Server is ready when creating
            ClientReady = 0,
            Closed = 0,
            Pad = 0,
            MaxStreams = maxStreams
        };

        // Write header directly to mapped memory (zero-copy)
        WriteSegmentHeader(memory.Span, header);

        // Initialize ring headers directly in mapped memory
        InitializeRingHeader(memory.Span, (int)ringAOffset, ringCapacity);
        InitializeRingHeader(memory.Span, (int)ringBOffset, ringCapacity);

        // No flush: the peer maps the same pages, so the header is visible
        // without one, and writing the view to disk only cost time (and made
        // the peer's open of a freshly written file slower).

#if LINUX
        // Phase 2 eventfd wake: when the env var is set, allocate a
        // per-segment pair of eventfds. The creator keeps one waker;
        // the same-process opener will claim the other via
        // EventfdRegistry.TryClaimOpener, and cross-process openers
        // will receive duplicates over SCM_RIGHTS via the per-segment
        // Unix-domain socket served by LinuxFdPassServer.
        Synchronization.LinuxDataSegWaker? creatorWaker = null;
        Synchronization.LinuxFdPassServer? fdPassServer = null;
        if (EventfdWakeEnabled && !isControl)
        {
            try
            {
                var (waker, stash) = Synchronization.EventfdRegistry.AllocateAndStash(name);
                creatorWaker = waker;
                fdPassServer = Synchronization.LinuxFdPassServer.Start(filePath, stash);
                if (fdPassServer == null)
                {
                    // Cross-process clients can't reach us; keep the
                    // waker for same-process consumers via the stash.
                    // (Acceptable: same-process tests still get the
                    // perf win; cross-process opens fall back to
                    // futex via OpenerWakeReady=false.)
                }
            }
            catch
            {
                // Allocation failure (kernel ENFILE etc.): drop back
                // to futex by leaving the stash empty.
                if (creatorWaker != null)
                {
                    Synchronization.EventfdRegistry.Drop(name);
                    creatorWaker.Dispose();
                    creatorWaker = null;
                }
            }
        }

        return new Segment(name, filePath, mappedFile, accessor, memoryManager, true,
            ringAOffset, ringCapacity, ringBOffset, ringCapacity, isControl,
            eventfdWaker: creatorWaker, fdPassServer: fdPassServer);
#else
        return new Segment(name, filePath, mappedFile, accessor, memoryManager, true,
            ringAOffset, ringCapacity, ringBOffset, ringCapacity, isControl);
#endif
    }

    /// <summary>
    /// Opens an existing shared memory segment (client-side).
    /// Opens file-backed shared memory at /dev/shm/grpc_shm_{name} on Linux (preferred)
    /// or %TEMP%\grpc_shm_{name} as fallback, for grpc-go-shmem compatibility.
    /// </summary>
    /// <param name="name">The segment name.</param>
    /// <returns>The opened segment.</returns>
    public static Segment Open(string name) => Open(name, isControl: false, setupDeadline: null);

    /// <summary>
    /// As <see cref="Open(string)"/>. A control segment never uses the
    /// eventfd wake. For a data segment, a failed eventfd handoff is retried
    /// until <paramref name="setupDeadline"/> (the caller's remaining setup
    /// budget; gRFC G3 "MUST retry a transient failure within its remaining
    /// setup budget"), instead of silently falling back to futex.
    /// </summary>
    internal static Segment Open(string name, bool isControl, DateTime? setupDeadline)
    {
        if (string.IsNullOrEmpty(name))
        {
            throw new ArgumentException("Segment name cannot be null or empty", nameof(name));
        }

        // Try to find the segment in either location (like grpc-go-shmem does)
        var filePath = FindExistingSegmentPath(name)
            ?? throw new FileNotFoundException($"Segment '{name}' not found at /dev/shm/grpc_shm_{name} or /tmp/grpc_shm_{name}");

        // Open the backing file. Treat "vanished between probe and open" as
        // FileNotFoundException so callers polling for server readiness can
        // retry uniformly (they already retry that exception).
        FileStream backingFile;
        try
        {
            backingFile = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        }
        catch (DirectoryNotFoundException ex)
        {
            throw new FileNotFoundException($"Segment '{name}' not found at '{filePath}' (directory missing)", filePath, ex);
        }

        long backingFileLength;
        try
        {
            // Reading Length post-construction has been observed to throw
            // ObjectDisposedException when the file is unlinked or replaced
            // by a concurrent server-side dispose between FindExistingSegmentPath
            // and here. Convert to FileNotFoundException so the test/client
            // retry loop sees a familiar transient error.
            try
            {
                backingFileLength = backingFile.Length;
            }
            catch (ObjectDisposedException ex)
            {
                throw new FileNotFoundException(
                    $"Segment '{name}' became unavailable during open (likely concurrent server tear-down)",
                    filePath, ex);
            }

            // Validate minimum size. A file still being created (CreateNew
            // done, SetLength not yet) is "not there yet", like a zero header.
            if (backingFileLength < ShmConstants.SegmentHeaderSize)
            {
                if (backingFileLength == 0)
                {
                    throw new FileNotFoundException(
                        $"Segment '{name}' exists but has not been sized yet (likely starting server)", filePath);
                }
                throw new InvalidDataException($"Segment file too small: {backingFileLength} bytes");
            }
        }
        catch
        {
            backingFile.Dispose();
            throw;
        }

        // Create memory-mapped file from the backing file (temporarily for header read)
        MemoryMappedFile mappedFile;
        try
        {
            mappedFile = MemoryMappedFile.CreateFromFile(
                backingFile,
                mapName: null,
                backingFileLength,
                MemoryMappedFileAccess.ReadWrite,
                HandleInheritability.None,
                leaveOpen: false);
        }
        catch
        {
            backingFile.Dispose();
            throw;
        }

        // Read and validate header
        SegmentHeader header;
        try
        {
            using var headerAccessor = mappedFile.CreateViewAccessor(0, ShmConstants.SegmentHeaderSize, MemoryMappedFileAccess.Read);
            var headerBuffer = new byte[ShmConstants.SegmentHeaderSize];
            headerAccessor.ReadArray(0, headerBuffer, 0, headerBuffer.Length);
            header = ReadSegmentHeader(headerBuffer);
        }
        catch
        {
            mappedFile.Dispose();
            throw;
        }

        // Validate magic - check for grpc-go-shmem compatible "GRPCSHM\0"
        var expectedMagic = BitConverter.ToUInt64(ShmConstants.SegmentMagicBytes);
        if (header.MagicValue != expectedMagic)
        {
            mappedFile.Dispose();
            // Magic == 0 is the "file truncated to size but header not yet
            // written" state inside <see cref="Create"/>: SetLength happens
            // before WriteSegmentHeader, so a probe loop racing a starting
            // server can observe an all-zero header. Surface this as
            // FileNotFoundException so readiness probes (which already retry
            // that exception) keep polling instead of failing the test.
            if (header.MagicValue == 0)
            {
                throw new FileNotFoundException(
                    $"Segment '{name}' exists but has not been initialised yet (likely starting server)",
                    filePath);
            }
            throw new InvalidDataException($"Invalid segment magic: expected 'GRPCSHM\\0', got 0x{header.MagicValue:X16}");
        }

        if (header.Version != ShmConstants.ProtocolVersion)
        {
            mappedFile.Dispose();
            throw new InvalidDataException($"Unsupported protocol version: expected {ShmConstants.ProtocolVersion}, got {header.Version}");
        }

        // Use TotalSize from header if available, otherwise calculate
        var totalSize = header.TotalSize > 0
            ? header.TotalSize
            : header.RingBOffset + (ulong)ShmConstants.RingHeaderSize + header.RingBCapacity;

        MemoryMappedViewAccessor accessor;
        MappedMemoryManager memoryManager;
        try
        {
            accessor = mappedFile.CreateViewAccessor(0, (long)totalSize, MemoryMappedFileAccess.ReadWrite);
        }
        catch
        {
            mappedFile.Dispose();
            throw;
        }

        try
        {
            memoryManager = new MappedMemoryManager(accessor);
        }
        catch
        {
            accessor.Dispose();
            mappedFile.Dispose();
            throw;
        }

        return CreateOpenedSegment(name, filePath, mappedFile, accessor, memoryManager, header, isControl, setupDeadline);
    }

#if LINUX
    private static Segment CreateOpenedSegment(
        string name,
        string filePath,
        MemoryMappedFile mappedFile,
        MemoryMappedViewAccessor accessor,
        MappedMemoryManager memoryManager,
        SegmentHeader header,
        bool isControl,
        DateTime? setupDeadline)
    {
        if (isControl)
        {
            // Control segments use the futex path only and publish no
            // OpenerWakeReady (it is zero in a control segment).
            return new Segment(name, filePath, mappedFile, accessor, memoryManager, false,
                header.RingAOffset, header.RingACapacity, header.RingBOffset, header.RingBCapacity, isControl: true,
                eventfdWaker: null, fdPassServer: null);
        }

        // Phase 2 eventfd wake: try the same-process stash first
        // (zero-syscall fast path); on miss, attempt cross-process
        // SCM_RIGHTS handoff, retried within the setup budget. Only a
        // creator without the socket (eventfd disabled there) selects the
        // futex path.
        Synchronization.LinuxDataSegWaker? openerWaker = null;
        if (EventfdWakeEnabled)
        {
            openerWaker = Synchronization.EventfdRegistry.TryClaimOpener(name);
            if (openerWaker == null)
            {
                var fds = Synchronization.LinuxFdPassClient.TryReceive(filePath,
                    setupDeadline ?? DateTime.UtcNow + TimeSpan.FromSeconds(5));
                if (fds != null && fds.Length == 2)
                {
                    // fds[0] = creator's recv (our peer); fds[1] = our recv.
                    openerWaker = new Synchronization.LinuxDataSegWaker(
                        myReadFd: fds[1], peerReadFd: fds[0], ownsFds: true);
                }
            }
        }

        // Publish the opener's wake status BEFORE the rings go live.
        // The creator reads this in FinalizeDataSegWaker after
        // WaitForClient and drops its own waker if we couldn't
        // establish one — ensures both sides converge on the same
        // wake primitive (avoids asymmetric-wake deadlock).
        WriteOpenerWakeReady(memoryManager, openerWaker != null);

        return new Segment(name, filePath, mappedFile, accessor, memoryManager, false,
            header.RingAOffset, header.RingACapacity, header.RingBOffset, header.RingBCapacity, isControl: false,
            eventfdWaker: openerWaker, fdPassServer: null);
    }
#else
    private static Segment CreateOpenedSegment(
        string name,
        string filePath,
        MemoryMappedFile mappedFile,
        MemoryMappedViewAccessor accessor,
        MappedMemoryManager memoryManager,
        SegmentHeader header,
        bool isControl,
        DateTime? setupDeadline)
    {
        _ = setupDeadline;
        return new Segment(name, filePath, mappedFile, accessor, memoryManager, false,
            header.RingAOffset, header.RingACapacity, header.RingBOffset, header.RingBCapacity, isControl);
    }
#endif

    /// <summary>
    /// Generates the path to the shared memory backing file.
    /// Uses /dev/shm/grpc_shm_{name} on Linux (preferred) or %TEMP%\grpc_shm_{name} as fallback.
    /// This matches the grpc-go-shmem convention for cross-language interoperability.
    /// </summary>
    private static string GenerateSegmentPath(string name)
    {
        // On Linux, prefer /dev/shm for true shared memory (matches grpc-go-shmem)
        if (OperatingSystem.IsLinux())
        {
            const string devShm = "/dev/shm";
            if (Directory.Exists(devShm))
            {
                return Path.Combine(devShm, $"grpc_shm_{name}");
            }
        }
        
        // Fallback to temp directory (Windows or Linux without /dev/shm)
        return Path.Combine(Path.GetTempPath(), $"grpc_shm_{name}");
    }

    /// <summary>
    /// Finds an existing segment by checking both /dev/shm and /tmp.
    /// This matches grpc-go-shmem's behavior of trying both locations.
    /// </summary>
    private static string? FindExistingSegmentPath(string name)
    {
        if (OperatingSystem.IsLinux())
        {
            // Try /dev/shm first (preferred)
            var devShmPath = Path.Combine("/dev/shm", $"grpc_shm_{name}");
            if (File.Exists(devShmPath))
            {
                return devShmPath;
            }
        }

        // Try temp directory
        var tempPath = Path.Combine(Path.GetTempPath(), $"grpc_shm_{name}");
        if (File.Exists(tempPath))
        {
            return tempPath;
        }

        return null;
    }

    /// <summary>
    /// Flushes the memory-mapped file to ensure visibility to other processes.
    /// With zero-copy access, this just triggers the OS flush mechanism.
    /// </summary>
    public void Flush()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _accessor.Flush();
    }

    /// <summary>
    /// Refreshes is no longer needed with zero-copy access.
    /// The memory is always directly accessing the mapped region.
    /// This method is kept for API compatibility but does nothing.
    /// </summary>
    [Obsolete("Refresh is not needed with zero-copy memory access. Memory operations work directly on the mapped region.")]
    public void Refresh()
    {
        // No-op: With zero-copy access, we're always reading from the mapped region
    }

    private SegmentHeader GetHeader()
    {
        return ReadSegmentHeader(_memory.Span);
    }

    // ===== Phase 2 eventfd wake (Linux only) =====

    /// <summary>
    /// Process-wide gate for the eventfd wake path. Honoured at segment
    /// creation / open time: when set, the creator allocates a pair of
    /// eventfds and serves them to cross-process openers via
    /// <c>SCM_RIGHTS</c> over a per-segment Unix domain socket;
    /// same-process openers claim the peer fd from
    /// <see cref="Synchronization.EventfdRegistry"/>.
    /// </summary>
    /// <remarks>
    /// On by default on Linux (gRFC G3: eventfds are the Linux mechanism,
    /// the futex path the fallback; Go defaults to them too).
    /// <c>SHM_EVENTFD_WAKE=0</c> selects the futex fallback.
    /// </remarks>
    internal static bool EventfdWakeEnabled =>
        OperatingSystem.IsLinux()
        && !string.Equals(Environment.GetEnvironmentVariable("SHM_EVENTFD_WAKE"), "0", StringComparison.Ordinal);

    /// <summary>
    /// The wake mechanism this segment's rings use: <c>"eventfd"</c>,
    /// <c>"futex"</c> or <c>"windows-named-event"</c> (gRFC G3: "A binding
    /// SHOULD report which mechanism a connection selected"). Stable once the
    /// connection is set up (after <see cref="FinalizeDataSegWaker"/>).
    /// </summary>
    internal string WakeMechanism =>
        OperatingSystem.IsWindows() ? "windows-named-event"
#if LINUX
        : _eventfdWaker != null ? "eventfd"
#endif
        : "futex";

#if LINUX
    /// <summary>
    /// Persists the opener-side wake-readiness flag in the segment
    /// header at offset <c>0x54</c>. Invoked by the opener BEFORE
    /// signaling <see cref="SetClientReady"/> so the creator observes
    /// a stable value when <c>WaitForClient</c> returns.
    /// </summary>
    /// <remarks>
    /// Memory ordering: the kernel <c>SetEvent</c> / <c>Write</c>(eventfd)
    /// call inside <see cref="SetClientReady"/> provides a full release
    /// barrier on the writer side, and the matching <c>WaitForEvent</c>
    /// / <c>Read</c>(eventfd) on the reader side provides an acquire
    /// barrier. <see cref="Thread.MemoryBarrier"/> is added defensively
    /// so the contract is explicit even if a future change drops the
    /// kernel hop (e.g. an in-process fast path).
    /// </remarks>
    private static void WriteOpenerWakeReady(MappedMemoryManager mem, bool ready)
    {
        var v = ready ? 1u : 0u;
        BinaryPrimitives.WriteUInt32LittleEndian(
            mem.Memory.Span[OpenerWakeReadyOffset..(OpenerWakeReadyOffset + sizeof(uint))], v);
        Thread.MemoryBarrier();
    }

    /// <summary>
    /// Reads the opener-side wake-readiness flag from the segment
    /// header. Used by the creator's <see cref="FinalizeDataSegWaker"/>
    /// after WaitForClient.
    /// </summary>
    /// <remarks>
    /// See <see cref="WriteOpenerWakeReady"/> for the
    /// release-on-write / acquire-on-read pairing.
    /// </remarks>
    private uint ReadOpenerWakeReady()
    {
        Thread.MemoryBarrier();
        return BinaryPrimitives.ReadUInt32LittleEndian(
            _memory.Span[OpenerWakeReadyOffset..(OpenerWakeReadyOffset + sizeof(uint))]);
    }

    /// <summary>
    /// Resolves the eventfd-waker peer state. Caller (dialer after
    /// connect-response, listener after Accept) invokes this AFTER the
    /// opposite side's ready signal so the value is stable. When the
    /// creator holds a waker but the opener didn't establish one
    /// (<c>OpenerWakeReady == 0</c>) the creator drops its waker so
    /// both sides converge on the futex wake path — prevents the
    /// asymmetric-wake deadlock where one side parks on read(efd)
    /// while the other only signals via futex.
    /// </summary>
    public void FinalizeDataSegWaker()
    {
        if (!_isServer) return;            // opener already published before signalling
        if (_eventfdWaker == null) return;   // we never had a waker; nothing to drop

        if (ReadOpenerWakeReady() != 0)
        {
            return; // opener has eventfd too — keep ours
        }

        DropCreatorWaker();
    }

    private void DropCreatorWaker()
    {
        // Pull the stash entry first so a stragger same-process Open
        // cannot claim a waker we are about to invalidate.
        Synchronization.EventfdRegistry.Drop(Name);

        var server = _fdPassServer;
        _fdPassServer = null;
        server?.Dispose();

        var waker = _eventfdWaker;
        _eventfdWaker = null;
        waker?.Dispose();

        // Reinstall a futex-backed sync so the rings keep working.
        RingA.ReplaceSync(RingSyncFactory.Create(Name, "A", _isServer, _memoryManager, (int)RingA.HeaderOffset));
        RingB.ReplaceSync(RingSyncFactory.Create(Name, "B", _isServer, _memoryManager, (int)RingB.HeaderOffset));
    }
#else
    /// <summary>No-op on platforms without the eventfd waker.</summary>
    public void FinalizeDataSegWaker() { }
#endif

    private static void WriteSegmentHeader(Span<byte> buffer, SegmentHeader header)
    {
        var span = buffer.Slice(0, ShmConstants.SegmentHeaderSize);
        span.Clear(); // Zero all bytes first

        // Write grpc-go-shmem compatible header (128 bytes)
        BinaryPrimitives.WriteUInt64LittleEndian(span[0x00..0x08], header.MagicValue);
        BinaryPrimitives.WriteUInt32LittleEndian(span[0x08..0x0C], header.Version);
        BinaryPrimitives.WriteUInt32LittleEndian(span[0x0C..0x10], header.Flags);
        BinaryPrimitives.WriteUInt64LittleEndian(span[0x10..0x18], header.TotalSize);
        BinaryPrimitives.WriteUInt64LittleEndian(span[0x18..0x20], header.RingAOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(span[0x20..0x28], header.RingACapacity);
        BinaryPrimitives.WriteUInt64LittleEndian(span[0x28..0x30], header.RingBOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(span[0x30..0x38], header.RingBCapacity);
        BinaryPrimitives.WriteUInt32LittleEndian(span[0x38..0x3C], header.ServerPID);
        BinaryPrimitives.WriteUInt32LittleEndian(span[0x3C..0x40], header.ClientPID);
        BinaryPrimitives.WriteUInt32LittleEndian(span[0x40..0x44], header.ServerReady);
        BinaryPrimitives.WriteUInt32LittleEndian(span[0x44..0x48], header.ClientReady);
        BinaryPrimitives.WriteUInt32LittleEndian(span[0x48..0x4C], header.Closed);
        BinaryPrimitives.WriteUInt32LittleEndian(span[0x4C..0x50], header.Pad);
        BinaryPrimitives.WriteUInt32LittleEndian(span[0x50..0x54], header.MaxStreams);
        BinaryPrimitives.WriteUInt32LittleEndian(span[0x54..0x58], header.OpenerWakeReady);
    }

    private static SegmentHeader ReadSegmentHeader(Span<byte> buffer)
    {
        var span = buffer.Slice(0, ShmConstants.SegmentHeaderSize);
        return new SegmentHeader
        {
            MagicValue = BinaryPrimitives.ReadUInt64LittleEndian(span[0x00..0x08]),
            Version = BinaryPrimitives.ReadUInt32LittleEndian(span[0x08..0x0C]),
            Flags = BinaryPrimitives.ReadUInt32LittleEndian(span[0x0C..0x10]),
            TotalSize = BinaryPrimitives.ReadUInt64LittleEndian(span[0x10..0x18]),
            RingAOffset = BinaryPrimitives.ReadUInt64LittleEndian(span[0x18..0x20]),
            RingACapacity = BinaryPrimitives.ReadUInt64LittleEndian(span[0x20..0x28]),
            RingBOffset = BinaryPrimitives.ReadUInt64LittleEndian(span[0x28..0x30]),
            RingBCapacity = BinaryPrimitives.ReadUInt64LittleEndian(span[0x30..0x38]),
            ServerPID = BinaryPrimitives.ReadUInt32LittleEndian(span[0x38..0x3C]),
            ClientPID = BinaryPrimitives.ReadUInt32LittleEndian(span[0x3C..0x40]),
            ServerReady = BinaryPrimitives.ReadUInt32LittleEndian(span[0x40..0x44]),
            ClientReady = BinaryPrimitives.ReadUInt32LittleEndian(span[0x44..0x48]),
            Closed = BinaryPrimitives.ReadUInt32LittleEndian(span[0x48..0x4C]),
            Pad = BinaryPrimitives.ReadUInt32LittleEndian(span[0x4C..0x50]),
            MaxStreams = BinaryPrimitives.ReadUInt32LittleEndian(span[0x50..0x54]),
            OpenerWakeReady = BinaryPrimitives.ReadUInt32LittleEndian(span[0x54..0x58])
        };
    }

    private static void InitializeRingHeader(Span<byte> buffer, int offset, ulong capacity)
    {
        var span = buffer.Slice(offset, ShmConstants.RingHeaderSize);
        span.Clear(); // Zero all fields
        // Write capacity at offset 0 (grpc-go-shmem layout: capacity is first field)
        BinaryPrimitives.WriteUInt64LittleEndian(span[0..8], capacity);
    }

    /// <summary>
    /// Sets the ServerReady flag and signals waiting clients.
    /// </summary>
    public void SetServerReady(bool ready)
    {
        var span = _memory.Span;
        var value = ready ? 1u : 0u;
        BinaryPrimitives.WriteUInt32LittleEndian(span[ServerReadyOffset..(ServerReadyOffset + sizeof(uint))], value);
        Flush();
        if (ready)
        {
            SignalHeaderFlagWaiters(ServerReadyOffset);
        }
    }

    /// <summary>
    /// Sets the ClientReady flag and signals waiting servers.
    /// </summary>
    public void SetClientReady(bool ready)
    {
        var span = _memory.Span;
        var value = ready ? 1u : 0u;
        BinaryPrimitives.WriteUInt32LittleEndian(span[ClientReadyOffset..(ClientReadyOffset + sizeof(uint))], value);
        Flush();
        if (ready)
        {
            SignalHeaderFlagWaiters(ClientReadyOffset);
            // Also signal the named event used by grpc-go-shmem's WaitForClient.
            // Go waits on WaitForSingleObject(named event), which is NOT woken by
            // WakeByAddressSingle. Both mechanisms are needed for cross-language compat.
            SignalClientReadyNamedEvent(Name);
        }
    }

    /// <summary>
    /// Best-effort signal of the Windows named event that Go's WaitForClient
    /// blocks on. The real readiness flag is already persisted in shared
    /// memory; this is only an optimization to wake the Go side faster.
    /// All failures are silently swallowed — matching WindowsRingSync's
    /// treatment of event access problems as non-fatal.
    /// Event name format: Local\grpc_shm_{segmentName}_clientReady
    /// </summary>
    private static void SignalClientReadyNamedEvent(string segmentName)
    {
#if WINDOWS
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var eventName = $"Local\\grpc_shm_{segmentName}_clientReady";
            using var evt = EventWaitHandle.OpenExisting(eventName);
            evt.Set();
        }
        catch
        {
            // Best-effort: named event may not exist (Go server not started,
            // or .NET-to-.NET where this event isn't used), or may be
            // inaccessible (session/ACL mismatch). The shared memory
            // clientReady flag is the authoritative signal; this wake is
            // purely an optimization.
        }
#endif
    }

    /// <summary>
    /// Checks if the server is ready.
    /// </summary>
    public bool IsServerReady()
    {
        var span = _memory.Span;
        return BinaryPrimitives.ReadUInt32LittleEndian(span[ServerReadyOffset..(ServerReadyOffset + sizeof(uint))]) != 0;
    }

    /// <summary>
    /// Checks if the client is ready.
    /// </summary>
    public bool IsClientReady()
    {
        var span = _memory.Span;
        return BinaryPrimitives.ReadUInt32LittleEndian(span[ClientReadyOffset..(ClientReadyOffset + sizeof(uint))]) != 0;
    }

    /// <summary>
    /// Waits for the server to be ready.
    /// </summary>
    public async Task WaitForServerAsync(CancellationToken cancellationToken = default)
    {
        await WaitForHeaderFlagAsync(ServerReadyOffset, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits for the client to be ready.
    /// </summary>
    public async Task WaitForClientAsync(CancellationToken cancellationToken = default)
    {
        await WaitForHeaderFlagAsync(ClientReadyOffset, cancellationToken).ConfigureAwait(false);
    }

    private async Task WaitForHeaderFlagAsync(int offset, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();

        if (IsHeaderFlagSet(offset))
        {
            return;
        }

        lock (_headerWaitSync)
        {
            ThrowIfDisposed();
            _headerWaitCount++;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);

        try
        {
            if (OperatingSystem.IsWindows())
            {
                // A dedicated thread, not a pool thread: a pending accept could
                // otherwise hold pool threads the client's setup needs
                // (finding linux-paths-02).
                await Task.Factory.StartNew(() => WaitHeaderFlagWindows(offset, linkedCts.Token), linkedCts.Token,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
                return;
            }

            if (OperatingSystem.IsLinux())
            {
                await Task.Factory.StartNew(() => WaitHeaderFlagLinux(offset, linkedCts.Token), linkedCts.Token,
                    TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
                return;
            }

            await WaitHeaderFlagPollingAsync(offset, linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            ThrowIfDisposed();
            throw;
        }
        finally
        {
            lock (_headerWaitSync)
            {
                _headerWaitCount--;
                if (_headerWaitCount == 0)
                {
                    Monitor.PulseAll(_headerWaitSync);
                }
            }
        }
    }

    private bool IsHeaderFlagSet(int offset)
    {
        var span = _memory.Span;
        return BinaryPrimitives.ReadUInt32LittleEndian(span[offset..(offset + sizeof(uint))]) != 0;
    }

    private async Task WaitHeaderFlagPollingAsync(int offset, CancellationToken cancellationToken)
    {
        while (!IsHeaderFlagSet(offset))
        {
            cancellationToken.ThrowIfCancellationRequested();
            await Task.Delay(1, cancellationToken).ConfigureAwait(false);
        }
    }

#pragma warning disable CA1822 // Instance member accessed inside platform-conditional #if block
    private unsafe void WaitHeaderFlagWindows(int offset, CancellationToken cancellationToken)
    {
#if WINDOWS
        var flagPtr = _memoryManager.GetUInt32Pointer(offset);
        if (offset == ClientReadyOffset)
        {
            // The client is another process. WaitOnAddress / WakeByAddress only
            // work within one process, so the loop below could not be woken by
            // the client and slept its full 100 ms on every connection - the bulk
            // of the ~110 ms Windows connection setup, and with accepts serial,
            // N concurrent dials took N x 100 ms. The client already sets the
            // named event Local\grpc_shm_<segment>_clientReady after setting the
            // flag (it is what a Go server waits on), so wait on that. Creating it
            // here and THEN checking the flag cannot lose a wake: if the client
            // signalled before the event existed, its flag store is already
            // visible. The 100 ms timeout stays as a backstop.
            using var clientReady = new EventWaitHandle(false, EventResetMode.ManualReset,
                $"Local\\grpc_shm_{Name}_clientReady");
            var handles = new WaitHandle[] { clientReady, cancellationToken.WaitHandle };
            while (Volatile.Read(ref *flagPtr) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                WaitHandle.WaitAny(handles, 100);
            }
            return;
        }
        while (Volatile.Read(ref *flagPtr) == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var compare = 0u;
            WaitOnAddress(flagPtr, &compare, (IntPtr)sizeof(uint), 100);
        }
#else
        throw new PlatformNotSupportedException("Windows readiness wait is not available on this platform.");
#endif
    }
#pragma warning restore CA1822

#pragma warning disable CA1822
    private unsafe void WaitHeaderFlagLinux(int offset, CancellationToken cancellationToken)
    {
#if LINUX
        var flagPtr = _memoryManager.GetUInt32Pointer(offset);
        while (Volatile.Read(ref *flagPtr) == 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            FutexWait(flagPtr, 0, 100);
        }
#else
        throw new PlatformNotSupportedException("Linux readiness wait is not available on this platform.");
#endif
    }
#pragma warning restore CA1822

    private unsafe void SignalHeaderFlagWaiters(int offset)
    {
        var flagPtr = _memoryManager.GetUInt32Pointer(offset);
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            WakeByAddressSingle(flagPtr);
            return;
        }
#endif

#if LINUX
        if (OperatingSystem.IsLinux())
        {
            FutexWake(flagPtr);
        }
#endif
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
    }

    private void CancelAndWaitForHeaderWaiters()
    {
        _disposeCts.Cancel();

        lock (_headerWaitSync)
        {
            while (_headerWaitCount != 0)
            {
                Monitor.Wait(_headerWaitSync);
            }
        }
    }

#if WINDOWS
    // Best effort: a file system without sparse files just keeps the old cost.
    private static unsafe void MakeSparse(FileStream fs)
    {
        uint returned;
        DeviceIoControl(fs.SafeFileHandle, 0x000900C4 /* FSCTL_SET_SPARSE */, null, 0, null, 0, &returned, null);
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle device, uint code,
        void* inBuffer, uint inSize, void* outBuffer, uint outSize, uint* returned, void* overlapped);

    [LibraryImport("api-ms-win-core-synch-l1-2-0.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool WaitOnAddress(void* address, void* compareAddress, IntPtr addressSize, uint milliseconds);

    [LibraryImport("api-ms-win-core-synch-l1-2-0.dll")]
    private static unsafe partial void WakeByAddressSingle(void* address);
#endif

#if LINUX
    private const int FutexWaitOp = 0;
    private const int FutexWakeOp = 1;
    private const int SysFutex = 202;

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec
    {
        public long tv_sec;
        public long tv_nsec;
    }

    [LibraryImport("libc", SetLastError = true)]
    private static unsafe partial long syscall(long number, uint* uaddr, int futex_op, uint val, Timespec* timeout, uint* uaddr2, uint val3);

    private static unsafe void FutexWait(uint* address, uint expected, int timeoutMs)
    {
        Timespec ts;
        if (timeoutMs <= 0)
        {
            ts = default;
        }
        else
        {
            ts = new Timespec
            {
                tv_sec = timeoutMs / 1000,
                tv_nsec = (timeoutMs % 1000) * 1_000_000
            };
        }

        syscall(SysFutex, address, FutexWaitOp, expected, timeoutMs <= 0 ? null : &ts, null, 0);
    }

    private static unsafe void FutexWake(uint* address)
    {
        syscall(SysFutex, address, FutexWakeOp, 1, null, null, 0);
    }
#endif

    /// <summary>
    /// Tries to delete a segment file if it exists.
    /// </summary>
    public static bool TryRemoveSegment(string name)
    {
        var filePath = GenerateSegmentPath(name);
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
                return true;
            }
        }
        catch
        {
            // Ignore errors
        }
        return false;
    }

    /// <summary>
    /// Removes all segment files whose names start with the given prefix.
    /// Useful for cleaning up stale segments left by crashed processes.
    /// </summary>
    public static int TryRemoveSegmentsByPrefix(string namePrefix)
    {
        var filePrefix = $"grpc_shm_{namePrefix}";
        var count = 0;
        try
        {
            if (OperatingSystem.IsLinux())
            {
                const string devShm = "/dev/shm";
                if (Directory.Exists(devShm))
                {
                    foreach (var file in Directory.EnumerateFiles(devShm, filePrefix + "*"))
                    {
                        try { File.Delete(file); count++; } catch { }
                    }
                }
            }
            var tempDir = Path.GetTempPath();
            foreach (var file in Directory.EnumerateFiles(tempDir, filePrefix + "*"))
            {
                try { File.Delete(file); count++; } catch { }
            }
        }
        catch { }
        return count;
    }

    /// <summary>
    /// Checks if a segment exists (checks both /dev/shm and /tmp on Linux).
    /// </summary>
    public static bool Exists(string name)
    {
        return FindExistingSegmentPath(name) != null;
    }

    /// <summary>
    /// Creates a control segment with minimal ring sizes for connection establishment.
    /// </summary>
    public static Segment CreateControlSegment(string baseName)
    {
        var ctlName = baseName + ShmConstants.ControlSegmentSuffix;

        // Endpoint ownership. A second listener on a live endpoint must fail,
        // and a crashed listener's leftovers must not block a restart.
        //
        // The listener holds an exclusive open of <control path>.owner for its
        // whole lifetime (FileShare.None: a sharing-mode exclusive open on
        // Windows, an exclusive flock on Linux); the OS releases it when the
        // process dies. This must NOT be <control path>.lock: that file is the
        // client exchange lock (gRFC G3 "Control segment"), which clients take
        // with flock / LockFileEx for each CONNECT, and a listener holding it
        // would block every client (a Go client polls it until its deadline).
        //
        // Order: own the endpoint first, then remove any stale control file,
        // then create the new one - no second listener can observe a control
        // file without the owner lock.
        var controlPath = GenerateSegmentPath(ctlName);
        FileStream ownerStream;
        try
        {
            ownerStream = new FileStream(controlPath + ".owner", OwnerOnly(FileMode.OpenOrCreate, FileShare.None));
        }
        catch (IOException)
        {
            throw new IOException(
                $"SHM endpoint '{baseName}' is held by a live server. " +
                $"Cannot create a new control segment while another instance is active.");
        }

        TryRemoveSegment(ctlName);

        Segment? segment = null;
        try
        {
            segment = Create(ctlName, ShmConstants.MinRingCapacity, 0, isControl: true);

            // The listener creates the exchange lock file with its control
            // segment (mode 0600, like the segment) and removes it at
            // shutdown, but never holds the lock itself. Raw open(2) on
            // Linux: a .NET FileStream would take flock(LOCK_SH) on it and
            // fail while a client holds the exchange lock (finding
            // linux-paths-05).
            Synchronization.ControlExchangeLock.CreateFile(
                Synchronization.ControlExchangeLock.PathFor(controlPath));
        }
        catch
        {
            segment?.Dispose();
            ReleaseOwner(ownerStream);
            throw;
        }

        segment._lockFileStream = ownerStream;
        return segment;
    }

    /// <summary>
    /// Gives up endpoint ownership. On Linux the file is unlinked before the
    /// descriptor is closed (the open descriptor keeps the flock), so no
    /// newcomer can lock this inode and then lose it to our delete. Windows
    /// cannot delete a file opened without delete sharing, so it closes first.
    /// </summary>
    private static void ReleaseOwner(FileStream ownerStream)
    {
        var path = ownerStream.Name;
        if (!OperatingSystem.IsWindows())
        {
            try { File.Delete(path); } catch { }
            try { ownerStream.Dispose(); } catch { }
        }
        else
        {
            try { ownerStream.Dispose(); } catch { }
            try { File.Delete(path); } catch { }
        }
    }

    /// <summary>
    /// Removes stale connection data segment files matching {baseName}_conn_*.
    /// Only safe to call when the corresponding control segment is known to be
    /// inactive (no live server holds it).
    /// </summary>
    internal static void TryRemoveStaleConnectionSegments(string baseName)
    {
        TryRemoveSegmentsByPrefix(baseName + "_conn_");
    }

    /// <summary>
    /// Opens a control segment for client-side connection.
    /// </summary>
    public static Segment OpenControlSegment(string baseName)
    {
        var ctlName = baseName + ShmConstants.ControlSegmentSuffix;
        return Open(ctlName, isControl: true, setupDeadline: null);
    }

    /// <summary>
    /// File options for SHM files: created with mode 0600 on Unix, atomically
    /// (gRFC G3: mappings and lock resources "SHOULD" be created 0600; they
    /// were 0666 &amp; ~umask, readable by any local user: finding
    /// linux-paths-06).
    /// </summary>
    private static FileStreamOptions OwnerOnly(FileMode mode, FileShare share)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.ReadWrite, Share = share };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        return options;
    }

    /// <summary>
    /// Unmaps the view without writing it back to the file first.
    /// MemoryMappedViewAccessor.Dispose flushes an open view (FlushViewOfFile
    /// / msync), which wrote every page the rings had touched to disk, up to
    /// both full rings (~350 ms for 2 x 64 MiB on Windows). A segment is
    /// shared memory, not storage: peers see the same pages without any
    /// flush, and nothing reads the file afterwards. Closing the view handle
    /// first makes the accessor skip its flush.
    /// </summary>
    private void ReleaseView()
    {
        _accessor.SafeMemoryMappedViewHandle.Dispose();
        _accessor.Dispose();
    }

    /// <summary>
    /// Unmaps the shared memory region without closing / cleaning up the backing file.
    /// Used by clients that need to release the mapping while the server retains ownership.
    /// </summary>
    public void UnmapWithoutClose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        CancelAndWaitForHeaderWaiters();

        RingA.Dispose();
        RingB.Dispose();
        WhenZcViewsReleased(() =>
        {
            _memoryManager.Dispose();
            ReleaseView();
            _mappedFile.Dispose();
            _disposeCts.Dispose();
            // Intentionally do NOT delete the backing file
        });
    }

    /// <summary>
    /// Runs <paramref name="unmap"/> once no zero-copy view of either ring is
    /// outstanding: now, or on the thread that releases the last one. A
    /// consumer may still be parsing a view when its connection is disposed
    /// (finding lifetimes-03); unmapping under it faulted the process.
    /// </summary>
    /// <summary>
    /// Sets the data segment's Closed flag (release store) and wakes every
    /// waiter on both rings. A control segment is never closed by a dialer.
    /// </summary>
    private void PublishSegmentClosed()
    {
        if (_isControl && !_isServer)
        {
            return;
        }
        ref var closed = ref System.Runtime.InteropServices.MemoryMarshal.AsRef<uint>(_memory.Span.Slice(0x48, sizeof(uint)));
        Volatile.Write(ref closed, 1u);
        RingA.WakeAllWaiters();
        RingB.WakeAllWaiters();
    }

    private void WhenZcViewsReleased(Action unmap)
    {
        var pending = 2;
        void OneRingDrained()
        {
            if (Interlocked.Decrement(ref pending) == 0)
            {
                unmap();
            }
        }
        RingA.WhenZcViewsReleased(OneRingDrained);
        RingB.WhenZcViewsReleased(OneRingDrained);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        CancelAndWaitForHeaderWaiters();

        // gRFC G3 shutdown order (GOAWAY was sent by the connection): ring
        // Closed by each ring's producer, then segment Closed, each followed
        // by a wake. The .NET client used to publish neither, so a server saw
        // a disposed client only at its next CONNECT's purge (finding
        // close-failure-client-never-publishes-closed).
        RingA.Close();
        RingB.Close();
        PublishSegmentClosed();
        RingA.Dispose();
        RingB.Dispose();

#if LINUX
        // Phase 2 eventfd-waker teardown (Linux only). Order matters:
        //   1. Stop the FD-pass server FIRST so no cross-process opener
        //      can dial in and receive about-to-be-EBADF descriptors.
        //   2. Close the waker (Dispose writes a wake to MyReadFd so any
        //      same-process opener parked on Read returns 0, then closes
        //      the eventfds when ownsFds=true).
        //   3. Drop the stash so a late same-process Open returns null.
        var fdPassServer = _fdPassServer;
        _fdPassServer = null;
        fdPassServer?.Dispose();

        var waker = _eventfdWaker;
        _eventfdWaker = null;
        waker?.Dispose();

        if (_isServer)
        {
            Synchronization.EventfdRegistry.Drop(Name);
        }
#endif

        WhenZcViewsReleased(UnmapAndRemoveFiles);
    }

    private void UnmapAndRemoveFiles()
    {
        _memoryManager.Dispose();
        ReleaseView();
        _mappedFile.Dispose();

        // Server cleans up the backing file
        if (_isServer && !string.IsNullOrEmpty(FilePath))
        {
            try
            {
                File.Delete(FilePath);
            }
            catch
            {
                // Best effort cleanup - file may still be in use by clients
            }
        }

        // Listener shutdown: remove the client exchange lock file (the
        // listener owns it but never holds it), then give up endpoint
        // ownership last.
        if (_lockFileStream != null)
        {
            var ownerPath = _lockFileStream.Name;
            if (ownerPath.EndsWith(".owner", StringComparison.Ordinal))
            {
                var controlPath = ownerPath[..^".owner".Length];
                try { File.Delete(Synchronization.ControlExchangeLock.PathFor(controlPath)); } catch { }
            }
            ReleaseOwner(_lockFileStream);
            _lockFileStream = null;
        }

        _disposeCts.Dispose();
    }
}
