// HTTP/2 settings for the two configuration arms of the gRFC G3 matrix, and
// a read-back of what is actually in effect in each direction.
//
//   default  Both transports at library and framework defaults. SHM: no SHM_*
//            variable, single-stream mode only where the concurrency model
//            allows it. UDS: Kestrel and SocketsHttpHandler as shipped.
//   equal    SHM unchanged (its SHM/H2-1 profile is fixed: 32 MiB stream
//            window, connection window not enforced, frames up to 2^24-1).
//            UDS raised to the same values wherever .NET lets us. The
//            settings that cannot be raised are reported as they are; see
//            Describe().
//
// The values reported come from the objects that configure the stack
// (KestrelServerLimits after ApplyKestrel, a SocketsHttpHandler after
// NewUdsHandler, ShmConstants) rather than from a table of intended values,
// so a setting that silently failed to apply shows up in results.json.

using System.Net.Http;
using System.Net.Sockets;
using Grpc.Net.SharedMemory;
using Microsoft.AspNetCore.Server.Kestrel.Core;

static class Http2Parity
{
    public const string ArmDefault = "default";
    public const string ArmEqual = "equal";

    /// <summary>SHM/H2-1 profile stream window, which UDS is raised to in the equal arm.</summary>
    public const int EqualStreamWindow = 32 * 1024 * 1024;
    public const int MaxFramePayload24 = (1 << 24) - 1;
    public const int MaxConcurrentStreams = 100;

    // SocketsHttpHandler's process-wide flow-control settings. Both are read
    // once, when System.Net.Http's GlobalHttpSettings initialises, so they
    // must be applied before the first handler is created.
    const string MaxStreamWindowEnv = "DOTNET_SYSTEM_NET_HTTP_SOCKETSHTTPHANDLER_FLOWCONTROL_MAXSTREAMWINDOWSIZE";
    const string DisableDynamicWindowSwitch = "System.Net.SocketsHttpHandler.Http2FlowControl.DisableDynamicWindowSizing";

    // SocketsHttpHandler constants that have no API (dotnet/runtime
    // release/10.0, System.Net.Http/.../SocketsHttpHandler/Http2Connection.cs):
    // ConnectionWindowSize = 64 MiB; frames sent are always FrameHeader.
    // MaxPayloadLength = 16384, and no SETTINGS_MAX_FRAME_SIZE is advertised,
    // so the server may not send larger frames either.
    const int SocketsClientConnectionWindow = 64 * 1024 * 1024;
    const int SocketsMaxFrame = 16384;
    const int SocketsDefaultMaxStreamWindow = 16 * 1024 * 1024;

    public static bool IsArm(string? arm) => arm is ArmDefault or ArmEqual;

    /// <summary>
    /// Process-wide settings. Call before any HTTP object is created, in both
    /// the client and the server process.
    /// </summary>
    public static void ApplyProcessSettings(string arm)
    {
        if (arm != ArmEqual)
        {
            return;
        }
        Environment.SetEnvironmentVariable(MaxStreamWindowEnv, EqualStreamWindow.ToString(System.Globalization.CultureInfo.InvariantCulture));
        // A fixed 32 MiB window, as SHM has: no BDP growth and no RTT PINGs
        // (SHM sends none).
        AppContext.SetSwitch(DisableDynamicWindowSwitch, true);
    }

    public static void ApplyKestrel(KestrelServerLimits limits, string arm)
    {
        if (arm != ArmEqual)
        {
            return; // Kestrel defaults, including MaxStreamsPerConnection = 100.
        }
        limits.Http2.InitialStreamWindowSize = EqualStreamWindow;
        limits.Http2.InitialConnectionWindowSize = int.MaxValue;
        // Lets the client send frames up to 2^24-1. SocketsHttpHandler never
        // does (it always sends 16 KiB), so this changes nothing on the wire;
        // set for completeness and reported as such.
        limits.Http2.MaxFrameSize = MaxFramePayload24;
        limits.Http2.MaxStreamsPerConnection = MaxConcurrentStreams;
        // SHM uses no HPACK dynamic table.
        limits.Http2.HeaderTableSize = 0;
    }

    public static SocketsHttpHandler NewUdsHandler(string socketPath, string arm)
    {
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = async (ctx, ct) =>
            {
                var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await sock.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct).ConfigureAwait(false);
                return new NetworkStream(sock, ownsSocket: true);
            },
            // One connection per handler, so a "client" is one connection.
            EnableMultipleHttp2Connections = false,
        };
        if (arm == ArmEqual)
        {
            // Throws ArgumentOutOfRangeException if the process-wide maximum
            // was not raised first: a misconfiguration fails loudly.
            handler.InitialHttp2StreamWindowSize = EqualStreamWindow;
        }
        return handler;
    }

    /// <summary>
    /// Effective HTTP/2 settings per direction for one transport, as reported
    /// in each run.
    /// </summary>
    public static Dictionary<string, object?> Describe(string transport, string arm, ulong shmRingBytes)
    {
        if (transport == "shm")
        {
            // Largest DATA payload the writer emits: min(ring/3, 2^24-1, fair cap).
            long frame = Math.Min((long)(shmRingBytes / 3), MaxFramePayload24);
            if (ShmConstants.FairMaxFramePayload < frame) frame = ShmConstants.FairMaxFramePayload;
            var dir = new Dictionary<string, object?>
            {
                ["stream_window"] = ShmConstants.InitialWindowSize,
                ["connection_window"] = int.MaxValue,
                ["max_frame"] = frame,
            };
            return new Dictionary<string, object?>
            {
                ["client_to_server"] = dir,
                ["server_to_client"] = new Dictionary<string, object?>(dir),
                ["max_concurrent_streams_per_connection"] = MaxConcurrentStreams,
                ["hpack_dynamic_table"] = 0,
                ["notes"] = "SHM/H2-1 profile values; nothing is negotiated, each peer applies them. " +
                            "The connection window is not enforced (the ring provides back-pressure). " +
                            "The receiver also grants credit for a whole message once its length prefix is read.",
            };
        }

        // UDS: Kestrel server, SocketsHttpHandler client.
        var kestrel = new KestrelServerLimits();
        ApplyKestrel(kestrel, arm);
        using var probe = NewUdsHandler("unused", arm);
        bool dynamicDisabled = AppContext.TryGetSwitch(DisableDynamicWindowSwitch, out var sw) && sw;
        int maxStreamWindow = int.TryParse(Environment.GetEnvironmentVariable(MaxStreamWindowEnv), out var m)
            ? Math.Max(m, 65535) : SocketsDefaultMaxStreamWindow;

        return new Dictionary<string, object?>
        {
            // Request direction: the client sends, Kestrel's windows apply.
            ["client_to_server"] = new Dictionary<string, object?>
            {
                ["stream_window"] = kestrel.Http2.InitialStreamWindowSize,
                ["connection_window"] = kestrel.Http2.InitialConnectionWindowSize,
                ["max_frame"] = SocketsMaxFrame,
            },
            // Response direction: Kestrel sends, the client's windows apply.
            ["server_to_client"] = new Dictionary<string, object?>
            {
                ["stream_window"] = probe.InitialHttp2StreamWindowSize,
                ["stream_window_grows_to"] = dynamicDisabled ? probe.InitialHttp2StreamWindowSize : maxStreamWindow,
                ["connection_window"] = SocketsClientConnectionWindow,
                ["max_frame"] = Math.Min(SocketsMaxFrame, kestrel.Http2.MaxFrameSize),
            },
            ["max_concurrent_streams_per_connection"] = kestrel.Http2.MaxStreamsPerConnection,
            ["hpack_dynamic_table"] = kestrel.Http2.HeaderTableSize,
            ["kestrel_max_frame_size_setting"] = kestrel.Http2.MaxFrameSize,
            ["client_dynamic_window_sizing"] = !dynamicDisabled,
            ["notes"] = "Not configurable in .NET: SocketsHttpHandler always sends 16 KiB DATA frames and " +
                        "advertises no SETTINGS_MAX_FRAME_SIZE, so Kestrel sends 16 KiB too; the client's " +
                        "connection receive window is a fixed 64 MiB. Window-update thresholds differ from SHM.",
        };
    }
}
