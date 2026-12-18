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

using System.Diagnostics;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;

namespace Grpc.Net.SharedMemory.Tests;

/// <summary>
/// Entry point of this test assembly when it is launched as a child process.
/// </summary>
/// <remarks>
/// <c>SHM_INITIAL_WINDOW</c> and <c>SHM_FAIR_MAX_FRAME</c> are read once into
/// <c>static readonly</c> fields when <see cref="ShmConstants"/> initialises,
/// so a test cannot switch flow-control profile inside the test host process.
/// <see cref="FlowControlProfileTests"/> therefore re-launches this assembly
/// with the variables set and runs one scenario here. Exit code 0 is success;
/// anything else is a failure whose reason is on stdout. Under the test host
/// this Main is never called.
/// </remarks>
public static class FlowControlProfileScenarios
{
    public const string ScenarioArg = "--shm-scenario";

    public const int ExitOk = 0;
    public const int ExitFailed = 1;
    public const int ExitHung = 2;
    public const int ExitCrashed = 3;
    public const int ExitWrongProfile = 4;

    public static int Main(string[] args)
    {
        var i = Array.IndexOf(args, ScenarioArg);
        if (i < 0 || i + 1 >= args.Length)
        {
            return ExitOk;
        }

        Exception? escaped = null;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Console.WriteLine($"UNHANDLED {e.ExceptionObject}");
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            escaped ??= e.Exception;
            Console.WriteLine($"UNOBSERVED {e.Exception}");
        };

        int rc;
        try
        {
            var options = ParseOptions(args, i + 2);
            s_serverInChildProcess = Bool(options, "server-process");
            Console.WriteLine($"PROFILE window={ShmConstants.InitialWindowSize} fairMaxFrame={ShmConstants.FairMaxFramePayload} ringSpin={ShmConstants.RingSpinIterationsOverride}");
            if (options.TryGetValue("expect-window", out var w) && ShmConstants.InitialWindowSize != int.Parse(w))
            {
                Console.WriteLine($"FAIL profile not applied: window {ShmConstants.InitialWindowSize}, expected {w}");
                return ExitWrongProfile;
            }

            rc = args[i + 1] switch
            {
                "concurrent-unary" => ConcurrentUnaryAsync(options).GetAwaiter().GetResult(),
                "dispose-midflight" => DisposeMidflightAsync(options).GetAwaiter().GetResult(),
                "dial" => DialAsync(options).GetAwaiter().GetResult(),
                "server-stream-early-return" => ServerStreamEarlyReturnAsync(options).GetAwaiter().GetResult(),
                "duplex-sequence" => DuplexSequenceAsync(options).GetAwaiter().GetResult(),
                "serve" => ServeAsync(options).GetAwaiter().GetResult(),
                "duplex-heavy" => DuplexHeavyAsync(options).GetAwaiter().GetResult(),
                "profile" => ExitOk, // just the PROFILE line
                var other => throw new ArgumentException($"unknown scenario '{other}'"),
            };
        }
        catch (Exception ex)
        {
            Console.WriteLine($"FAIL scenario threw {ex}");
            return ExitCrashed;
        }

        // Surface exceptions that escaped onto finalizer-observed tasks.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        if (rc == ExitOk && escaped != null)
        {
            Console.WriteLine($"FAIL unobserved task exception: {escaped.GetBaseException().Message}");
            return ExitFailed;
        }
        return rc;
    }

    private static Dictionary<string, string> ParseOptions(string[] args, int start)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var k = start; k + 1 < args.Length; k += 2)
        {
            d[args[k].TrimStart('-')] = args[k + 1];
        }
        return d;
    }

    private static int Int(Dictionary<string, string> o, string key, int fallback) =>
        o.TryGetValue(key, out var v) ? int.Parse(v) : fallback;

    private static bool Bool(Dictionary<string, string> o, string key) =>
        o.TryGetValue(key, out var v) && bool.Parse(v);

    private static readonly Marshaller<BytesValue> s_marshaller =
        Marshallers.Create<BytesValue>(m => m.ToByteArray(), b => BytesValue.Parser.ParseFrom(b));

    private static readonly Method<BytesValue, BytesValue> s_echo =
        new(MethodType.Unary, "test.FlowControlProfile", "Echo", s_marshaller, s_marshaller);

    private static readonly Method<BytesValue, BytesValue> s_stream =
        new(MethodType.ServerStreaming, "test.FlowControlProfile", "Stream", s_marshaller, s_marshaller);

    private static readonly Method<BytesValue, BytesValue> s_duplex =
        new(MethodType.DuplexStreaming, "test.FlowControlProfile", "Duplex", s_marshaller, s_marshaller);

    internal sealed class Endpoint : IAsyncDisposable
    {
        public required string Name { get; init; }
        public required ShmGrpcServer Server { get; init; }
        public required CancellationTokenSource ServerCts { get; init; }
        public required Task ServerTask { get; init; }

        /// <summary>The server's own process (--server-process), if any.</summary>
        public ServerProcess? Child { get; init; }

        private int _disposed;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }
            if (Child != null)
            {
                await Child.DisposeAsync();
                return;
            }
            ServerCts.Cancel();
            try { await ServerTask.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            await Server.DisposeAsync();
            ServerCts.Dispose();
            Segment.TryRemoveSegment(Name);
            Segment.TryRemoveSegment(Name + "_ctl");
        }
    }

    private static bool s_serverInChildProcess;

    internal static async Task<Endpoint> StartServerAsync(bool singleStream)
    {
        var name = $"fcprofile_{Guid.NewGuid():N}";
        Segment.TryRemoveSegment(name);
        Segment.TryRemoveSegment(name + "_ctl");
        if (s_serverInChildProcess)
        {
            // The server in a process of its own, with this process's
            // environment: the client then receives the eventfd pair over
            // SCM_RIGHTS, as separate deployments do.
            var child = await ServerProcess.StartAsync(name, singleStream);
            return new Endpoint
            {
                Name = name, Server = null!, ServerCts = new CancellationTokenSource(),
                ServerTask = Task.CompletedTask, Child = child,
            };
        }
        var (server, cts, task) = StartServer(name, singleStream, maxStreams: 100);
        await WaitForControlSegmentAsync(name);
        return new Endpoint { Name = name, Server = server, ServerCts = cts, ServerTask = task };
    }

    internal static (ShmGrpcServer Server, CancellationTokenSource Cts, Task Task) StartServer(string name, bool singleStream, uint maxStreams)
    {
        var server = new ShmGrpcServer(name, maxStreams: maxStreams, singleStreamMode: singleStream,
            maxReceiveMessageSize: 64 * 1024 * 1024);
        server.MapUnary<BytesValue, BytesValue>("/test.FlowControlProfile/Echo",
            (req, _) => Task.FromResult(new BytesValue { Value = req.Value }));
        // Request: 8 bytes, count and size (big endian). Writes count messages
        // of size bytes, each starting with its index, and returns at once:
        // the sends are fire-and-forget, so the handler finishes (and its
        // stream is disposed) long before they are all on the wire.
        server.MapServerStreaming<BytesValue, BytesValue>("/test.FlowControlProfile/Stream", async (req, writer, _) =>
        {
            var count = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(req.Value.Span);
            var size = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(req.Value.Span.Slice(4));
            for (var k = 0; k < count; k++)
            {
                var bytes = Payload(size, k).Value.ToByteArray();
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes, k);
                await writer.WriteAsync(new BytesValue { Value = ByteString.CopyFrom(bytes) });
            }
        });
        server.MapDuplexStreaming<BytesValue, BytesValue>("/test.FlowControlProfile/Duplex", async (requests, writer, _) =>
        {
            await foreach (var r in requests.ReadAllAsync())
            {
                await writer.WriteAsync(new BytesValue { Value = r.Value });
            }
        });
        var cts = new CancellationTokenSource();
        var task = Task.Run(() => server.RunAsync(cts.Token));
        return (server, cts, task);
    }

    internal static async Task WaitForControlSegmentAsync(string name)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            try
            {
                using var _ = Segment.OpenControlSegment(name);
                return;
            }
            catch (Exception ex) when ((ex is FileNotFoundException || ex is InvalidDataException) && DateTime.UtcNow < deadline)
            {
                // Not created yet, or created but not yet sized.
                await Task.Delay(10);
            }
        }
    }

    /// <summary>
    /// Hosts the test server in this process for another process to call:
    /// prints READY once listening; on a "wake" line prints
    /// "WAKE m1,m2,..." (each server connection's wake mechanism); stops on
    /// end of input or a "stop" line.
    /// </summary>
    private static async Task<int> ServeAsync(Dictionary<string, string> o)
    {
        var name = o["segment"];
        var (server, cts, task) = StartServer(name, Bool(o, "single-stream"), (uint)Int(o, "max-streams", 100));
        await WaitForControlSegmentAsync(name);
        Console.WriteLine("READY");
        string? line;
        while ((line = await Task.Run(Console.ReadLine)) != null && line != "stop")
        {
            if (line == "wake")
            {
                Console.WriteLine("WAKE " + string.Join(",", ServerWakeMechanisms(server)));
            }
        }
        cts.Cancel();
        try { await task.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
        await server.DisposeAsync();
        Console.WriteLine("STOPPED");
        return ExitOk;
    }

    internal static IEnumerable<string> ServerWakeMechanisms(ShmGrpcServer server)
    {
        const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var listener = typeof(ShmGrpcServer).GetField("_listener", F)!.GetValue(server);
        if (listener == null) return Array.Empty<string>();
        var map = (System.Collections.Concurrent.ConcurrentDictionary<string, ShmConnection>)
            listener.GetType().GetField("_activeConnections", F)!.GetValue(listener)!;
        return map.Values.Select(c => c.WakeMechanism).ToList();
    }

    /// <summary>A test server running in a child process (the "serve" scenario).</summary>
    internal sealed class ServerProcess : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly System.Threading.Channels.Channel<string> _lines =
            System.Threading.Channels.Channel.CreateUnbounded<string>();

        private ServerProcess(Process process)
        {
            _process = process;
            _process.OutputDataReceived += (_, e) =>
            {
                if (e.Data != null) _lines.Writer.TryWrite(e.Data);
            };
        }

        public static async Task<ServerProcess> StartAsync(string segment, bool singleStream, int maxStreams = 100)
        {
            var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH");
            if (string.IsNullOrEmpty(host) || !File.Exists(host))
            {
                host = Process.GetCurrentProcess().MainModule?.FileName ?? "dotnet";
            }
            var psi = new ProcessStartInfo(host)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
            };
            foreach (var a in new[] { "exec", typeof(FlowControlProfileScenarios).Assembly.Location, ScenarioArg, "serve",
                "--segment", segment, "--single-stream", singleStream.ToString(), "--max-streams", maxStreams.ToString() })
            {
                psi.ArgumentList.Add(a);
            }
            var server = new ServerProcess(Process.Start(psi)!);
            server._process.BeginOutputReadLine();
            await server.ExpectAsync("READY", TimeSpan.FromSeconds(30));
            return server;
        }

        private async Task<string> ExpectAsync(string prefix, TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            while (true)
            {
                var line = await _lines.Reader.ReadAsync(cts.Token);
                if (line.StartsWith(prefix, StringComparison.Ordinal)) return line;
            }
        }

        /// <summary>The wake mechanism of each of the server's connections.</summary>
        public async Task<string[]> WakeMechanismsAsync()
        {
            await _process.StandardInput.WriteLineAsync("wake");
            await _process.StandardInput.FlushAsync();
            var line = await ExpectAsync("WAKE", TimeSpan.FromSeconds(10));
            return line.Length > 5 ? line.Substring(5).Split(',', StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();
        }

        /// <summary>Shuts the server down in order (GOAWAY, then close) and waits for it.</summary>
        public async Task StopAsync()
        {
            try
            {
                await _process.StandardInput.WriteLineAsync("stop");
                await _process.StandardInput.FlushAsync();
            }
            catch { /* already gone */ }
            try { await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
            catch (TimeoutException) { _process.Kill(entireProcessTree: true); }
        }

        public async ValueTask DisposeAsync()
        {
            if (!_process.HasExited) await StopAsync();
            _process.Dispose();
        }
    }

    private static (ShmControlHandler Handler, GrpcChannel Channel) Connect(string name, bool singleStream, int maxConnections = 0, ulong ringCapacity = 64 * 1024 * 1024)
    {
        var handler = new ShmControlHandler(name, new ShmClientTransportOptions
        {
            SingleStreamMode = singleStream,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            MaxConnectionCount = maxConnections,
            RingCapacity = ringCapacity,
        });
        var channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
        {
            HttpHandler = handler,
            DisposeHttpClient = false,
            MaxReceiveMessageSize = 64 * 1024 * 1024,
            MaxSendMessageSize = 64 * 1024 * 1024,
        });
        return (handler, channel);
    }

    private static BytesValue Payload(int size, int seed)
    {
        var bytes = new byte[size];
        for (var k = 0; k < size; k++)
        {
            bytes[k] = (byte)(k * 31 + seed);
        }
        return new BytesValue { Value = ByteString.CopyFrom(bytes) };
    }

    /// <summary>
    /// Opens N independent clients (each its own handler and connection) to an
    /// existing server segment at the same moment, makes one call on each, and
    /// prints every client's data segment name. Used by the concurrent-dial
    /// tests to hammer one control segment from several processes at once.
    /// </summary>
    internal static async Task<int> DialAsync(Dictionary<string, string> o)
    {
        var segment = o["segment"];
        var clients = Int(o, "clients", 8);
        var startAt = o.TryGetValue("start-at-ms", out var sa) ? long.Parse(sa) : 0;
        var names = await DialConcurrentlyAsync(segment, clients, startAt);
        foreach (var n in names)
        {
            Console.WriteLine($"SEGMENT {n}");
        }
        Console.WriteLine($"OK clients={clients}");
        return ExitOk;
    }

    /// <summary>
    /// Dials <paramref name="clients"/> separate handlers concurrently (after
    /// waiting until <paramref name="startAtUnixMs"/> if given), one unary call
    /// each, and returns the data segment name each one was bound to.
    /// </summary>
    internal static async Task<List<string>> DialConcurrentlyAsync(string segment, int clients, long startAtUnixMs = 0)
    {
        var handlers = new List<ShmControlHandler>();
        var channels = new List<GrpcChannel>();
        try
        {
            for (var i = 0; i < clients; i++)
            {
                var (handler, channel) = Connect(segment, singleStream: false);
                handlers.Add(handler);
                channels.Add(channel);
            }
            var wait = startAtUnixMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (wait > 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(wait));
            }
            var request = Payload(64, 1);
            await Task.WhenAll(channels.Select(c => Task.Run(async () =>
            {
                var response = await c.CreateCallInvoker()
                    .AsyncUnaryCall(s_echo, null, new CallOptions(deadline: DateTime.UtcNow.AddSeconds(60)), request).ResponseAsync;
                if (!response.Value.Span.SequenceEqual(request.Value.Span))
                {
                    throw new InvalidOperationException("echo mismatch");
                }
            })));
            return handlers.Select(BoundSegmentName).ToList();
        }
        finally
        {
            foreach (var c in channels) c.Dispose();
            foreach (var h in handlers) h.Dispose();
        }
    }

    /// <summary>Name of the data segment a (pooled) handler's connection is bound to.</summary>
    private static string BoundSegmentName(ShmControlHandler handler)
    {
        const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        static object? Get(object o, string name) =>
            (object?)o.GetType().GetField(name, F)?.GetValue(o) ?? o.GetType().GetProperty(name, F)?.GetValue(o);
        var pool = Get(handler, "_pool") ?? throw new InvalidOperationException("no pool");
        var first = ((System.Collections.IEnumerable)Get(pool, "_connections")!).Cast<object>().Single();
        var connection = Get(first, "_connection")!;
        return (string)Get(connection, "Name")!;
    }

    /// <summary>
    /// N concurrent unary echo calls of one size on one connection, for a fixed
    /// time. Every response must arrive within the per-call timeout and match
    /// the request byte for byte.
    /// </summary>
    private static async Task<int> ConcurrentUnaryAsync(Dictionary<string, string> o)
    {
        var singleStream = Bool(o, "single-stream");
        var concurrency = Int(o, "concurrency", 8);
        var size = Int(o, "payload", 64 * 1024);
        var seconds = Int(o, "seconds", 5);
        var minCalls = Int(o, "min-calls", 1);
        var callTimeout = TimeSpan.FromSeconds(Int(o, "call-timeout-s", 10));

        await using var endpoint = await StartServerAsync(singleStream);
        var (handler, channel) = Connect(endpoint.Name, singleStream, Int(o, "max-connections", 0));
        using var _h = handler;
        using var _c = channel;
        var invoker = channel.CreateCallInvoker();

        // Stream-slot races: a caller handed a connection that had no free
        // slot after all (thrown and retried inside the client).
        long capacityRetries = 0;
        AppDomain.CurrentDomain.FirstChanceException += (_, e) =>
        {
            if (e.Exception is ShmStreamCapacityExceededException)
                Interlocked.Increment(ref capacityRetries);
        };

        var stop = Stopwatch.StartNew();
        long calls = 0;
        string? failure = null;
        var workers = Enumerable.Range(0, concurrency).Select(worker => Task.Run(async () =>
        {
            var request = Payload(size, worker);
            do
            {
                try
                {
                    var call = invoker.AsyncUnaryCall(s_echo, null, new CallOptions(), request);
                    var response = await call.ResponseAsync.WaitAsync(callTimeout);
                    if (!response.Value.Span.SequenceEqual(request.Value.Span))
                    {
                        failure ??= $"worker {worker}: response of {response.Value.Length} bytes does not match the {size}-byte request";
                        return;
                    }
                    Interlocked.Increment(ref calls);
                }
                catch (TimeoutException)
                {
                    failure ??= $"worker {worker}: call did not complete within {callTimeout.TotalSeconds:0} s";
                    return;
                }
                catch (Exception ex)
                {
                    failure ??= $"worker {worker}: {ex.GetType().Name}: {ex.Message}";
                    return;
                }
            }
            while (failure == null && stop.Elapsed.TotalSeconds < seconds);
        })).ToArray();

        var all = Task.WhenAll(workers);
        if (await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(seconds) + callTimeout * 2)) != all)
        {
            Console.WriteLine($"FAIL hung: workers still running after {seconds} s + 2 call timeouts; {calls} calls done");
            return ExitHung;
        }
        if (failure != null)
        {
            Console.WriteLine($"FAIL {failure}; {calls} calls succeeded first");
            return ExitFailed;
        }
        if (calls < minCalls)
        {
            Console.WriteLine($"FAIL only {calls} calls completed, expected at least {minCalls}");
            return ExitFailed;
        }
        Console.WriteLine($"OK calls={calls} capacityRetries={Interlocked.Read(ref capacityRetries)}");
        return ExitOk;
    }

    /// <summary>
    /// One server-streaming call whose handler writes --count messages of
    /// --payload bytes fire-and-forget and returns. Every message must arrive,
    /// in order, before an OK status.
    /// </summary>
    private static async Task<int> ServerStreamEarlyReturnAsync(Dictionary<string, string> o)
    {
        var singleStream = Bool(o, "single-stream");
        var count = Int(o, "count", 200);
        var size = Int(o, "payload", 32 * 1024);
        var timeout = TimeSpan.FromSeconds(Int(o, "call-timeout-s", 30));

        await using var endpoint = await StartServerAsync(singleStream);
        var (handler, channel) = Connect(endpoint.Name, singleStream);
        using var _h = handler;
        using var _c = channel;
        var request = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(request, count);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(request.AsSpan(4), size);
        using var call = channel.CreateCallInvoker().AsyncServerStreamingCall(s_stream, null,
            new CallOptions(deadline: DateTime.UtcNow + timeout), new BytesValue { Value = ByteString.CopyFrom(request) });
        var received = 0;
        try
        {
            while (await call.ResponseStream.MoveNext(CancellationToken.None))
            {
                var m = call.ResponseStream.Current.Value.Span;
                var index = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(m);
                if (index != received || m.Length != size)
                {
                    Console.WriteLine($"FAIL message {received}: got index {index}, {m.Length} bytes");
                    return ExitFailed;
                }
                received++;
            }
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.DeadlineExceeded)
        {
            Console.WriteLine($"FAIL hung after {received} of {count} messages");
            return ExitHung;
        }
        if (call.GetStatus().StatusCode != StatusCode.OK || received != count)
        {
            Console.WriteLine($"FAIL status {call.GetStatus().StatusCode} after {received} of {count} messages");
            return ExitFailed;
        }
        Console.WriteLine($"OK messages={received}");
        return ExitOk;
    }

    /// <summary>
    /// --concurrency duplex calls on one connection with a small ring
    /// (--ring-bytes), each echoing messages that alternate between --sizes,
    /// for --seconds. Readers and writers of both sides wait at the same time
    /// (the writers on ring space): a lost wake shows up as a call that stops.
    /// </summary>
    private static async Task<int> DuplexHeavyAsync(Dictionary<string, string> o)
    {
        var concurrency = Int(o, "concurrency", 32);
        var sizes = o["sizes"].Split(',').Select(int.Parse).ToArray();
        var seconds = Int(o, "seconds", 5);
        var ring = (ulong)Int(o, "ring-bytes", 1024 * 1024);
        var stall = TimeSpan.FromSeconds(Int(o, "call-timeout-s", 10));

        await using var endpoint = await StartServerAsync(singleStream: false);
        var (handler, channel) = Connect(endpoint.Name, singleStream: false, maxConnections: 1, ringCapacity: ring);
        using var _h = handler;
        using var _c = channel;
        var invoker = channel.CreateCallInvoker();
        var stop = Stopwatch.StartNew();
        long echoes = 0;
        string? failure = null;
        var workers = Enumerable.Range(0, concurrency).Select(w => Task.Run(async () =>
        {
            using var call = invoker.AsyncDuplexStreamingCall(s_duplex, null, new CallOptions());
            for (var k = 0; failure == null && stop.Elapsed.TotalSeconds < seconds; k++)
            {
                var m = Payload(sizes[(k + w) % sizes.Length], k);
                try
                {
                    await call.RequestStream.WriteAsync(m).WaitAsync(stall);
                    if (!await call.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(stall))
                    {
                        failure ??= $"call {w}: ended early";
                        return;
                    }
                }
                catch (TimeoutException)
                {
                    failure ??= $"call {w}: stalled on message {k} ({m.Value.Length} bytes) for {stall.TotalSeconds:0} s";
                    return;
                }
                if (call.ResponseStream.Current.Value.Length != m.Value.Length)
                {
                    failure ??= $"call {w}: echo {k} has the wrong size";
                    return;
                }
                Interlocked.Increment(ref echoes);
            }
            await call.RequestStream.CompleteAsync();
        })).ToArray();
        var all = Task.WhenAll(workers);
        if (await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(seconds) + stall * 2)) != all)
        {
            Console.WriteLine($"FAIL hung: {echoes} echoes done, {failure}");
            return ExitHung;
        }
        if (failure != null)
        {
            Console.WriteLine($"FAIL {failure}; {echoes} echoes done");
            return ExitHung;
        }
        Console.WriteLine($"OK echoes={echoes}");
        return ExitOk;
    }

    /// <summary>
    /// One duplex call echoing messages of the sizes in --sizes (comma
    /// separated), one at a time. Each echo must arrive within the timeout.
    /// </summary>
    private static async Task<int> DuplexSequenceAsync(Dictionary<string, string> o)
    {
        var singleStream = Bool(o, "single-stream");
        var sizes = o["sizes"].Split(',').Select(int.Parse).ToArray();
        var timeout = TimeSpan.FromSeconds(Int(o, "call-timeout-s", 15));

        await using var endpoint = await StartServerAsync(singleStream);
        var (handler, channel) = Connect(endpoint.Name, singleStream);
        using var _h = handler;
        using var _c = channel;
        using var call = channel.CreateCallInvoker().AsyncDuplexStreamingCall(s_duplex, null, new CallOptions());
        for (var k = 0; k < sizes.Length; k++)
        {
            var message = Payload(sizes[k], k);
            try
            {
                await call.RequestStream.WriteAsync(message).WaitAsync(timeout);
                if (!await call.ResponseStream.MoveNext(CancellationToken.None).WaitAsync(timeout))
                {
                    Console.WriteLine($"FAIL stream ended before echo {k}");
                    return ExitFailed;
                }
            }
            catch (TimeoutException)
            {
                Console.WriteLine($"FAIL hung on message {k} ({sizes[k]} bytes) after {string.Join(",", sizes.Take(k))}");
                return ExitHung;
            }
            if (!call.ResponseStream.Current.Value.Span.SequenceEqual(message.Value.Span))
            {
                Console.WriteLine($"FAIL echo {k} differs");
                return ExitFailed;
            }
        }
        await call.RequestStream.CompleteAsync();
        Console.WriteLine($"OK messages={sizes.Length}");
        return ExitOk;
    }

    // Diagnostic only (FCPROFILE_DIAG=1): where are stuck callers waiting?
    private static void DumpClientState(ShmControlHandler handler)
    {
        const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.Instance
            | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        static object? Get(object o, string name) =>
            (object?)o.GetType().GetField(name, F)?.GetValue(o) ?? o.GetType().GetProperty(name, F)?.GetValue(o);
        var conns = new List<object>();
        if (Get(handler, "_directConnection") is { } direct) conns.Add(direct);
        if (Get(handler, "_pool") is { } pool && Get(pool, "_connections") is System.Collections.IEnumerable list)
        {
            foreach (var pc in list) { if (Get(pc!, "_connection") is { } c) conns.Add(c); }
        }
        Console.WriteLine($"DIAG connections={conns.Count}");
        foreach (var c in conns)
        {
            var w = Get(c, "_frameWriter");
            var tx = (ShmRing?)Get(c, "TxRing");
            var rx = (ShmRing?)Get(c, "RxRing");
            Console.WriteLine($"DIAG conn closed={Get(c, "IsClosed")} disposed={Get(c, "_disposed")} active={Get(c, "ActiveStreamCount")} " +
                $"txClosed={tx?.IsClosed} rxClosed={rx?.IsClosed}");
            if (w != null)
            {
                Console.WriteLine($"DIAG writer completed={Get(w, "_completed")} lease={Get(w, "_inlineWriterActive")} " +
                    $"deferred={Get(w, "_deferredCount")} queue={(Get(w, "_queue") as System.Collections.ICollection)?.Count} " +
                    $"task={(Get(w, "_writerTask") as Task)?.Status}");
            }
        }
    }

    /// <summary>
    /// Repeatedly tears a connection down while N concurrent large unary calls
    /// are in flight. Every in-flight call must finish (success or an
    /// RpcException) within a bound: a call that never finishes means a
    /// sender was left parked on a completion signal nobody will set.
    /// </summary>
    private static async Task<int> DisposeMidflightAsync(Dictionary<string, string> o)
    {
        var singleStream = Bool(o, "single-stream");
        var concurrency = Int(o, "concurrency", 8);
        var size = Int(o, "payload", 64 * 1024);
        var iterations = Int(o, "iterations", 40);
        var settle = TimeSpan.FromSeconds(Int(o, "settle-s", 15));
        var rng = new Random(Int(o, "seed", 12345));
        var requirePeerCloseDetection = Bool(o, "require-peer-close-detection");
        var peerGrace = TimeSpan.FromMilliseconds(Int(o, "peer-grace-ms", 500));

        long completed = 0, failedAsExpected = 0;
        string? wrongStatus = null;
        for (var iter = 0; iter < iterations; iter++)
        {
            var endpoint = await StartServerAsync(singleStream);
            var (handler, channel) = Connect(endpoint.Name, singleStream);
            var invoker = channel.CreateCallInvoker();
            using var stopCalls = new CancellationTokenSource();
            var serverClose = iter % 2 == 1;

            var workers = Enumerable.Range(0, concurrency).Select(worker => Task.Run(async () =>
            {
                var request = Payload(size, worker);
                while (!stopCalls.IsCancellationRequested)
                {
                    try
                    {
                        await invoker.AsyncUnaryCall(s_echo, null, new CallOptions(), request).ResponseAsync;
                        Interlocked.Increment(ref completed);
                    }
                    catch (Exception ex) when (ex is RpcException or ObjectDisposedException
                        or OperationCanceledException or InvalidOperationException or IOException
                        or HttpRequestException)
                    {
                        // The connection is being torn down under the call.
                        Interlocked.Increment(ref failedAsExpected);
                        // When the server goes away on its own, a call must fail
                        // as Unavailable (connection lost), not hang, not Internal.
                        if (requirePeerCloseDetection && serverClose
                            && !(ex is RpcException { StatusCode: StatusCode.Unavailable }))
                        {
                            wrongStatus ??= $"{ex.GetType().Name}: {ex.Message}" +
                                (Environment.GetEnvironmentVariable("FCPROFILE_DIAG") == "1" ? "\n" + ex : "");
                        }
                        return;
                    }
                }
            })).ToArray();

            // Let traffic build up so the writer has queued and parked frames,
            // then close: client side on even iterations, server side on odd.
            await Task.Delay(rng.Next(20, 250));
            var teardown = serverClose
                ? endpoint.DisposeAsync().AsTask()
                : Task.Run(() => { handler.Dispose(); });
            stopCalls.Cancel();

            var all = Task.WhenAll(workers.Append(teardown));
            if (serverClose)
            {
                // Optionally require the client to notice the server going away
                // on its own. Otherwise release it with a local Dispose, which
                // must free every caller it has parked.
                if (!requirePeerCloseDetection && await Task.WhenAny(all, Task.Delay(peerGrace)) != all)
                {
                    handler.Dispose();
                }
            }
            if (await Task.WhenAny(all, Task.Delay(settle)) != all)
            {
                var stuck = workers.Count(t => !t.IsCompleted);
                if (Environment.GetEnvironmentVariable("FCPROFILE_DIAG") == "1")
                {
                    DumpClientState(handler);
                }
                Console.WriteLine($"FAIL hung: iteration {iter} ({(serverClose ? "server" : "client")} close" +
                    $"{(serverClose && !requirePeerCloseDetection ? ", then client Dispose" : "")}): " +
                    $"{stuck} of {concurrency} callers and teardown={(teardown.IsCompleted ? "done" : "stuck")} " +
                    $"still running after {settle.TotalSeconds:0} s");
                return ExitHung;
            }
            if (teardown.IsFaulted)
            {
                Console.WriteLine($"FAIL teardown threw in iteration {iter}: {teardown.Exception!.GetBaseException()}");
                return ExitFailed;
            }

            channel.Dispose();
            handler.Dispose();
            await endpoint.DisposeAsync();
        }

        if (wrongStatus != null)
        {
            Console.WriteLine($"FAIL a call ended with something other than Unavailable after the server went away: {wrongStatus}");
            return ExitFailed;
        }
        Console.WriteLine($"OK iterations={iterations} completedCalls={completed} abortedCalls={failedAsExpected}");
        return ExitOk;
    }
}
