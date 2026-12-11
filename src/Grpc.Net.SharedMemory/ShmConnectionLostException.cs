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

namespace Grpc.Net.SharedMemory;

/// <summary>
/// The connection an in-flight stream was running on is gone.
/// </summary>
/// <remarks>
/// <para>
/// It derives from <see cref="IOException"/>, which gRPC clients surface as
/// <c>StatusCode.Unavailable</c>.
/// </para>
/// <para>
/// <see cref="Unprocessed"/> follows gRFC G3 ("Stream lifecycle", "Connection
/// shutdown"): it is true only when the peer's GOAWAY declared a
/// Last-Stream-ID below this stream, which is evidence the peer never started
/// it, so a retry cannot duplicate work. A connection that fails without such
/// evidence (the peer's ring or segment closed, the peer went away) leaves the
/// outcome unknown, and unknown does not authorize a transparent retry.
/// </para>
/// </remarks>
public sealed class ShmConnectionLostException : IOException
{
    /// <summary>Creates the exception.</summary>
    public ShmConnectionLostException(string message, bool unprocessed, Exception? innerException = null)
        : base(message, innerException)
    {
        Unprocessed = unprocessed;
    }

    /// <summary>
    /// True when the peer is known not to have started the stream (its id was
    /// above the GOAWAY Last-Stream-ID); false when the outcome is unknown.
    /// </summary>
    public bool Unprocessed { get; }
}
