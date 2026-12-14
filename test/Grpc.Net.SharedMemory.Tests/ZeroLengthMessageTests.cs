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

using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using NUnit.Framework;

namespace Grpc.Net.SharedMemory.Tests;

/// <summary>
/// Zero-length messages (gRFC G3: "A zero-length message is not an
/// end-of-stream indication."). A protobuf message whose fields are all
/// defaults - <c>google.protobuf.Empty</c>, <c>Int32Value { Value = 0 }</c> -
/// serializes to 0 bytes; it is still a message and must arrive as one, in
/// both directions, in unary and streaming calls, on single-stream and
/// multiplexed connections. The client used to drop such a message, so an
/// empty unary response failed with "Failed to deserialize response message".
/// </summary>
[TestFixture]
public class ZeroLengthMessageTests
{
    private static readonly Marshaller<Int32Value> s_marshaller =
        Marshallers.Create(m => m.ToByteArray(), Int32Value.Parser.ParseFrom);
    private static readonly Marshaller<Empty> s_emptyMarshaller =
        Marshallers.Create(m => m.ToByteArray(), Empty.Parser.ParseFrom);

    private static readonly Method<Int32Value, Int32Value> s_unary =
        new(MethodType.Unary, "test.Zero", "Unary", s_marshaller, s_marshaller);
    private static readonly Method<Empty, Empty> s_unaryEmpty =
        new(MethodType.Unary, "test.Zero", "UnaryEmpty", s_emptyMarshaller, s_emptyMarshaller);
    private static readonly Method<Int32Value, Int32Value> s_duplex =
        new(MethodType.DuplexStreaming, "test.Zero", "Duplex", s_marshaller, s_marshaller);
    private static readonly Method<Int32Value, Int32Value> s_serverStream =
        new(MethodType.ServerStreaming, "test.Zero", "ServerStream", s_marshaller, s_marshaller);
    private static readonly Method<Int32Value, Int32Value> s_clientStream =
        new(MethodType.ClientStreaming, "test.Zero", "ClientStream", s_marshaller, s_marshaller);

    [TestCase(true)]
    [TestCase(false)]
    [CancelAfter(30_000)]
    public async Task Unary_EmptyRequestAndEmptyResponse(bool singleStream)
    {
        await using var env = await Env.StartAsync(singleStream);

        var response = await env.Invoker.AsyncUnaryCall(s_unaryEmpty, null, Options(), new Empty()).ResponseAsync;

        Assert.That(response, Is.Not.Null);
        Assert.That(env.UnaryEmptyRequests, Is.EqualTo(1), "The server must receive the empty request.");
    }

    [TestCase(true, 0, 0)]
    [TestCase(true, 0, 9)]
    [TestCase(true, 9, 0)]
    [TestCase(false, 0, 0)]
    [TestCase(false, 0, 9)]
    [TestCase(false, 9, 0)]
    [CancelAfter(30_000)]
    public async Task Unary_ZeroLengthInEitherDirection(bool singleStream, int request, int response)
    {
        await using var env = await Env.StartAsync(singleStream);

        // The x-response header tells the handler what to answer, so either
        // direction can carry the zero-length (Value = 0) message.
        var call = env.Invoker.AsyncUnaryCall(s_unary, null,
            Options(new Metadata { { "x-response", response.ToString() } }), new Int32Value { Value = request });
        var reply = await call.ResponseAsync;

        Assert.That(reply.Value, Is.EqualTo(response));
        Assert.That(env.LastUnaryRequest, Is.EqualTo(request));
    }

    [TestCase(true)]
    [TestCase(false)]
    [CancelAfter(30_000)]
    public async Task Duplex_ZeroLengthMessagesInBothDirections(bool singleStream)
    {
        await using var env = await Env.StartAsync(singleStream);
        int[] sent = [0, 5, 0, 0, 7, 0];

        using var call = env.Invoker.AsyncDuplexStreamingCall(s_duplex, null, Options());
        var received = new List<int>();
        foreach (var v in sent)
        {
            await call.RequestStream.WriteAsync(new Int32Value { Value = v });
            Assert.That(await call.ResponseStream.MoveNext(CancellationToken.None), Is.True,
                $"Response {received.Count} missing (sent {v}).");
            received.Add(call.ResponseStream.Current.Value);
        }
        await call.RequestStream.CompleteAsync();
        Assert.That(await call.ResponseStream.MoveNext(CancellationToken.None), Is.False);

        Assert.That(received, Is.EqualTo(sent));
        Assert.That(env.DuplexReceived, Is.EqualTo(sent), "The server must see every request message.");
    }

    [TestCase(true)]
    [TestCase(false)]
    [CancelAfter(30_000)]
    public async Task ServerStreaming_OnlyZeroLengthResponses(bool singleStream)
    {
        await using var env = await Env.StartAsync(singleStream);

        using var call = env.Invoker.AsyncServerStreamingCall(s_serverStream, null, Options(), new Int32Value { Value = 3 });
        var received = new List<int>();
        while (await call.ResponseStream.MoveNext(CancellationToken.None))
        {
            received.Add(call.ResponseStream.Current.Value);
        }

        Assert.That(received, Is.EqualTo(new[] { 0, 0, 0 }));
    }

    [TestCase(true)]
    [TestCase(false)]
    [CancelAfter(30_000)]
    public async Task ClientStreaming_OnlyZeroLengthRequests(bool singleStream)
    {
        await using var env = await Env.StartAsync(singleStream);

        using var call = env.Invoker.AsyncClientStreamingCall(s_clientStream, null, Options());
        for (var i = 0; i < 4; i++)
        {
            await call.RequestStream.WriteAsync(new Int32Value());
        }
        await call.RequestStream.CompleteAsync();
        var reply = await call.ResponseAsync;

        Assert.That(reply.Value, Is.EqualTo(4), "The server must count four (empty) request messages.");
    }

    private static CallOptions Options(Metadata? headers = null) =>
        new(headers, deadline: DateTime.UtcNow.AddSeconds(20));

    private sealed class Env : IAsyncDisposable
    {
        public required ShmGrpcServer Server { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public required Task ServerTask { get; init; }
        public required ShmControlHandler Handler { get; init; }
        public required GrpcChannel Channel { get; init; }
        public CallInvoker Invoker => Channel.CreateCallInvoker();
        public int UnaryEmptyRequests;
        public int LastUnaryRequest = -1;
        public List<int> DuplexReceived { get; } = new();

        public static async Task<Env> StartAsync(bool singleStream)
        {
            var name = $"zero_{Guid.NewGuid():N}";
            var server = new ShmGrpcServer(name, singleStreamMode: singleStream);
            Env? env = null;
            server.MapUnary<Empty, Empty>("/test.Zero/UnaryEmpty", (req, _) =>
            {
                Interlocked.Increment(ref env!.UnaryEmptyRequests);
                return Task.FromResult(new Empty());
            });
            server.MapUnary<Int32Value, Int32Value>("/test.Zero/Unary", (req, ctx) =>
            {
                env!.LastUnaryRequest = req.Value;
                var want = int.Parse(ctx.RequestHeaders.GetValue("x-response") ?? "0");
                return Task.FromResult(new Int32Value { Value = want });
            });
            server.MapDuplexStreaming<Int32Value, Int32Value>("/test.Zero/Duplex", async (requests, responses, _) =>
            {
                while (await requests.MoveNext())
                {
                    lock (env!.DuplexReceived) env.DuplexReceived.Add(requests.Current.Value);
                    await responses.WriteAsync(new Int32Value { Value = requests.Current.Value });
                }
            });
            server.MapServerStreaming<Int32Value, Int32Value>("/test.Zero/ServerStream", async (req, responses, _) =>
            {
                for (var i = 0; i < req.Value; i++)
                {
                    await responses.WriteAsync(new Int32Value());
                }
            });
            server.MapClientStreaming<Int32Value, Int32Value>("/test.Zero/ClientStream", async (requests, _) =>
            {
                var n = 0;
                while (await requests.MoveNext())
                {
                    n++;
                }
                return new Int32Value { Value = n };
            });

            var cts = new CancellationTokenSource();
            var serverTask = Task.Run(() => server.RunAsync(cts.Token));
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (true)
            {
                try
                {
                    using var _ = Segment.OpenControlSegment(name);
                    break;
                }
                catch (FileNotFoundException) when (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(10);
                }
            }

            var handler = new ShmControlHandler(name, new ShmClientTransportOptions
            {
                SingleStreamMode = singleStream,
                ConnectTimeout = TimeSpan.FromSeconds(10),
            });
            var channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions
            {
                HttpHandler = handler,
                DisposeHttpClient = false,
            });
            env = new Env { Server = server, Cts = cts, ServerTask = serverTask, Handler = handler, Channel = channel };
            return env;
        }

        public async ValueTask DisposeAsync()
        {
            Channel.Dispose();
            Handler.Dispose();
            Cts.Cancel();
            try { await ServerTask.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }
            await Server.DisposeAsync();
            Cts.Dispose();
        }
    }
}
