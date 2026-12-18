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

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime;
using Common;
using Grpc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace GrpcAspNetCoreServer;

public class Program
{
    public static void Main(string[] args)
    {
        // --shmSegmentName selects the shared memory transport. It bypasses the
        // generic host and Kestrel entirely: ShmGrpcServer is a standalone
        // listener, so going through ConfigureKestrel would only add a stray TCP
        // listener alongside it. Service methods are mapped by hand because
        // MapGrpcService routes through ASP.NET Core endpoints, which the shared
        // memory server does not use.
        var shmSegmentName = GetArg(args, "--shmSegmentName");
        if (!string.IsNullOrEmpty(shmSegmentName))
        {
            int? maxMessageSize = int.TryParse(GetArg(args, "--maxMessageSize"), out var max) ? max : null;
            var singleStream = args.Contains("--shmSingleStream", StringComparer.OrdinalIgnoreCase);
            // Opt-in ring size; unset keeps the library default (64 MiB). A
            // client asking for less gets min(client, server).
            ulong? ringBytes = ulong.TryParse(GetArg(args, "--shmRingBytes"), out var rb) ? rb : null;
            RunSharedMemoryServerAsync(shmSegmentName!, maxMessageSize, singleStream, ringBytes).GetAwaiter().GetResult();
            return;
        }

        CreateHostBuilder(args).Build().Run();
    }

    private static string? GetArg(string[] args, string name)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase) &&
                i + 1 < args.Length)
            {
                return args[i + 1];
            }
        }
        return null;
    }

    private static async Task RunSharedMemoryServerAsync(string segmentName, int? maxMessageSize, bool singleStream, ulong? ringBytes)
    {
        // Both the data segment and its control segment must be removed, before
        // and after: leaving "<name>_ctl" behind leaks it.
        Grpc.Net.SharedMemory.Segment.TryRemoveSegment(segmentName);
        Grpc.Net.SharedMemory.Segment.TryRemoveSegment(segmentName + "_ctl");

        var service = new BenchmarkServiceImpl();
        // Same opt-in limit as the Kestrel path (Startup.ConfigureServices), so
        // the two transports reject or accept exactly the same messages.
        // singleStream is opt-in (--shmSingleStream); both peers must enable it
        // for the connection to negotiate it. Off is the library default.
        await using var server = new Grpc.Net.SharedMemory.ShmGrpcServer(segmentName,
            ringCapacity: ringBytes ?? 64UL * 1024 * 1024,
            singleStreamMode: singleStream,
            maxReceiveMessageSize: maxMessageSize ?? 4 * 1024 * 1024,
            maxSendMessageSize: maxMessageSize ?? int.MaxValue);

        const string prefix = "/grpc.testing.BenchmarkService/";
        server
            .MapUnary<SimpleRequest, SimpleResponse>(
                prefix + "UnaryCall",
                (request, context) => service.UnaryCall(request, context))
            .MapDuplexStreaming<SimpleRequest, SimpleResponse>(
                prefix + "StreamingCall",
                (requestStream, responseStream, context) => service.StreamingCall(requestStream, responseStream, context))
            .MapClientStreaming<SimpleRequest, SimpleResponse>(
                prefix + "StreamingFromClient",
                (requestStream, context) => service.StreamingFromClient(requestStream, context))
            .MapServerStreaming<SimpleRequest, SimpleResponse>(
                prefix + "StreamingFromServer",
                (request, responseStream, context) => service.StreamingFromServer(request, responseStream, context))
            .MapDuplexStreaming<SimpleRequest, SimpleResponse>(
                prefix + "StreamingBothWays",
                (requestStream, responseStream, context) => service.StreamingBothWays(requestStream, responseStream, context));

        using var shutdown = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };

        // For run_official_harness.py: REFUSED_STREAM frames this server has
        // sent, printed at start and whenever the count changes (polled every
        // 250 ms; "n/a" if the transport has no such counter).
        _ = Task.Run(async () =>
        {
            long? last = null;
            var first = true;
            while (!shutdown.IsCancellationRequested)
            {
                var now = ShmCounters.RefusedStreamsSent();
                if (first || now != last)
                {
                    Console.WriteLine($"SHM refused streams sent: {ShmCounters.Format(now)}");
                    first = false;
                    last = now;
                }
                try
                {
                    await Task.Delay(250, shutdown.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        });

        try
        {
            await server.RunAsync(shutdown.Token);
        }
        catch (OperationCanceledException)
        {
            // Expected on Ctrl-C.
        }
        finally
        {
            Grpc.Net.SharedMemory.Segment.TryRemoveSegment(segmentName);
            Grpc.Net.SharedMemory.Segment.TryRemoveSegment(segmentName + "_ctl");
        }
    }

    [UnconditionalSuppressMessage("AotAnalysis", "IL3050:RequiresDynamicCode",
        Justification = "DependencyInjection only used with safe types.")]
    public static IHostBuilder CreateHostBuilder(string[] args)
    {
        var runtimeVersion = typeof(object).GetTypeInfo().Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "Unknown";
        var isServerGC = GCSettings.IsServerGC;
        var processorCount = Environment.ProcessorCount;

        Console.WriteLine();
        Console.WriteLine("ASP.NET Core gRPC Benchmarks");
        Console.WriteLine("----------------------------");
        Console.WriteLine($"Args: {string.Join(' ', args)}");
        Console.WriteLine($"Current directory: {Directory.GetCurrentDirectory()}");
        Console.WriteLine($"WebHostBuilder loading from: {AppContext.BaseDirectory}");
        Console.WriteLine($"NetCoreAppVersion: {runtimeVersion}");
        Console.WriteLine($"{nameof(GCSettings.IsServerGC)}: {isServerGC}");
        Console.WriteLine($"{nameof(Environment.ProcessorCount)}: {processorCount}");

        var config = new ConfigurationBuilder()
            .AddJsonFile("hosting.json", optional: true)
            .AddEnvironmentVariables(prefix: "ASPNETCORE_")
            .AddCommandLine(args)
            .Build();

        var hostBuilder = Host.CreateDefaultBuilder(args)
            .ConfigureWebHostDefaults(webBuilder =>
            {
                webBuilder.UseContentRoot(Directory.GetCurrentDirectory());
                webBuilder.UseConfiguration(config);
                webBuilder.UseStartup<Startup>();

                webBuilder.ConfigureKestrel((context, options) =>
                {
                    var endPoint = config.CreateIPEndPoint();
                    var udsFileName = config["udsFileName"];
                    var namedPipeName = config["namedPipeName"];

                    if (!string.IsNullOrEmpty(udsFileName))
                    {
                        var socketPath = ResolveUdsPath(udsFileName);
                        if (File.Exists(socketPath))
                        {
                            File.Delete(socketPath);
                        }

                        Console.WriteLine($"Socket path: {socketPath}");

                        options.ListenUnixSocket(socketPath, listenOptions =>
                        {
                            ConfigureListenOptions(listenOptions, config, endPoint);
                        });
                    }
                    else if (!string.IsNullOrEmpty(namedPipeName))
                    {
                        Console.WriteLine($"Named pipe name: {namedPipeName}");
                        options.ListenNamedPipe(namedPipeName, listenOptions =>
                        {
                            ConfigureListenOptions(listenOptions, config, endPoint);
                        });
                    }
                    else
                    {
                        // ListenAnyIP will work with IPv4 and IPv6.
                        // Chosen over Listen+IPAddress.Loopback, which would have a 2 second delay when
                        // creating a connection on a local Windows machine.
                        options.ListenAnyIP(endPoint.Port, listenOptions =>
                        {
                            ConfigureListenOptions(listenOptions, config, endPoint);
                        });
                    }

                    // Other gRPC servers don't include a server header
                    options.AddServerHeader = false;

                    // Opt-in HTTP/2 limits (--h2StreamWindow, --h2ConnectionWindow,
                    // --h2MaxFrameSize, --h2MaxStreams, --h2HeaderTableSize), used
                    // to raise UDS to the shared memory transport's settings for a
                    // like-for-like comparison. Unset keeps Kestrel's defaults.
                    var h2 = options.Limits.Http2;
                    if (int.TryParse(config["h2StreamWindow"], out var sw)) h2.InitialStreamWindowSize = sw;
                    if (int.TryParse(config["h2ConnectionWindow"], out var cw)) h2.InitialConnectionWindowSize = cw;
                    if (int.TryParse(config["h2MaxFrameSize"], out var mf)) h2.MaxFrameSize = mf;
                    if (int.TryParse(config["h2MaxStreams"], out var ms)) h2.MaxStreamsPerConnection = ms;
                    if (int.TryParse(config["h2HeaderTableSize"], out var ht)) h2.HeaderTableSize = ht;
                    Console.WriteLine($"Kestrel HTTP/2 limits: stream_window={h2.InitialStreamWindowSize} " +
                        $"connection_window={h2.InitialConnectionWindowSize} max_frame_size={h2.MaxFrameSize} " +
                        $"max_streams={h2.MaxStreamsPerConnection} header_table_size={h2.HeaderTableSize}");
                });

                webBuilder.UseSockets(options =>
                {
                    options.WaitForDataBeforeAllocatingBuffer = false;
                    // gRFC G3 benchmarks: accept queue for 1000 clients
                    // dialing at once. Kestrel's default 512 overflowed at
                    // c1000 on Linux (connect: EAGAIN); the kernel caps it at
                    // net.core.somaxconn, which is also what Go listens with.
                    options.Backlog = 4096;
                });
            })
            .ConfigureLogging(loggerFactory =>
            {
                loggerFactory.ClearProviders();

                if (Enum.TryParse<LogLevel>(config["LogLevel"], out var logLevel) && logLevel != LogLevel.None)
                {
                    Console.WriteLine($"Console Logging enabled with level '{logLevel}'");

                    loggerFactory.AddSimpleConsole(o => o.TimestampFormat = "ss.ffff ")
                                 .SetMinimumLevel(logLevel);
                }
            })
            .UseDefaultServiceProvider((context, options) =>
            {
                options.ValidateScopes = context.HostingEnvironment.IsDevelopment();
            });

        return hostBuilder;
    }

    private static string ResolveUdsPath(string udsFileName) => Path.Combine(Path.GetTempPath(), udsFileName);

    private static void ConfigureListenOptions(ListenOptions listenOptions, IConfigurationRoot config, System.Net.IPEndPoint endPoint)
    {
        var basePath = Path.GetDirectoryName(AppContext.BaseDirectory);
        var certPath = Path.Combine(basePath!, "Certs", "server1.pfx");

        var protocol = config["protocol"] ?? "";
        bool.TryParse(config["enableCertAuth"], out var enableCertAuth);

        Console.WriteLine($"Address: {endPoint.Address}:{endPoint.Port}, Protocol: {protocol}");
        Console.WriteLine($"Certificate authentication: {enableCertAuth}");

        if (protocol.Equals("h2", StringComparison.OrdinalIgnoreCase))
        {
            listenOptions.Protocols = HttpProtocols.Http1AndHttp2;

            listenOptions.UseHttps(certPath, "1111", httpsOptions =>
            {
                if (enableCertAuth)
                {
                    httpsOptions.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
                    httpsOptions.AllowAnyClientCertificate();
                }
            });
        }
        else if (protocol.Equals("h3", StringComparison.OrdinalIgnoreCase))
        {
            listenOptions.Protocols = HttpProtocols.Http1AndHttp2AndHttp3;

            listenOptions.UseHttps(certPath, "1111", httpsOptions =>
            {
                if (enableCertAuth)
                {
                    httpsOptions.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
                    httpsOptions.AllowAnyClientCertificate();
                }
            });
        }
        else if (protocol.Equals("h2c", StringComparison.OrdinalIgnoreCase))
        {
            listenOptions.Protocols = HttpProtocols.Http2;
        }
        else if (protocol.Equals("http1", StringComparison.OrdinalIgnoreCase))
        {
            listenOptions.Protocols = HttpProtocols.Http1;
        }
        else
        {
            throw new InvalidOperationException($"Unexpected protocol: {protocol}");
        }
    }
}
