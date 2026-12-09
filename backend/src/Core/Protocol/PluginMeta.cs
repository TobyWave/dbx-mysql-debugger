using System.Reflection;
using System.Text.Json.Nodes;

namespace DbxMySqlDebugger.Protocol;

/// <summary>
/// Identity reported in the initialize handshake. The host rejects a sidecar whose id or
/// version differs from manifest.json, so the version comes from the assembly (set in the
/// project file) and scripts/build.ps1 checks it against manifest.json.
/// </summary>
public static class PluginMeta
{
    public const string Id = "dbx-mysql-debugger";

    public static string Version { get; } = ReadVersion();

    public static JsonObject InitializeResult() => new()
    {
        ["protocolVersion"] = 1,
        // "events": the sidecar tells the UI about debug sessions without being asked
        // (debug/event); the host forwards these only to plugins that declare host.events.
        ["capabilities"] = new JsonArray("connections", "events"),
        ["plugin"] = new JsonObject { ["id"] = Id, ["version"] = Version }
    };

    private static string ReadVersion()
    {
        var informational = typeof(PluginMeta).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        // The SDK appends "+<commit>" when building inside a git repository.
        var version = informational?.Split('+')[0];
        return string.IsNullOrEmpty(version) ? "0.0.0" : version;
    }
}
