using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DbxMySqlDebugger;
using DbxMySqlDebugger.Logging;
using DbxMySqlDebugger.Protocol;
using Xunit.Sdk;

namespace DbxMySqlDebugger.Tests;

/// <summary>
/// The sidecar over its real transport, without starting the executable: the JSON-RPC
/// server on pipes, the plugin behind it and the sandbox server. It covers what the
/// handlers alone cannot show: that the host is told about a session by lines on stdout,
/// and that closing stdin ends the sessions before the sidecar goes away.
/// Skipped when DBX_TEST_MYSQL is not set.
/// </summary>
public sealed class SidecarTransportTests : SandboxTestBase
{
    /// <summary>The host's end of the sidecar's stdin and stdout.</summary>
    private sealed class Sidecar : IDisposable
    {
        private readonly AnonymousPipeServerStream _standardIn = new(PipeDirection.In);
        private readonly AnonymousPipeServerStream _standardOut = new(PipeDirection.Out);
        private readonly StreamWriter _writing;
        private readonly List<JsonObject> _inbox = [];
        private readonly SemaphoreSlim _arrived = new(0);
        private JsonRpcServer? _server;
        private int _sequence;

        public Sidecar()
        {
            // Both ends live in this process, so the server streams keep their client handles.
            _writing = new StreamWriter(
                new AnonymousPipeClientStream(PipeDirection.Out, _standardIn.ClientSafePipeHandle), new UTF8Encoding(false));
            _writing.AutoFlush = true;
            _ = ReadAsync(new AnonymousPipeClientStream(PipeDirection.In, _standardOut.ClientSafePipeHandle));
        }

        /// <summary>Lines on stdout that were not JSON: the protocol allows none.</summary>
        public List<string> Garbage { get; } = [];

        public Task Serve()
        {
            var plugin = new Plugin();
            _server = new JsonRpcServer(_standardIn, _standardOut, Log.Open());
            plugin.Attach(_server);
            return _server.ServeAsync(plugin.HandleAsync, plugin.ShutdownAsync);
        }

        /// <summary>Sends a request and hands back its result; a failed one fails the test with its error.</summary>
        public async Task<JsonObject> CallAsync(string method, JsonNode? parameters)
        {
            var id = ++_sequence;
            await _writing.WriteLineAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters
            }.ToJsonString());
            var answer = await NextAsync(message => message["id"] is JsonValue value && value.TryGetValue(out int answer) && answer == id,
                $"the answer of {method}");
            return answer["error"] is { } error
                ? throw new XunitException($"{method} failed: {error["message"]!.GetValue<string>()}")
                : answer["result"]!.AsObject();
        }

        /// <summary>The first message received that matches, waiting for it a while; messages that do not match stay.</summary>
        public async Task<JsonObject> NextAsync(Predicate<JsonObject> match, string what, TimeSpan? timeout = null)
        {
            var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
            while (true)
            {
                lock (_inbox)
                {
                    var index = _inbox.FindIndex(match);
                    if (index >= 0)
                    {
                        var message = _inbox[index];
                        _inbox.RemoveAt(index);
                        return message;
                    }
                }
                var left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero || !await _arrived.WaitAsync(left))
                {
                    string seen;
                    lock (_inbox) seen = string.Join("; ", _inbox.Select(message => message.ToJsonString()));
                    throw new XunitException($"Nothing that is {what} arrived in time. Seen: {seen}");
                }
            }
        }

        /// <summary>Every notification with the method, in the order they arrived.</summary>
        public JsonObject[] Events(string method)
        {
            lock (_inbox) return _inbox.Where(message => message["method"]?.GetValue<string>() == method).ToArray();
        }

        /// <summary>What the host does when it closes the sidecar: it closes its stdin.</summary>
        public void CloseInput() => _writing.Dispose();

        private async Task ReadAsync(Stream stream)
        {
            try
            {
                using var reader = new StreamReader(stream, new UTF8Encoding(false));
                while (await reader.ReadLineAsync() is { } line)
                {
                    if (line.Length == 0) continue;
                    if (JsonNode.Parse(line) is JsonObject message)
                    {
                        lock (_inbox) _inbox.Add(message);
                        _arrived.Release();
                    }
                    else
                    {
                        Garbage.Add(line);
                    }
                }
            }
            catch (Exception error) when (error is IOException or ObjectDisposedException or JsonException)
            {
                // The pipes are closed, which ends the sidecar.
            }
        }

        public void Dispose()
        {
            _server?.Dispose();
            _writing.Dispose();
            _standardIn.Dispose();
            _standardOut.Dispose();
        }
    }

    [SandboxFact]
    public async Task The_host_is_told_about_the_session_and_closing_the_sidecar_ends_it()
    {
        await Server.ExecuteAsync(SessionDemo.ResetAccounts);
        await Server.CreateRoutineAsync("PROCEDURE", SessionDemo.Name, SessionDemo.Create);
        try
        {
            var before = await Server.RoutineRecordAsync("PROCEDURE", SessionDemo.Name);
            using var sidecar = new Sidecar();
            var serving = sidecar.Serve();

            var initialize = await sidecar.CallAsync("plugin/initialize",
                new JsonObject { ["host"] = new JsonObject { ["protocolVersions"] = new JsonArray(1) } });
            Assert.Equal(new[] { "connections", "events" },
                initialize["capabilities"]!.AsArray().Select(capability => capability!.GetValue<string>()));
            await sidecar.CallAsync("connection/connect", Server.Lifecycle("pipe-1"));

            var start = await sidecar.CallAsync("debug/start", new JsonObject
            {
                ["connectionId"] = "pipe-1",
                ["database"] = SessionDemo.Schema,
                ["name"] = SessionDemo.Name,
                ["type"] = "PROCEDURE",
                ["parameters"] = new JsonObject { ["p_from"] = 1, ["p_to"] = 2, ["p_amount"] = 30 },
                ["breakpoints"] = new JsonArray(10)
            });
            Assert.Equal("starting", start["status"]!.GetValue<string>());
            var sessionId = start["sessionId"]!.GetValue<string>();

            // Told without asking, as a notification, in the order it happened.
            var told = await sidecar.NextAsync(
                message => message["method"]?.GetValue<string>() == "debug/event"
                    && message["params"]!["status"]!.GetValue<string>() == "paused",
                "the event of the stop");
            Assert.Equal("2.0", told["jsonrpc"]!.GetValue<string>());
            Assert.Null(told["id"]);
            var toldSession = told["params"]!.AsObject();
            Assert.Equal((sessionId, "paused", 10), (
                toldSession["sessionId"]!.GetValue<string>(), toldSession["status"]!.GetValue<string>(),
                toldSession["pause"]!["stack"]![0]!["line"]!.GetValue<int>()));
            Assert.True(Snapshots.IsNull(toldSession["units"]));
            // A change that follows quickly can be told in the snapshot of the next one, but the numbers never go back.
            var events = sidecar.Events("debug/event").Select(message => message["params"]!.AsObject())
                .Append(toldSession).OrderBy(snapshot => snapshot["seq"]!.GetValue<long>()).ToArray();
            Assert.Equal("paused", events[^1]["status"]!.GetValue<string>());
            var numbers = events.Select(snapshot => snapshot["seq"]!.GetValue<long>()).ToArray();
            Assert.Equal(numbers.Distinct(), numbers);

            // The host goes away. The sidecar ends the session before it would.
            sidecar.CloseInput();
            await serving.WaitAsync(TimeSpan.FromSeconds(30));

            // The routine was put back, and nothing of it ran after the stop.
            Assert.Equal(before, await Server.RoutineRecordAsync("PROCEDURE", SessionDemo.Name));
            Assert.Equal("100.00", await Server.ScalarAsync("SELECT balance FROM dbg_demo.account WHERE id = 1"));
            var engine = Server.EngineSchema;
            Assert.Equal("0", await Server.ScalarAsync($"SELECT COUNT(*) FROM {engine}.dbg_journal WHERE restored_at IS NULL"));
            Assert.Equal("0", await Server.ScalarAsync($"SELECT COUNT(*) FROM {engine}.dbg_session"));
            Assert.Empty(sidecar.Garbage);
        }
        finally
        {
            await Server.ExecuteStatementAsync(SessionDemo.Drop);
        }
    }
}
