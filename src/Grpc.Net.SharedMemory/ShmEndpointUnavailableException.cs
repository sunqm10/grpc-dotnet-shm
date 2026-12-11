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
/// No shared memory server is listening on the endpoint. Derives from
/// <see cref="IOException"/>, which gRPC clients report as
/// <c>StatusCode.Unavailable</c> (as for a refused TCP connection).
/// </summary>
public sealed class ShmEndpointUnavailableException : IOException
{
    /// <summary>Creates the exception.</summary>
    public ShmEndpointUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
