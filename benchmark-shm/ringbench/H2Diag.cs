// Diagnostic only: HTTP/2 frame trail for investigating stalled UDS calls.
// Enabled by RINGBENCH_H2DIAG_DIR=<directory>; off otherwise, with no cost.
//
// Client: SocketsHttpHandler's internal event source (frame headers,
// window updates) into a ring buffer. Server: Kestrel's HTTP/2 trace log into
// a ring buffer. Each process rewrites <dir>/<role>_<pid>.log every second
// with its last entries, so after a stall the files show where each side
// stopped, even if the process is later killed.

using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using System.Globalization;
using Microsoft.Extensions.Logging;

static class H2Diag
{
    const int Capacity = 20000;
    static readonly ConcurrentQueue<string> s_ring = new();
    static Timer? s_timer;
    static ClientListener? s_listener;

    public static string? Dir => Environment.GetEnvironmentVariable("RINGBENCH_H2DIAG_DIR");
    public static readonly bool Enabled = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RINGBENCH_H2DIAG_DIR"));

    // Call counters: client calls started/completed, server unary handler
    // invocations. Compared after a stall they show which side holds the call.
    public static long ClientStarted, ClientCompleted, ServerHandled;

    // Per-stream history, removed when the stream completes, so what remains
    // after a stall is the history of exactly the streams that never finished.
    static readonly ConcurrentDictionary<int, ConcurrentQueue<string>> s_open = new();
    static readonly System.Text.RegularExpressions.Regex s_clientStream = new(@"^\S+ \| \S+ \| (\d+) \|");
    static readonly System.Text.RegularExpressions.Regex s_serverStream = new(@"stream ID (\d+) ");

    public static void Add(string line)
    {
        var stamped = $"{DateTime.UtcNow:HH:mm:ss.ffffff} T{Environment.CurrentManagedThreadId} {line}";
        s_ring.Enqueue(stamped);
        while (s_ring.Count > Capacity && s_ring.TryDequeue(out _)) { }

        var m = s_clientStream.Match(line.Substring(line.IndexOf(' ') + 1));
        if (!m.Success) m = s_serverStream.Match(line);
        if (m.Success && int.TryParse(m.Groups[1].Value, out var id) && id > 0)
        {
            if (line.Contains("Stream complete", StringComparison.Ordinal)
                || (line.Contains("sending HEADERS", StringComparison.Ordinal) && line.Contains("END_STREAM", StringComparison.Ordinal)))
            {
                s_open.TryRemove(id, out _);
                return;
            }
            var q = s_open.GetOrAdd(id, _ => new ConcurrentQueue<string>());
            q.Enqueue(stamped);
            while (q.Count > 60 && q.TryDequeue(out _)) { }
        }
    }

    static void StartFlush(string role)
    {
        var path = Path.Combine(Dir!, $"{role}_{Environment.ProcessId}.log");
        var openPath = Path.Combine(Dir!, $"{role}_open_{Environment.ProcessId}.log");
        s_timer = new Timer(_ =>
        {
            try
            {
                File.WriteAllLines(path, s_ring.ToArray());
                File.WriteAllText(Path.Combine(Dir!, $"{role}_counters_{Environment.ProcessId}.txt"),
                    $"{DateTime.UtcNow:HH:mm:ss.fff} client_started={Interlocked.Read(ref ClientStarted)} " +
                    $"client_completed={Interlocked.Read(ref ClientCompleted)} server_handled={Interlocked.Read(ref ServerHandled)}");
                File.WriteAllLines(openPath, s_open.OrderBy(kv => kv.Key)
                    .SelectMany(kv => new[] { $"=== stream {kv.Key}" }.Concat(kv.Value)));
            }
            catch { }
        }, null, 1000, 1000);
    }

    public static void StartClient()
    {
        if (!Enabled) return;
        Directory.CreateDirectory(Dir!);
        s_listener = new ClientListener();
        StartFlush("client");
    }

    public static void StartServer(ILoggingBuilder logging)
    {
        if (!Enabled) return;
        Directory.CreateDirectory(Dir!);
        logging.AddProvider(new RingLoggerProvider());
        logging.AddFilter("Microsoft.AspNetCore.Server.Kestrel", LogLevel.Trace);
        StartFlush("server");
    }

    sealed class ClientListener : EventListener
    {
        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name is "Private.InternalDiagnostics.System.Net.Http" or "Private.InternalDiagnostics.System.Net.Sockets")
                EnableEvents(source, EventLevel.Verbose, EventKeywords.All);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (e.Payload is null) return;
            Add($"{e.EventName} " + string.Join(" | ", e.Payload.Select(p => Convert.ToString(p, CultureInfo.InvariantCulture))));
        }
    }

    sealed class RingLoggerProvider : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new RingLogger(categoryName);
        public void Dispose() { }
    }

    sealed class RingLogger(string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Add($"{category.Split('.').Last()} {eventId.Name} {formatter(state, exception)}{(exception != null ? " EX " + exception.Message : "")}");
    }
}
