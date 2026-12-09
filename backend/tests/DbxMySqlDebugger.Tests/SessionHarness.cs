using System.Text;
using DbxMySqlDebugger.Sql;
using DbxMySqlDebugger.Tests;
using MySqlConnector;
using Xunit;

namespace DbxMySqlDebugger.Tests;

/// <summary>
/// Drives a real debug session on the sandbox server through the sidecar's own code:
/// instruments a routine, installs it, runs it on a target connection and steers it from
/// a control connection. No host and no user interface are involved.
/// </summary>
public sealed class SessionHarness : IAsyncDisposable
{
    private readonly SandboxServer _server;
    private readonly string _name;
    private readonly string _createStatement;
    private bool _replaced;

    private SessionHarness(SandboxServer server, string name, string createStatement)
    {
        _server = server;
        _name = name;
        _createStatement = createStatement;
    }

    public string Engine => $"`{_server.EngineSchema}`";

    /// <summary>Creates the routine in its original form and remembers that statement.</summary>
    public static async Task<SessionHarness> CreateAsync(SandboxServer server, string name, string createStatement)
    {
        var harness = new SessionHarness(server, name, createStatement);
        await server.ExecuteAsync("USE dbg_demo\n" + createStatement);
        return harness;
    }

    /// <summary>Replaces the routine by its instrumented form. Returns the statement map.</summary>
    public async Task<IReadOnlyList<StatementMap>> InstrumentAsync(int unit = 1)
    {
        var instrumented = RoutineInstrumentation.Instrument(_createStatement, unit, _server.EngineSchema);
        var keyword = _createStatement.Contains("PROCEDURE", StringComparison.Ordinal) ? "PROCEDURE" : "FUNCTION";
        await _server.ExecuteAsync($"USE dbg_demo\nDROP {keyword} IF EXISTS `{_name}`\n");
        await _server.ExecuteAsync("USE dbg_demo\n" + instrumented.CreateStatement);
        _replaced = true;
        return instrumented.Statements;
    }

    /// <summary>Puts the original routine back.</summary>
    public async Task RestoreAsync()
    {
        if (!_replaced) return;
        var keyword = _createStatement.Contains("PROCEDURE", StringComparison.Ordinal) ? "PROCEDURE" : "FUNCTION";
        await _server.ExecuteAsync($"USE dbg_demo\nDROP {keyword} IF EXISTS `{_name}`\n");
        await _server.ExecuteAsync("USE dbg_demo\n" + _createStatement);
        _replaced = false;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
