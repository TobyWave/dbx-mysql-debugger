using System.Text.Json.Nodes;
using DbxMySqlDebugger.Connections;
using DbxMySqlDebugger.Engine;
using DbxMySqlDebugger.MySql;
using DbxMySqlDebugger.Protocol;
using MySqlConnector;

namespace DbxMySqlDebugger;

/// <summary>Workbench calls that deal with the debug engine installed on the server.</summary>
public sealed partial class Plugin
{
    /// <summary>
    /// Reports the installed engine, or installs or upgrades it. This uses a connection
    /// of its own rather than <see cref="WithConnectionAsync"/>, because installing
    /// changes the current database of the connection and needs the log.
    /// </summary>
    private async Task<JsonNode?> HandleEngineAsync(string method, JsonNode? parameters, CancellationToken cancellation)
    {
        var endpoint = _connections.Require(RpcParams.Text(parameters, "connectionId"));
        try
        {
            await using var connection = MySqlFactory.Open(endpoint);
            await connection.OpenAsync(cancellation);
            var status = method switch
            {
                "debug/engineStatus" => await EngineInstaller.ReadStatusAsync(connection, endpoint.EngineSchema, cancellation),
                "debug/engineDeploy" => await EngineInstaller.InstallAsync(connection, endpoint.EngineSchema, Log, cancellation),
                "debug/engineUninstall" => await EngineInstaller.UninstallAsync(connection, endpoint.EngineSchema, Log, cancellation),
                _ => throw RpcError.MethodNotFound(method),
            };
            return new JsonObject
            {
                ["schema"] = status.Schema,
                ["installed"] = status.Installed,
                ["version"] = status.Version,
                ["latest"] = status.Latest,
                ["upToDate"] = status.UpToDate
            };
        }
        catch (MySqlException error)
        {
            throw MysqlError(error);
        }
    }
}
