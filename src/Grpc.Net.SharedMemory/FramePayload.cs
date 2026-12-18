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

using System.Buffers;

namespace Grpc.Net.SharedMemory;

/// <summary>
/// Frame payload wrapper that owns a pooled buffer.
/// Call <see cref="Release"/> to return the buffer to the pool.
/// </summary>
public readonly struct FramePayload
{
    public static readonly FramePayload Empty = new(ReadOnlyMemory<byte>.Empty, null);

    private readonly byte[]? _pooledBuffer;

    // Speculative zero copy: the view of ring memory (null otherwise).
    private readonly ZcView? _zc;
    private readonly ReadOnlyMemory<byte> _memory;

    /// <summary>
    /// The payload bytes. For a zero-copy view, the first access marks the
    /// view as in use: from then on it stays a view of ring memory until
    /// <see cref="Release"/>. A view nobody has accessed may be copied out by
    /// the reader so it stops pinning the ring (see <see cref="ZcView"/>).
    /// </summary>
    public ReadOnlyMemory<byte> Memory => _zc is { } zc ? zc.Claim() : _memory;

    public int Length => _memory.Length;

    /// <summary>
    /// True if this payload is a speculative zero-copy view of ring memory
    /// (versus a pool-backed copy). Used by upper-layer multi-frame
    /// assemblers to decide whether to chain segments (preserving ZC) or
    /// copy into a contiguous buffer (compressed-message path needs that).
    /// </summary>
    public bool IsSpeculativeZeroCopy => _zc != null;

    /// <summary>
    /// Round-7 PR-B object passthrough: when this payload carries a HEADERS
    /// or TRAILERS frame whose HPACK block was decoded directly to a
    /// <see cref="HeadersV1"/> / <see cref="TrailersV1"/> by the H2 codec,
    /// the decoded object is stashed here so upper-layer consumers can
    /// skip the redundant <c>HeadersV1.Encode</c> &#x2192; bytes &#x2192;
    /// <c>HeadersV1.Decode</c> round-trip. <see langword="null"/> for all
    /// other frame types (DATA, control frames) and for HEADERS frames
    /// that took the byte-fallback path.
    /// </summary>
    public object? DecodedHeader { get; }

    private FramePayload(ReadOnlyMemory<byte> memory, byte[]? pooledBuffer,
        ZcView? zc = null, object? decodedHeader = null)
    {
        _memory = memory;
        _pooledBuffer = pooledBuffer;
        _zc = zc;
        DecodedHeader = decodedHeader;
    }

    public static FramePayload FromPooled(byte[] buffer, int length)
    {
        return new FramePayload(buffer.AsMemory(0, length), buffer);
    }

    /// <summary>
    /// Round-7 PR-B: creates a payload that carries an already-decoded
    /// <see cref="HeadersV1"/> or <see cref="TrailersV1"/> instead of
    /// serialized bytes. Used by the H2 codec read path to hand the
    /// decoded object directly to the upper layer, eliminating the
    /// <c>Encode</c>-then-<c>Decode</c> round-trip the byte path requires.
    /// The returned payload has empty <see cref="Memory"/>; consumers MUST
    /// check <see cref="DecodedHeader"/> first for HEADERS / TRAILERS
    /// frame types before reading bytes.
    /// </summary>
    internal static FramePayload FromDecodedHeader(object decodedHeader)
    {
        return new FramePayload(ReadOnlyMemory<byte>.Empty, null, decodedHeader: decodedHeader);
    }

    /// <summary>
    /// Creates a speculative zero-copy payload over ring memory held by the
    /// ring's active hold. The caller has already added
    /// <paramref name="reservedBytes"/> to
    /// <see cref="ShmRing.SpeculativeReservedBytes"/>; <see cref="Release"/>
    /// gives them back. Reader thread only.
    /// </summary>
    internal static FramePayload FromRingMemorySpeculative(ReadOnlyMemory<byte> memory, ShmRing ring, int reservedBytes)
    {
        return new FramePayload(memory, null, zc: ring.CreateZcView(memory, reservedBytes));
    }

    /// <summary>
    /// Returns the pooled buffer, or gives a zero-copy view's ring bytes back.
    /// Idempotent for zero-copy views.
    /// </summary>
    public void Release()
    {
        if (_pooledBuffer != null)
        {
            ArrayPool<byte>.Shared.Return(_pooledBuffer);
        }
        _zc?.Release();
    }
}

/// <summary>
/// A zero-copy view of ring memory under the ring's active hold.
/// </summary>
/// <remarks>
/// <para>
/// States: <b>untouched</b> (handed out, nobody has read its bytes),
/// <b>in use</b> (a consumer read <see cref="FramePayload.Memory"/>),
/// <b>copied</b> (the reader copied an untouched view out and gave its ring
/// bytes back), <b>released</b>.
/// </para>
/// <para>
/// A view that is never consumed (a response queued for a call nobody reads
/// any more, a stream that was reset) used to keep the hold, and with it the
/// shared read index of the whole connection, forever (finding
/// lifetimes-06). The reader copies untouched views out when it has waited
/// <see cref="ShmRing.ZcIdleDetachAfter"/> for data with a hold active: the
/// copy is taken while the hold still protects the bytes, and the state CAS
/// decides between the reader and a consumer that starts at the same moment.
/// A consumer that already started keeps the view; it releases it when done.
/// </para>
/// <para>
/// Every view counts toward <see cref="ShmRing.OutstandingZcViews"/> until it
/// is copied or released; the segment is unmapped only after that reaches
/// zero (finding lifetimes-03).
/// </para>
/// </remarks>
internal sealed class ZcView
{
    private const int Untouched = 0;
    private const int InUse = 1;
    private const int Copied = 2;
    private const int Released = 3;

    private readonly ShmRing _ring;
    private readonly ReadOnlyMemory<byte> _view;
    private byte[]? _copy;
    private int _state;

    internal ZcView(ShmRing ring, ReadOnlyMemory<byte> view, int reservedBytes, ulong anchor)
    {
        _ring = ring;
        _view = view;
        ReservedBytes = reservedBytes;
        Anchor = anchor;
    }

    internal int ReservedBytes { get; }

    /// <summary>The hold this view belongs to.</summary>
    internal ulong Anchor { get; }

    internal bool IsUntouched => Volatile.Read(ref _state) == Untouched;

    /// <summary>The view's bytes, marking it in use on first access.</summary>
    internal ReadOnlyMemory<byte> Claim()
    {
        var state = Volatile.Read(ref _state);
        if (state == Untouched)
        {
            state = Interlocked.CompareExchange(ref _state, InUse, Untouched);
            if (state == Untouched)
            {
                return _view;
            }
        }
        return state switch
        {
            InUse => _view,
            Copied when _copy is { } copy => copy.AsMemory(0, _view.Length),
            _ => _view, // after Release: as before, a stale view (a caller bug)
        };
    }

    internal void Release()
    {
        switch (Interlocked.Exchange(ref _state, Released))
        {
            case Untouched:
            case InUse:
                _ring.ReleaseZcView(this);
                break;
            case Copied:
                var copy = _copy;
                _copy = null;
                if (copy != null)
                {
                    ArrayPool<byte>.Shared.Return(copy);
                }
                break;
        }
    }

    /// <summary>
    /// Copies an untouched view out of the ring and gives its ring bytes back.
    /// Called by the reader thread (or the disposer after the reader exited)
    /// while the hold still protects the bytes.
    /// </summary>
    internal bool TryDetach()
    {
        if (Volatile.Read(ref _state) != Untouched)
        {
            return false;
        }
        var copy = ArrayPool<byte>.Shared.Rent(Math.Max(1, _view.Length));
        _view.Span.CopyTo(copy);
        _copy = copy;
        if (Interlocked.CompareExchange(ref _state, Copied, Untouched) != Untouched)
        {
            _copy = null;
            ArrayPool<byte>.Shared.Return(copy);
            return false;
        }
        _ring.ReleaseZcView(this);
        return true;
    }
}
