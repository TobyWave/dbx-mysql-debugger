using System.Text.Json.Nodes;
using DbxMySqlDebugger.Connections;
using DbxMySqlDebugger.Engine;
using DbxMySqlDebugger.Logging;
using DbxMySqlDebugger.MySql;
using DbxMySqlDebugger.Protocol;
using MySqlConnector;

namespace DbxMySqlDebugger;

/// <summary>
/// Routes host requests: the connection lifecycle plus the workbench's <c>debug/*</c> calls.
/// Requests run concurrently, so the handlers must be safe to interleave.
/// </summary>
public sealed partial class Plugin
{
    private readonly ConnectionRegistry _connections = new();
    private readonly QuickSecretStore _quickSecrets = new();
    private readonly SshTunnelManager _sshTunnels = new();
    private int _lifecycleShapeLogged;

    public Log Log { get; } = Log.Open();

    public async Task<JsonNode?> HandleAsync(RpcRequest request, CancellationToken cancellation)
    {
        switch (request.Method)
        {
            case "connection/test":
                return await TestConnectionAsync(request.Parameters, cancellation);
            case "connection/connect":
                return await ConnectAsync(request.Parameters, cancellation);
            case "connection/disconnect":
                return await DisconnectAsync(request.Parameters, cancellation);
            case "connection/action":
                return new JsonObject { ["success"] = false, ["message"] = "This plugin defines no custom connection actions." };
        }

        if (request.Method.StartsWith("debug/", StringComparison.Ordinal))
            return await HandleDebugAsync(request.Method, request.Parameters, cancellation);

        if (request.Method.StartsWith("contextMenu/", StringComparison.Ordinal))
            return await HandleContextMenuAsync(request.Method, request.Parameters, cancellation);

        throw RpcError.MethodNotFound(request.Method);
    }

    // ------------------------------------------------------------ connection lifecycle

    private async Task<JsonNode> TestConnectionAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        NoteLifecycleShape("connection/test", parameters);
        DbxConnectionEndpoint endpoint;
        try
        {
            endpoint = DbxConnectionEndpoint.FromLifecycle(parameters);
        }
        catch (RpcError error)
        {
            return new JsonObject { ["success"] = false, ["message"] = error.Message };
        }

        try
        {
            var version = await ProbeServerAsync(endpoint, cancellation);
            return new JsonObject
            {
                ["success"] = true,
                ["message"] = $"Connected to MySQL {version} at {endpoint.Host}:{endpoint.Port}"
            };
        }
        catch (Exception error) when (error is MySqlException or TimeoutException or IOException)
        {
            Log.Warn($"Connection test failed for {endpoint}: {error.Message}");
            return new JsonObject { ["success"] = false, ["message"] = DescribeMySqlError(error) };
        }
    }

    private async Task<JsonNode> ConnectAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        NoteLifecycleShape("connection/connect", parameters);
        var endpoint = DbxConnectionEndpoint.FromLifecycle(parameters);
        try
        {
            var version = await ProbeServerAsync(endpoint, cancellation);
            _connections.Register(endpoint);
            Log.Info($"Connected {endpoint}, server {version}");
            return new JsonObject { ["success"] = true };
        }
        catch (Exception error) when (error is MySqlException or TimeoutException or IOException)
        {
            Log.Warn($"Connect failed for {endpoint}: {error.Message}");
            throw RpcError.Plugin(ErrorKinds.Mysql, DescribeMySqlError(error));
        }
    }

    /// <summary>
    /// Closes the connection. A debug session of it cannot go on without it, so it is
    /// ended before the host is told that the connection is closed.
    /// </summary>
    private async Task<JsonNode> DisconnectAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        var connectionId = RpcParams.Text(parameters?["connection"], "id");
        if (_connections.Remove(connectionId) is { } endpoint)
            Log.Info($"Disconnected {endpoint}");
        // The session of the connection cannot go on without it.
        await EndSessionsOfAsync(connectionId, SessionReasons.ConnectionClosed);
        return new JsonObject { ["success"] = true };
    }

    private static async Task<string> ProbeServerAsync(DbxConnectionEndpoint endpoint, CancellationToken cancellation)
    {
        await using var connection = MySqlFactory.Open(endpoint);
        await connection.OpenAsync(cancellation);
        await using var command = new MySqlCommand("SELECT VERSION()", connection);
        return (string)(await command.ExecuteScalarAsync(cancellation))!;
    }

    /// <summary>Records the structure of the first lifecycle payload once, for host diagnostics.</summary>
    private void NoteLifecycleShape(string method, JsonNode? parameters)
    {
        if (Interlocked.Exchange(ref _lifecycleShapeLogged, 1) != 0) return;
        Log.Info($"{method} payload shape: {JsonShape.Describe(parameters)}");
    }

    private static string DescribeMySqlError(Exception error) => error switch
    {
        MySqlException mysql => mysql.SqlState is { Length: > 0 } state
            ? $"MySQL error {mysql.Number} ({state}): {mysql.Message}"
            : $"MySQL error {mysql.Number}: {mysql.Message}",
        TimeoutException => $"Timed out connecting to MySQL: {error.Message}",
        _ => $"Cannot reach MySQL: {error.Message}"
    };

    /// <summary>
    /// Runs <paramref name="work"/> on a short-lived connection to a DBX connection this
    /// plugin holds credentials for, mapping MySQL failures to protocol errors.
    /// </summary>
    private async Task<JsonNode?> WithConnectionAsync(
        JsonNode? parameters,
        Func<DbxConnectionEndpoint, MySqlConnection, JsonNode?, CancellationToken, Task<JsonNode?>> work,
        CancellationToken cancellation)
    {
        var endpoint = _connections.Require(RpcParams.Text(parameters, "connectionId"));
        try
        {
            await using var connection = MySqlFactory.Open(endpoint);
            await connection.OpenAsync(cancellation);
            return await work(endpoint, connection, parameters, cancellation);
        }
        catch (MySqlException error)
        {
            throw MysqlError(error);
        }
    }

    /// <summary>A MySQL failure as the UI gets it: its number and sql state travel with the message.</summary>
    private static RpcError MysqlError(MySqlException error) =>
        RpcError.Plugin(ErrorKinds.Mysql, DescribeMySqlError(error), new JsonObject
        {
            ["number"] = error.Number,
            ["sqlState"] = error.SqlState
        });
}
