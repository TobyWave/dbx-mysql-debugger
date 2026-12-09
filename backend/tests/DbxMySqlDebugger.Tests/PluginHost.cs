using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using DbxMySqlDebugger.Protocol;
using Xunit.Sdk;

namespace DbxMySqlDebugger.Tests;

/// <summary>
/// A plugin connected to the sandbox server and called the way the host calls it. What
/// the session tests go through is the plugin's own routing, so what they cover is what
/// the UI gets.
/// </summary>
internal sealed class PluginHost : IAsyncDisposable
{
    public const string ConnectionId = "test-1";

    public Plugin Plugin { get; } = new();

    /// <param name="lifecycle">The connection payload; by default the sandbox's own account.</param>
    public static async Task<PluginHost> ConnectAsync(SandboxServer server, JsonObject? lifecycle = null)
    {
        var host = new PluginHost();
        await host.CallAsync("connection/connect", lifecycle ?? server.Lifecycle(ConnectionId));
        return host;
    }

    public Task<JsonNode?> CallAsync(string method, JsonNode? parameters) =>
        Plugin.HandleAsync(new RpcRequest(1, method, parameters), CancellationToken.None);

    /// <summary>Calls the method and hands back its answer; a failure fails the test with what the UI would show.</summary>
    public async Task<JsonObject> OkAsync(string method, JsonNode? parameters)
    {
        try
        {
            return (JsonObject)(await CallAsync(method, parameters))!;
        }
        catch (RpcError error)
        {
            throw new XunitException($"{method} failed: {error.Message}");
        }
    }

    /// <summary>Calls the method, which has to fail, and hands back the failure.</summary>
    public async Task<RpcError> FailureAsync(string method, JsonNode? parameters)
    {
        try
        {
            await CallAsync(method, parameters);
        }
        catch (RpcError error)
        {
            return error;
        }
        throw new XunitException($"{method} was expected to fail.");
    }

    /// <summary>The debug/start call of the demo routine, as the UI sends it.</summary>
    public static JsonObject StartCall(JsonNode? arguments = null, JsonNode? breakpoints = null, string? initial = null)
    {
        var call = new JsonObject
        {
            ["connectionId"] = ConnectionId,
            ["database"] = SessionDemo.Schema,
            ["name"] = SessionDemo.Name,
            ["type"] = "PROCEDURE"
        };
        if (arguments is not null) call["parameters"] = arguments;
        if (breakpoints is not null) call["breakpoints"] = breakpoints;
        if (initial is not null) call["initial"] = initial;
        return call;
    }

    public Task<JsonObject> StartAsync(JsonNode? arguments = null, JsonNode? breakpoints = null, string? initial = null) =>
        OkAsync("debug/start", StartCall(arguments, breakpoints, initial));

    /// <summary>Resumes the session of the snapshot and hands back the snapshot that comes with the answer.</summary>
    public Task<JsonObject> ContinueAsync(JsonObject snapshot, string step = "continue") =>
        OkAsync("debug/continue", new JsonObject { ["sessionId"] = snapshot["sessionId"]!.DeepClone(), ["step"] = step });

    public Task<JsonObject> StateAsync(JsonObject snapshot) =>
        OkAsync("debug/state", new JsonObject { ["sessionId"] = snapshot["sessionId"]!.DeepClone() });

    public Task<JsonObject> StopAsync(JsonObject snapshot) =>
        OkAsync("debug/stop", new JsonObject { ["sessionId"] = snapshot["sessionId"]!.DeepClone() });

    /// <summary>
    /// Waits, the way the UI does, until the session is in one of the statuses: it asks
    /// for what changed after the snapshot it has, and asks again when nothing did.
    /// </summary>
    public async Task<JsonObject> UntilAsync(JsonObject last, params string[] statuses)
    {
        var clock = Stopwatch.StartNew();
        while (!statuses.Contains(Snapshots.Status(last)))
        {
            if (Snapshots.Status(last) == "ended")
                throw new XunitException($"The session ended before it was {string.Join(" or ", statuses)}: {last["result"]}");
            if (clock.Elapsed > TimeSpan.FromSeconds(30))
                throw new XunitException($"The session is still {Snapshots.Status(last)} after 30 seconds: {last}");
            last = await OkAsync("debug/waitEvent", new JsonObject
            {
                ["sessionId"] = last["sessionId"]!.DeepClone(),
                ["after"] = last["seq"]!.DeepClone(),
                ["waitMs"] = 2000
            });
        }
        return last;
    }

    /// <summary>Ends what is left of the sessions, as the sidecar does when the host closes it.</summary>
    public async ValueTask DisposeAsync() => await Plugin.ShutdownAsync(CancellationToken.None);
}

/// <summary>Reads the snapshot of a session the way the UI does.</summary>
internal static class Snapshots
{
    public static string Status(JsonObject snapshot) => snapshot["status"]!.GetValue<string>();

    public static long Seq(JsonObject snapshot) => snapshot["seq"]!.GetValue<long>();

    public static string Outcome(JsonObject snapshot) => snapshot["result"]!["outcome"]!.GetValue<string>();

    public static string SessionId(JsonObject snapshot) => snapshot["sessionId"]!.GetValue<string>();

    /// <summary>The output parameters of the debugged routine, as text; one that is NULL reads as null.</summary>
    public static (string Name, string? Value)[] Outputs(JsonObject snapshot) => snapshot["result"]!["outputs"]!.AsArray()
        .Select(output => (output!["name"]!.GetValue<string>(), Text(output["value"]))).ToArray();

    /// <summary>Whether a property is absent or JSON null, which is how a snapshot says that there is nothing.</summary>
    public static bool IsNull(JsonNode? node) => node is null || node.GetValueKind() == JsonValueKind.Null;

    public static JsonObject Top(JsonObject snapshot) => snapshot["pause"]!["stack"]![0]!.AsObject();

    public static int Line(JsonObject snapshot) => Top(snapshot)["line"]!.GetValue<int>();

    public static int[] BreakpointLines(JsonObject snapshot) =>
        snapshot["breakpoints"]!.AsArray().Select(breakpoint => breakpoint!["line"]!.GetValue<int>()).ToArray();

    /// <summary>The variables of the stopped frame by name; a variable that is NULL reads as null.</summary>
    public static Dictionary<string, string?> Variables(JsonObject snapshot) => snapshot["pause"]!["variables"]!.AsArray()
        .ToDictionary(
            variable => variable!["name"]!.GetValue<string>(),
            variable => Text(variable!["value"]));

    /// <summary>The text of a property, or null where the JSON has null.</summary>
    public static string? Text(JsonNode? node) =>
        node is null || node.GetValueKind() == JsonValueKind.Null ? null : node.GetValue<string>();
}
