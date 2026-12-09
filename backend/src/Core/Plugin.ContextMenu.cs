using System.Text.Json.Nodes;
using DbxMySqlDebugger.Engine;
using DbxMySqlDebugger.Protocol;

namespace DbxMySqlDebugger;

/// <summary>
/// Dynamic native DBX context-menu resolver and action handler for the connection sidebar tree.
/// Hides the debugger entry on non-MySQL connections, exposes session controls on active
/// debugger connections, and opens the workbench for native MySQL connections (which pair
/// via workbench binding).
/// </summary>
public sealed partial class Plugin
{
    private const string WorkbenchId = "dbx-mysql-debugger.workbench";
    private const string OpenMenuId = "dbx-mysql-debugger.open";
    private const string DebuggerProviderId = "dbx-mysql-debugger.connection";

    private sealed record NativeConnectionHint(
        string Id, string Name, string DbType, string? Database, string? Host, int? Port, string? UserName);

    private readonly object _nativeHintGate = new();
    private readonly Dictionary<string, NativeConnectionHint> _nativeHints = new(StringComparer.Ordinal);
    private int _contextMenuShapeLogged;

    private async Task<JsonNode?> HandleContextMenuAsync(string method, JsonNode? parameters, CancellationToken cancellation)
    {
        if (method == $"contextMenu/resolve/{OpenMenuId}")
            return ResolveConnectionMenu(parameters);

        if (method == $"contextMenu/{OpenMenuId}")
            return await InvokeConnectionMenuAsync(parameters, cancellation);

        throw RpcError.MethodNotFound(method);
    }

    private JsonObject ResolveConnectionMenu(JsonNode? parameters)
    {
        if (Interlocked.Exchange(ref _contextMenuShapeLogged, 1) == 0)
            Log.Info($"contextMenu/resolve payload shape: {JsonShape.Describe(parameters)}");

        var connection = parameters?["connection"];
        var connectionId = RpcParams.Text(connection, "id") ?? "";
        var connectionName = RpcParams.Text(connection, "name") ?? "";
        var dbType = (RpcParams.Text(
            connection,
            "dbType", "db_type", "databaseType", "database_type",
            "connectionType", "connection_type", "pluginConnectionType", "plugin_connection_type",
            "dialect", "type") ?? "").ToLowerInvariant();
        var pluginType = (RpcParams.Text(connection, "pluginConnectionType", "plugin_connection_type") ?? "").ToLowerInvariant();
        var pluginId = RpcParams.Text(connection, "pluginId", "plugin_id") ?? "";
        var providerId = RpcParams.Text(connection, "providerId", "provider_id", "pluginConnectionProvider", "plugin_connection_provider") ?? "";
        var ownerPluginId = RpcParams.Text(parameters, "ownerPluginId", "owner_plugin_id") ?? "";
        var locale = RpcParams.Text(parameters, "locale") ?? "zh-CN";
        var zh = locale.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

        var isDebuggerConn = dbType == "mysql-debug"
            || pluginType == "mysql-debug"
            || string.Equals(ownerPluginId, PluginMeta.Id, StringComparison.OrdinalIgnoreCase)
            || string.Equals(pluginId, PluginMeta.Id, StringComparison.OrdinalIgnoreCase)
            || string.Equals(providerId, DebuggerProviderId, StringComparison.OrdinalIgnoreCase)
            || _connections.Find(connectionId) is not null;
        var isNativeMySql = !isDebuggerConn && (dbType is "mysql" or "mariadb" or "tidb" or "oceanbase-mysql");

        if (!isDebuggerConn && !isNativeMySql)
            return new JsonObject { ["items"] = new JsonArray() };

        var items = new JsonArray();
        if (isDebuggerConn)
        {
            if (!string.IsNullOrEmpty(connectionId))
            {
                lock (_nativeHintGate) _nativeHints.Remove(connectionId);
            }
            var liveSession = FindLiveSession(connectionId);
            if (liveSession is not null)
            {
                var pause = liveSession.Pause;
                var statusSuffix = pause is not null
                    ? (zh ? $"（停在 {pause.Top.Unit.Name}:{pause.Top.Unit.Statements.FirstOrDefault(s => s.Id == pause.Top.StatementId)?.Line}）"
                          : $" (paused at {pause.Top.Unit.Name})")
                    : (zh ? "（运行中）" : " (running)");
                items.Add((JsonNode)new JsonObject
                {
                    ["label"] = (zh ? "打开 MySQL 调试器" : "Open MySQL Debugger") + statusSuffix,
                    ["action"] = new JsonObject
                    {
                        ["type"] = "open-workbench",
                        ["workbench"] = WorkbenchId
                    }
                });
                items.Add((JsonNode)new JsonObject
                {
                    ["label"] = zh ? "停止当前调试会话" : "Stop Active Debug Session",
                    ["action"] = new JsonObject
                    {
                        ["type"] = "invoke",
                        ["id"] = "stop-session"
                    }
                });
            }
            else
            {
                items.Add((JsonNode)new JsonObject
                {
                    ["label"] = zh ? "打开 MySQL 调试器" : "Open MySQL Debugger",
                    ["action"] = new JsonObject
                    {
                        ["type"] = "open-workbench",
                        ["workbench"] = WorkbenchId
                    }
                });
            }
        }
        else
        {
            var database = RpcParams.Text(connection, "database", "defaultDatabase", "default_database");
            var host = RpcParams.Text(connection, "host", "hostname", "server");
            var port = RpcParams.Int(connection, "port");
            var userName = RpcParams.Text(connection, "username", "user", "userName", "user_name");
            if (!string.IsNullOrEmpty(connectionId))
            {
                lock (_nativeHintGate)
                    _nativeHints[connectionId] = new NativeConnectionHint(connectionId, connectionName, dbType, database, host, port, userName);
            }
            var label = string.IsNullOrEmpty(database)
                ? (zh ? "在 MySQL 调试器中打开" : "Open in MySQL Debugger")
                : (zh ? $"在 MySQL 调试器中调试 ({database})" : $"Debug in MySQL Debugger ({database})");
            items.Add((JsonNode)new JsonObject
            {
                ["label"] = label,
                ["action"] = new JsonObject
                {
                    ["type"] = "open-workbench",
                    ["workbench"] = WorkbenchId
                }
            });
        }

        return new JsonObject { ["items"] = items };
    }

    private JsonArray SnapshotNativeHints()
    {
        NativeConnectionHint[] hints;
        lock (_nativeHintGate) hints = _nativeHints.Values.ToArray();
        return new JsonArray(hints.Select(h => (JsonNode)new JsonObject
        {
            ["id"] = h.Id,
            ["name"] = h.Name,
            ["dbType"] = h.DbType,
            ["database"] = h.Database,
            ["host"] = h.Host,
            ["port"] = h.Port,
            ["username"] = h.UserName
        }).ToArray());
    }

    private async Task<JsonObject> InvokeConnectionMenuAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        var itemId = RpcParams.Text(parameters, "itemId") ?? "";
        var connectionId = RpcParams.Text(parameters?["connection"], "id") ?? "";
        var locale = RpcParams.Text(parameters, "locale") ?? "zh-CN";
        var zh = locale.StartsWith("zh", StringComparison.OrdinalIgnoreCase);

        if (itemId == "stop-session")
        {
            var live = FindLiveSession(connectionId);
            if (live is null)
                return new JsonObject { ["message"] = zh ? "当前没有进行中的调试会话。" : "No active debug session on this connection." };

            await EndSessionsOfAsync(connectionId, SessionReasons.ConnectionClosed);
            return new JsonObject { ["message"] = zh ? "已停止调试会话并还原存储过程。" : "Stopped debug session and restored routines." };
        }

        return new JsonObject { ["message"] = zh ? "未知操作。" : "Unknown action." };
    }

    private DebugSession? FindLiveSession(string connectionId)
    {
        if (string.IsNullOrEmpty(connectionId)) return null;
        lock (_sessionGate)
        {
            return _sessions.TryGetValue(connectionId, out var entry) && entry.Session.Result is null
                ? entry.Session
                : null;
        }
    }
}
