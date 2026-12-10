using System.Text.Json.Nodes;
using DbxMySqlDebugger.Connections;
using DbxMySqlDebugger.Engine;
using DbxMySqlDebugger.Metadata;
using DbxMySqlDebugger.MySql;
using DbxMySqlDebugger.Protocol;
using MySqlConnector;

namespace DbxMySqlDebugger;

/// <summary>Workbench calls that read server metadata and routine sources.</summary>
public sealed partial class Plugin
{
    private Task<JsonNode?> HandleDebugAsync(string method, JsonNode? parameters, CancellationToken cancellation) => method switch
    {
        "debug/ping" => Task.FromResult<JsonNode?>(new JsonObject
        {
            ["ok"] = true,
            ["plugin"] = PluginMeta.Id,
            ["version"] = PluginMeta.Version,
            ["connectionId"] = RpcParams.Text(parameters, "connectionId")
        }),
        "debug/listConnections" => Task.FromResult<JsonNode?>(ListConnections()),
        "debug/testQuickConnect" => TestQuickConnectAsync(parameters, cancellation),
        "debug/quickConnect" => QuickConnectAsync(parameters, cancellation),
        "debug/quickDisconnect" => QuickDisconnectAsync(parameters),
        "debug/serverInfo" => WithConnectionAsync(parameters, ServerInfoAsync, cancellation),
        "debug/engineStatus" or "debug/engineDeploy" or "debug/engineUninstall" => HandleEngineAsync(method, parameters, cancellation),
        "debug/listObjects" => WithConnectionAsync(parameters, ListObjectsAsync, cancellation),
        "debug/getRoutine" => WithConnectionAsync(parameters, GetRoutineAsync, cancellation),
        "debug/getTrigger" => WithConnectionAsync(parameters, GetTriggerAsync, cancellation),
        "debug/getTable" => WithConnectionAsync(parameters, GetTableAsync, cancellation),
        "debug/getTableColumns" => WithConnectionAsync(parameters, GetTableColumnsAsync, cancellation),
        "debug/previewTable" => PreviewTableRpcAsync(parameters, cancellation),
        "debug/explain" => WithConnectionAsync(parameters, ExplainSqlAsync, cancellation),
        "debug/findReferences" => WithConnectionAsync(parameters, FindReferencesAsync, cancellation),
        "debug/saveRoutine" => WithConnectionAsync(parameters, SaveRoutineAsync, cancellation),
        "debug/dropObject" => WithConnectionAsync(parameters, DropObjectAsync, cancellation),
        "debug/prepare" or "debug/prepareScript" or "debug/start" or "debug/startAttach" or "debug/startScript" or "debug/runFunction" or "debug/state" or "debug/continue" or "debug/pause" or "debug/stop"
                or "debug/setBreakpoints" or "debug/enableBreakpoints" or "debug/setWatchpoints" or "debug/waitEvent"
                or "debug/evaluate" or "debug/setVariable" or "debug/setOptions" =>
            HandleSessionAsync(method, parameters, cancellation),
        _ => throw RpcError.MethodNotFound(method)
    };

    private const string QuickConnectionPrefix = "quick:";

    private JsonObject ListConnections()
    {
        var active = _connections.List();
        return new JsonObject
        {
            ["connections"] = new JsonArray(active.Select(ep => (JsonNode)new JsonObject
            {
                ["id"] = ep.Id,
                ["name"] = ep.Name,
                ["database"] = ep.Database,
                ["active"] = true,
                ["quick"] = ep.Id.StartsWith(QuickConnectionPrefix, StringComparison.Ordinal)
            }).ToArray()),
            ["nativeHints"] = SnapshotNativeHints(),
            ["savedSecretIds"] = new JsonArray(_quickSecrets.SavedIds().Select(id => (JsonNode)JsonValue.Create(id)!).ToArray())
        };
    }

    private async Task<JsonNode?> TestQuickConnectAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        DbxConnectionEndpoint endpoint;
        try
        {
            var requestedId = RpcParams.Text(parameters, "id")?.Trim();
            var useSaved = RpcParams.Flag(parameters, "useSavedPassword");
            string? passwordOverride = null;
            if (useSaved && !string.IsNullOrEmpty(requestedId))
            {
                passwordOverride = _quickSecrets.TryGet(requestedId)
                    ?? throw RpcError.Plugin(ErrorKinds.InvalidInput, "No saved password found for this connection profile.");
            }
            endpoint = DbxConnectionEndpoint.FromQuickConnect(parameters, requestedId ?? (QuickConnectionPrefix + "probe"), passwordOverride);
        }
        catch (RpcError error)
        {
            return new JsonObject { ["success"] = false, ["message"] = error.Message };
        }

        string? tempTunnelId = null;
        try
        {
            var effective = endpoint;
            if (endpoint.UsesSshTunnel)
            {
                tempTunnelId = $"probe:{Guid.NewGuid():N}";
                var (fwdHost, fwdPort) = await _sshTunnels.OpenAsync(
                    tempTunnelId, endpoint.SshHost!, endpoint.SshPort, endpoint.SshUser!, endpoint.SshKeyPath,
                    endpoint.Host, endpoint.Port, Log, cancellation, endpoint.SshProxyJump);
                effective = endpoint.WithForwardedEndpoint(fwdHost, fwdPort);
            }
            var version = await ProbeServerAsync(effective, cancellation);
            return new JsonObject
            {
                ["success"] = true,
                ["version"] = version,
                ["message"] = $"Connected to MySQL {version} at {endpoint.Host}:{endpoint.Port}"
                    + (endpoint.UsesSshTunnel ? $" (via SSH {endpoint.SshUser}@{endpoint.SshHost})" : "")
            };
        }
        catch (Exception error) when (error is MySqlException or TimeoutException or IOException)
        {
            Log.Warn($"Quick-connect test failed for {endpoint}: {error.Message}");
            return new JsonObject { ["success"] = false, ["message"] = DescribeMySqlError(error) };
        }
        finally
        {
            if (tempTunnelId is not null) _sshTunnels.Close(tempTunnelId);
        }
    }

    private async Task<JsonNode?> QuickConnectAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        var requestedId = RpcParams.Text(parameters, "id")?.Trim();
        string connectionId;
        if (string.IsNullOrEmpty(requestedId))
        {
            connectionId = QuickConnectionPrefix + Guid.NewGuid().ToString("N")[..12];
        }
        else if (requestedId.StartsWith(QuickConnectionPrefix, StringComparison.Ordinal) && requestedId.Length > QuickConnectionPrefix.Length)
        {
            connectionId = requestedId;
        }
        else
        {
            throw RpcError.InvalidParams("quick-connect id must start with 'quick:'");
        }

        var useSaved = RpcParams.Flag(parameters, "useSavedPassword");
        var savePassword = parameters is JsonObject obj && obj.TryGetPropertyValue("savePassword", out var sp) && sp is JsonValue spv
            ? spv.GetValueKind() != System.Text.Json.JsonValueKind.False
            : true;

        string? passwordOverride = null;
        if (useSaved)
        {
            passwordOverride = _quickSecrets.TryGet(connectionId)
                ?? throw RpcError.Plugin(ErrorKinds.InvalidInput, "No saved password found for this connection profile.");
        }

        var endpoint = DbxConnectionEndpoint.FromQuickConnect(parameters, connectionId, passwordOverride);
        try
        {
            var effective = endpoint;
            if (endpoint.UsesSshTunnel)
            {
                var (fwdHost, fwdPort) = await _sshTunnels.OpenAsync(
                    connectionId, endpoint.SshHost!, endpoint.SshPort, endpoint.SshUser!, endpoint.SshKeyPath,
                    endpoint.Host, endpoint.Port, Log, cancellation, endpoint.SshProxyJump);
                effective = endpoint.WithForwardedEndpoint(fwdHost, fwdPort);
            }
            else
            {
                _sshTunnels.Close(connectionId);
            }
            var version = await ProbeServerAsync(effective, cancellation);
            _connections.Register(effective);
            if (savePassword)
            {
                if (!_quickSecrets.Save(connectionId, endpoint.Password))
                    Log.Warn($"OS credential store unavailable; password for {connectionId} was not persisted to disk.");
            }
            else
            {
                _quickSecrets.Delete(connectionId);
            }
            Log.Info($"Quick-connected {endpoint}, server {version}");
            return new JsonObject
            {
                ["id"] = endpoint.Id,
                ["name"] = endpoint.Name,
                ["host"] = endpoint.Host,
                ["port"] = endpoint.Port,
                ["username"] = endpoint.UserName,
                ["database"] = endpoint.Database,
                ["version"] = version,
                ["quick"] = true,
                ["hasSavedPassword"] = _quickSecrets.HasSecret(connectionId)
            };
        }
        catch (Exception error) when (error is MySqlException or TimeoutException or IOException)
        {
            _sshTunnels.Close(connectionId);
            Log.Warn($"Quick-connect failed for {endpoint}: {error.Message}");
            throw RpcError.Plugin(ErrorKinds.Mysql, DescribeMySqlError(error));
        }
    }

    private async Task<JsonNode?> QuickDisconnectAsync(JsonNode? parameters)
    {
        var connectionId = RpcParams.Text(parameters, "connectionId")?.Trim();
        if (string.IsNullOrEmpty(connectionId) || !connectionId.StartsWith(QuickConnectionPrefix, StringComparison.Ordinal))
            throw RpcError.InvalidParams("only quick debug connections can be disconnected via quickDisconnect");

        var deleteSecret = RpcParams.Flag(parameters, "deleteSecret");
        if (deleteSecret) _quickSecrets.Delete(connectionId);

        if (_connections.Remove(connectionId) is { } endpoint)
            Log.Info($"Quick-disconnected {endpoint}");
        await EndSessionsOfAsync(connectionId, SessionReasons.ConnectionClosed);
        _sshTunnels.Close(connectionId);
        return new JsonObject { ["ok"] = true };
    }

    private static async Task<JsonNode?> ServerInfoAsync(
        DbxConnectionEndpoint endpoint, MySqlConnection connection, JsonNode? parameters, CancellationToken cancellation)
    {
        await using var command = new MySqlCommand(
            """
            SELECT VERSION(), CURRENT_USER(), @@log_bin, @@read_only, @@character_set_server,
                   @@collation_server, @@sql_mode
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellation);
        await reader.ReadAsync(cancellation);
        var version = reader.GetString(0);
        var dialect = version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase) ? "mariadb" : "mysql";
        return new JsonObject
        {
            ["version"] = version,
            ["dialect"] = dialect,
            ["currentUser"] = reader.GetString(1),
            ["logBin"] = reader.GetInt64(2) != 0,
            ["readOnly"] = reader.GetInt64(3) != 0,
            ["characterSetServer"] = reader.GetString(4),
            ["collationServer"] = reader.GetString(5),
            ["sqlMode"] = reader.GetString(6),
            ["engineSchema"] = endpoint.EngineSchema
        };
    }

    private static async Task<JsonNode?> ListObjectsAsync(
        DbxConnectionEndpoint endpoint, MySqlConnection connection, JsonNode? parameters, CancellationToken cancellation)
    {
        var objects = await RoutineCatalog.ListAllAsync(connection, cancellation);
        return new JsonObject
        {
            ["databases"] = new JsonArray(objects.Databases.Select(name => (JsonNode)JsonValue.Create(name)).ToArray()),
            ["routines"] = MapBySchema(objects.Routines.Select(entry => (entry.Key, entry.Value)), routines => new JsonArray(
                routines.Select(routine => (JsonNode)new JsonObject
                {
                    ["name"] = routine.Name,
                    ["type"] = routine.Type,
                    ["returnType"] = routine.ReturnType,
                    ["comment"] = routine.Comment
                }).ToArray())),
            ["triggers"] = MapBySchema(objects.Triggers.Select(entry => (entry.Key, entry.Value)), triggers => new JsonArray(
                triggers.Select(trigger => (JsonNode)new JsonObject
                {
                    ["name"] = trigger.Name,
                    ["table"] = trigger.Table,
                    ["timing"] = trigger.Timing,
                    ["event"] = trigger.Event
                }).ToArray())),
            ["events"] = MapBySchema(objects.Events.Select(entry => (entry.Key, entry.Value)), events => new JsonArray(
                events.Select(ev => (JsonNode)new JsonObject
                {
                    ["name"] = ev.Name,
                    ["status"] = ev.Status,
                    ["eventType"] = ev.EventType,
                    ["schedule"] = ev.Schedule
                }).ToArray())),
            ["tables"] = MapBySchema(objects.Tables.Select(entry => (entry.Key, entry.Value)), tables => new JsonArray(
                tables.Select(table => (JsonNode)new JsonObject
                {
                    ["name"] = table.Name,
                    ["type"] = table.Type
                }).ToArray()))
        };
    }

    /// <summary>Builds a JSON object keyed by schema name.</summary>
    private static JsonObject MapBySchema<T>(
        IEnumerable<(string Schema, T Value)> entries, Func<T, JsonNode> convert)
    {
        var map = new JsonObject();
        foreach (var (schema, value) in entries) map[schema] = convert(value);
        return map;
    }

    private static async Task<JsonNode?> GetRoutineAsync(
        DbxConnectionEndpoint endpoint, MySqlConnection connection, JsonNode? parameters, CancellationToken cancellation)
    {
        var (schema, name, type) = RoutineKey(parameters);
        var source = await RoutineCatalog.GetRoutineAsync(connection, schema, name, type, cancellation);
        if (source is null) throw RpcError.Plugin(ErrorKinds.NotFound, $"Routine not found: {type} {schema}.{name}");
        return new JsonObject
        {
            ["database"] = schema,
            ["name"] = source.Name,
            ["type"] = source.Type,
            ["source"] = source.CreateStatement,
            ["sqlMode"] = source.SqlMode,
            ["characterSetClient"] = source.CharacterSetClient,
            ["collationConnection"] = source.CollationConnection,
            ["databaseCollation"] = source.DatabaseCollation
        };
    }

    private static async Task<JsonNode?> GetTriggerAsync(
        DbxConnectionEndpoint endpoint, MySqlConnection connection, JsonNode? parameters, CancellationToken cancellation)
    {
        var schema = RequireSchema(parameters);
        var name = RpcParams.RequireText(parameters, "name");
        if (!SqlIdent.IsValid(name)) throw RpcError.Plugin(ErrorKinds.InvalidInput, "Trigger name is not a valid MySQL identifier");

        var source = await RoutineCatalog.GetTriggerAsync(connection, schema, name, cancellation);
        if (source is null) throw RpcError.Plugin(ErrorKinds.NotFound, $"Trigger not found: {schema}.{name}");
        return new JsonObject { ["database"] = schema, ["name"] = name, ["type"] = "TRIGGER", ["source"] = source };
    }

    /// <summary><c>debug/getTable</c>: the statement that creates a table or a view.</summary>
    private static async Task<JsonNode?> GetTableAsync(
        DbxConnectionEndpoint endpoint, MySqlConnection connection, JsonNode? parameters, CancellationToken cancellation)
    {
        var schema = RequireSchema(parameters);
        var name = RpcParams.RequireText(parameters, "name");
        if (!SqlIdent.IsValid(name)) throw RpcError.Plugin(ErrorKinds.InvalidInput, "Table name is not a valid MySQL identifier");

        var source = await RoutineCatalog.GetTableAsync(connection, schema, name, cancellation);
        if (source is null) throw RpcError.Plugin(ErrorKinds.NotFound, $"Table not found: {schema}.{name}");
        return new JsonObject { ["database"] = schema, ["name"] = name, ["type"] = source.Type, ["source"] = source.Definition };
    }

    /// <summary><c>debug/getTableColumns</c>: column names grouped by table/view for editor autocomplete.</summary>
    private static async Task<JsonNode?> GetTableColumnsAsync(
        DbxConnectionEndpoint endpoint, MySqlConnection connection, JsonNode? parameters, CancellationToken cancellation)
    {
        var schema = RequireSchema(parameters);
        List<string>? filter = null;
        if (parameters?["tables"] is JsonArray arr && arr.Count > 0)
        {
            filter = [];
            foreach (var item in arr)
            {
                if (item is JsonValue v && v.TryGetValue(out string? tbl) && !string.IsNullOrWhiteSpace(tbl) && SqlIdent.IsValid(tbl))
                    filter.Add(tbl);
            }
        }
        var cols = await RoutineCatalog.GetTableColumnsAsync(connection, schema, filter, cancellation);
        var map = new JsonObject();
        foreach (var (table, list) in cols)
            map[table] = new JsonArray(list.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray());
        return new JsonObject { ["database"] = schema, ["columns"] = map };
    }

    /// <summary>
    /// <c>debug/saveRoutine</c>: compiles and saves edited CREATE PROCEDURE / FUNCTION / TRIGGER / EVENT DDL on the server.
    /// Keeps a backup of the previous definition and restores it automatically if the new DDL fails to compile.
    /// </summary>
    private async Task<JsonNode?> SaveRoutineAsync(
        DbxConnectionEndpoint endpoint, MySqlConnection connection, JsonNode? parameters, CancellationToken cancellation)
    {
        var connectionId = RpcParams.RequireText(parameters, "connectionId");
        if (FindLiveSession(connectionId) is not null)
            throw RpcError.Plugin(ErrorKinds.SessionActive, "Stop the active debug session before modifying a routine.");

        var (schema, name, type) = RoutineKey(parameters);
        var newSource = RpcParams.RequireText(parameters, "source").Trim();
        if (newSource.EndsWith(';')) newSource = newSource[..^1].TrimEnd();

        var backup = await RoutineAsWrittenAsync(connection, endpoint, schema, name, type, cancellation);

        // Guard against accidental in-place rename before dropping the original routine.
        try
        {
            var parsed = Sql.RoutineInstrumentation.Split(newSource, backup?.SqlMode ?? "");
            if (!string.IsNullOrEmpty(parsed.Name) && !parsed.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                throw RpcError.Plugin(ErrorKinds.InvalidInput,
                    $"Routine header must keep the name `{name}` (found `{parsed.Name}`).");
            if (!string.IsNullOrEmpty(parsed.Schema) && !parsed.Schema.Equals(schema, StringComparison.OrdinalIgnoreCase))
                throw RpcError.Plugin(ErrorKinds.InvalidInput,
                    $"Routine header must stay in schema `{schema}` (found `{parsed.Schema}`).");
        }
        catch (Sql.SqlParseException)
        {
            // Let MySQL report the exact DDL syntax error if the header is malformed.
        }

        await connection.ChangeDatabaseAsync(schema, cancellation);

        if (backup is not null && !string.IsNullOrEmpty(backup.CharacterSetClient))
        {
            await using var namesCmd = new MySqlCommand(
                "SET NAMES ?charset" + (string.IsNullOrEmpty(backup.CollationConnection) ? "" : " COLLATE ?collation"),
                connection);
            namesCmd.Parameters.AddWithValue("charset", backup.CharacterSetClient);
            if (!string.IsNullOrEmpty(backup.CollationConnection))
                namesCmd.Parameters.AddWithValue("collation", backup.CollationConnection);
            await namesCmd.ExecuteNonQueryAsync(cancellation);
        }

        if (backup is not null && !string.IsNullOrEmpty(backup.SqlMode))
        {
            await using var modeCmd = new MySqlCommand("SET SESSION sql_mode = ?mode", connection);
            modeCmd.Parameters.AddWithValue("mode", backup.SqlMode);
            await modeCmd.ExecuteNonQueryAsync(cancellation);
        }

        await using (var drop = new MySqlCommand($"DROP {type} IF EXISTS {SqlIdent.QuoteQualified(schema, name)}", connection))
            await drop.ExecuteNonQueryAsync(cancellation);

        try
        {
            await using var create = new MySqlCommand(newSource, connection);
            await create.ExecuteNonQueryAsync(cancellation);
        }
        catch (MySqlException error)
        {
            if (backup is not null)
            {
                try
                {
                    if (!string.IsNullOrEmpty(backup.CharacterSetClient))
                    {
                        await using var restoreNames = new MySqlCommand(
                            "SET NAMES ?charset" + (string.IsNullOrEmpty(backup.CollationConnection) ? "" : " COLLATE ?collation"),
                            connection);
                        restoreNames.Parameters.AddWithValue("charset", backup.CharacterSetClient);
                        if (!string.IsNullOrEmpty(backup.CollationConnection))
                            restoreNames.Parameters.AddWithValue("collation", backup.CollationConnection);
                        await restoreNames.ExecuteNonQueryAsync(CancellationToken.None);
                    }
                    if (!string.IsNullOrEmpty(backup.SqlMode))
                    {
                        await using var restoreMode = new MySqlCommand("SET SESSION sql_mode = ?mode", connection);
                        restoreMode.Parameters.AddWithValue("mode", backup.SqlMode);
                        await restoreMode.ExecuteNonQueryAsync(CancellationToken.None);
                    }
                    await using var restore = new MySqlCommand(backup.CreateStatement.TrimEnd(), connection);
                    await restore.ExecuteNonQueryAsync(CancellationToken.None);
                }
                catch (Exception restoreError)
                {
                    Log.Error($"Failed to restore {type} {schema}.{name} after compile error", restoreError);
                }
            }
            throw MysqlError(error);
        }

        return await PrepareAsync(endpoint, connection, parameters, cancellation);
    }

    /// <summary>
    /// <c>debug/dropObject</c>: drops a stored PROCEDURE, FUNCTION, TRIGGER, or EVENT when no debug session is active.
    /// </summary>
    private async Task<JsonNode?> DropObjectAsync(
        DbxConnectionEndpoint endpoint, MySqlConnection connection, JsonNode? parameters, CancellationToken cancellation)
    {
        var connectionId = RpcParams.RequireText(parameters, "connectionId");
        if (FindLiveSession(connectionId) is not null)
            throw RpcError.Plugin(ErrorKinds.SessionActive, "Stop the active debug session before dropping an object.");

        var (schema, name, type) = RoutineKey(parameters);
        await using var cmd = new MySqlCommand($"DROP {type} IF EXISTS {SqlIdent.QuoteQualified(schema, name)}", connection);
        await cmd.ExecuteNonQueryAsync(cancellation);
        Log.Info($"Dropped {type} {schema}.{name}");
        return new JsonObject { ["ok"] = true, ["database"] = schema, ["name"] = name, ["type"] = type };
    }

    /// <summary>
    /// <c>debug/explain</c>: runs MySQL <c>EXPLAIN</c> (tabular + JSON) or <c>EXPLAIN ANALYZE</c>
    /// (wrapped in a rollback transaction for safety) on a single SELECT/DML statement.
    /// </summary>
    private static async Task<JsonNode?> ExplainSqlAsync(
        DbxConnectionEndpoint endpoint, MySqlConnection connection, JsonNode? parameters, CancellationToken cancellation)
    {
        var schema = RequireSchema(parameters);
        var rawSql = RpcParams.RequireText(parameters, "sql").Trim();
        var analyze = RpcParams.Flag(parameters, "analyze");

        var tokens = Sql.SqlLexer.Tokenize(rawSql);
        if (tokens.Count <= 1)
            throw RpcError.Plugin(ErrorKinds.InvalidInput, "SQL statement is empty.");
        var lastIdx = tokens.Count - 2;
        if (tokens[lastIdx].IsSymbol(";")) lastIdx--;
        if (lastIdx < 0)
            throw RpcError.Plugin(ErrorKinds.InvalidInput, "SQL statement is empty.");
        for (var i = 0; i <= lastIdx; i++)
        {
            if (tokens[i].IsSymbol(";"))
                throw RpcError.Plugin(ErrorKinds.InvalidInput, "EXPLAIN supports a single SQL statement at a time.");
        }
        var first = tokens[0];
        if (!first.IsAny("SELECT", "WITH", "TABLE", "INSERT", "UPDATE", "DELETE", "REPLACE"))
            throw RpcError.Plugin(ErrorKinds.InvalidInput, $"EXPLAIN only supports SELECT / WITH / INSERT / UPDATE / DELETE / REPLACE (got {first.Text}).");

        var stmt = rawSql[..tokens[lastIdx].End].Trim();
        await connection.ChangeDatabaseAsync(schema, cancellation);

        var columns = new JsonArray();
        var rows = new JsonArray();
        var warnings = new JsonArray();
        string? jsonPlan = null;
        string? analyzeTree = null;

        // 1. Classic tabular EXPLAIN
        await using (var cmd = new MySqlCommand($"EXPLAIN {stmt}", connection) { CommandTimeout = 15 })
        await using (var reader = await cmd.ExecuteReaderAsync(cancellation))
        {
            for (var i = 0; i < reader.FieldCount; i++)
                columns.Add((JsonNode)JsonValue.Create(reader.GetName(i))!);
            while (await reader.ReadAsync(cancellation))
            {
                var row = new JsonArray();
                for (var i = 0; i < reader.FieldCount; i++)
                    row.Add((JsonNode?)(reader.IsDBNull(i) ? null : JsonValue.Create(MySqlText.Of(reader.GetValue(i)))));
                rows.Add((JsonNode)row);
            }
        }

        // 2. EXPLAIN FORMAT=JSON (best effort)
        try
        {
            await using var jsonCmd = new MySqlCommand($"EXPLAIN FORMAT=JSON {stmt}", connection) { CommandTimeout = 15 };
            jsonPlan = (await jsonCmd.ExecuteScalarAsync(cancellation))?.ToString();
        }
        catch (MySqlException)
        {
        }

        // 3. Optional EXPLAIN ANALYZE (MySQL 8.0.18+ / MariaDB ANALYZE), wrapped in ROLLBACK transaction
        //    Also captures SHOW SESSION STATUS counter deltas & elapsed duration for Query Profiler comparison.
        double? durationMs = null;
        JsonObject? statusMetrics = null;
        if (analyze)
        {
            await using (var tx = new MySqlCommand("START TRANSACTION", connection))
                await tx.ExecuteNonQueryAsync(cancellation);
            try
            {
                var beforeStatus = await ReadProfilerStatusAsync(connection, cancellation);
                var swStart = System.Diagnostics.Stopwatch.GetTimestamp();
                await using var anCmd = new MySqlCommand($"EXPLAIN ANALYZE {stmt}", connection) { CommandTimeout = 20 };
                var sb = new System.Text.StringBuilder();
                await using (var anReader = await anCmd.ExecuteReaderAsync(cancellation))
                {
                    while (await anReader.ReadAsync(cancellation))
                    {
                        if (!anReader.IsDBNull(0)) sb.AppendLine(MySqlText.Of(anReader.GetValue(0)));
                    }
                }
                durationMs = Math.Round(System.Diagnostics.Stopwatch.GetElapsedTime(swStart).TotalMilliseconds, 2);
                analyzeTree = sb.ToString().TrimEnd();

                var afterStatus = await ReadProfilerStatusAsync(connection, cancellation);
                statusMetrics = new JsonObject();
                foreach (var (metric, afterVal) in afterStatus)
                {
                    var beforeVal = beforeStatus.TryGetValue(metric, out var b) ? b : 0L;
                    var delta = Math.Max(0L, afterVal - beforeVal);
                    statusMetrics[metric] = delta;
                }
            }
            catch (MySqlException ex)
            {
                warnings.Add((JsonNode)JsonValue.Create($"EXPLAIN ANALYZE unavailable: {ex.Message}")!);
            }
            finally
            {
                try
                {
                    await using var rb = new MySqlCommand("ROLLBACK", connection);
                    await rb.ExecuteNonQueryAsync(CancellationToken.None);
                }
                catch { }
            }
        }

        return new JsonObject
        {
            ["database"] = schema,
            ["sql"] = stmt,
            ["columns"] = columns,
            ["rows"] = rows,
            ["jsonPlan"] = jsonPlan,
            ["analyzeTree"] = analyzeTree,
            ["durationMs"] = durationMs,
            ["statusMetrics"] = statusMetrics,
            ["warnings"] = warnings,
        };
    }

    private static readonly string[] ProfilerStatusNames =
    [
        "Handler_read_first",
        "Handler_read_key",
        "Handler_read_next",
        "Handler_read_prev",
        "Handler_read_rnd",
        "Handler_read_rnd_next",
        "Created_tmp_tables",
        "Created_tmp_disk_tables",
        "Sort_rows",
        "Sort_merge_passes",
        "Select_scan",
        "Select_full_join",
        "Innodb_rows_read",
        "Innodb_buffer_pool_read_requests",
        "Innodb_buffer_pool_reads",
    ];

    private static async Task<Dictionary<string, long>> ReadProfilerStatusAsync(MySqlConnection connection, CancellationToken cancellation)
    {
        var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var inList = string.Join(", ", ProfilerStatusNames.Select(n => $"'{n}'"));
        await using var cmd = new MySqlCommand($"SHOW SESSION STATUS WHERE Variable_name IN ({inList})", connection) { CommandTimeout = 10 };
        await using var reader = await cmd.ExecuteReaderAsync(cancellation);
        while (await reader.ReadAsync(cancellation))
        {
            var key = reader.GetString(0);
            if (long.TryParse(reader.IsDBNull(1) ? "0" : MySqlText.Of(reader.GetValue(1)), System.Globalization.CultureInfo.InvariantCulture, out var val))
                map[key] = val;
        }
        return map;
    }

    /// <summary>
    /// <c>debug/findReferences</c>: scans routines, triggers, and events in the target schema to
    /// build a Call Hierarchy / References view (incoming callers &amp; outgoing callees with line numbers).
    /// </summary>
    private static async Task<JsonNode?> FindReferencesAsync(
        DbxConnectionEndpoint endpoint, MySqlConnection connection, JsonNode? parameters, CancellationToken cancellation)
    {
        var schema = RequireSchema(parameters);
        var targetName = RpcParams.RequireText(parameters, "name").Trim();
        var targetKind = (RpcParams.Text(parameters, "type") ?? "PROCEDURE").ToUpperInvariant();
        if (!SqlIdent.IsValid(targetName))
            throw RpcError.Plugin(ErrorKinds.InvalidInput, "Object name is not a valid MySQL identifier");

        // Load catalog of routines, triggers, events, and tables/views in this schema.
        var defs = new List<(string Kind, string Name, string Definition)>();
        var knownProcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var knownFuncs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var knownTables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        await using (var rCmd = new MySqlCommand(
            "SELECT ROUTINE_TYPE, ROUTINE_NAME, ROUTINE_DEFINITION FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = ?s",
            connection) { CommandTimeout = 15 })
        {
            rCmd.Parameters.AddWithValue("s", schema);
            await using var rdr = await rCmd.ExecuteReaderAsync(cancellation);
            while (await rdr.ReadAsync(cancellation))
            {
                var rType = rdr.GetString(0).ToUpperInvariant();
                var rName = rdr.GetString(1);
                var body = rdr.IsDBNull(2) ? "" : rdr.GetString(2);
                defs.Add((rType, rName, body));
                if (rType == "PROCEDURE") knownProcs.Add(rName);
                else if (rType == "FUNCTION") knownFuncs.Add(rName);
            }
        }

        var tableTriggers = new List<(string Name, string Table)>();
        await using (var tCmd = new MySqlCommand(
            "SELECT TRIGGER_NAME, ACTION_STATEMENT, EVENT_OBJECT_TABLE FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = ?s",
            connection) { CommandTimeout = 15 })
        {
            tCmd.Parameters.AddWithValue("s", schema);
            await using var rdr = await tCmd.ExecuteReaderAsync(cancellation);
            while (await rdr.ReadAsync(cancellation))
            {
                var tName = rdr.GetString(0);
                var body = rdr.IsDBNull(1) ? "" : rdr.GetString(1);
                var tbl = rdr.IsDBNull(2) ? "" : rdr.GetString(2);
                defs.Add(("TRIGGER", tName, body));
                if (targetKind is "TABLE" or "VIEW" && tbl.Equals(targetName, StringComparison.OrdinalIgnoreCase))
                    tableTriggers.Add((tName, tbl));
            }
        }

        try
        {
            await using var eCmd = new MySqlCommand(
                "SELECT EVENT_NAME, EVENT_DEFINITION FROM information_schema.EVENTS WHERE EVENT_SCHEMA = ?s",
                connection) { CommandTimeout = 15 };
            eCmd.Parameters.AddWithValue("s", schema);
            await using var rdr = await eCmd.ExecuteReaderAsync(cancellation);
            while (await rdr.ReadAsync(cancellation))
            {
                var eName = rdr.GetString(0);
                var body = rdr.IsDBNull(1) ? "" : rdr.GetString(1);
                defs.Add(("EVENT", eName, body));
            }
        }
        catch (MySqlException)
        {
            // Some restricted accounts cannot read information_schema.EVENTS.
        }

        await using (var tblCmd = new MySqlCommand(
            "SELECT TABLE_NAME, TABLE_TYPE FROM information_schema.TABLES WHERE TABLE_SCHEMA = ?s",
            connection) { CommandTimeout = 15 })
        {
            tblCmd.Parameters.AddWithValue("s", schema);
            await using var rdr = await tblCmd.ExecuteReaderAsync(cancellation);
            while (await rdr.ReadAsync(cancellation))
            {
                var name = rdr.GetString(0);
                var tType = rdr.GetString(1).Contains("VIEW", StringComparison.OrdinalIgnoreCase) ? "VIEW" : "TABLE";
                knownTables[name] = tType;
            }
        }

        var callers = new JsonArray();
        var callees = new JsonArray();
        var seenCaller = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenCallee = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (tName, tbl) in tableTriggers)
        {
            if (seenCaller.Add($"TRIGGER:{tName}:1"))
            {
                callers.Add((JsonNode)new JsonObject
                {
                    ["database"] = schema,
                    ["name"] = tName,
                    ["type"] = "TRIGGER",
                    ["line"] = 1,
                    ["snippet"] = $"ON `{tbl}`",
                });
            }
        }

        static string LineSnippet(string text, int lineNo)
        {
            var lines = text.Split('\n');
            if (lineNo < 1 || lineNo > lines.Length) return "";
            var s = lines[lineNo - 1].Trim();
            return s.Length > 120 ? s[..120] + "…" : s;
        }

        static int LineOfOffset(string text, int offset)
        {
            var line = 1;
            var limit = Math.Min(offset, text.Length);
            for (var i = 0; i < limit; i++)
                if (text[i] == '\n') line++;
            return line;
        }

        foreach (var (kind, name, body) in defs)
        {
            if (string.IsNullOrWhiteSpace(body)) continue;
            var isSelf = kind.Equals(targetKind, StringComparison.OrdinalIgnoreCase)
                && name.Equals(targetName, StringComparison.OrdinalIgnoreCase);

            var tokens = Sql.SqlLexer.Tokenize(body);
            for (var i = 0; i < tokens.Count - 1; i++)
            {
                var tok = tokens[i];
                if (!tok.IsIdentifier) continue;

                var prev = i > 0 ? tokens[i - 1] : null;
                var next = i + 1 < tokens.Count - 1 ? tokens[i + 1] : null;

                // Resolve optional `schema.ident` qualification.
                string? refSchema = null;
                var identTok = tok;
                var afterTok = next;
                if (next is not null && next.IsSymbol(".") && i + 2 < tokens.Count - 1 && tokens[i + 2].IsIdentifier)
                {
                    refSchema = tok.IdentifierText;
                    identTok = tokens[i + 2];
                    afterTok = i + 3 < tokens.Count - 1 ? tokens[i + 3] : null;
                }
                else if (prev is not null && prev.IsSymbol("."))
                {
                    continue;
                }

                if (refSchema is not null && !refSchema.Equals(schema, StringComparison.OrdinalIgnoreCase))
                    continue;

                var refName = identTok.IdentifierText;
                string? detectedKind = null;
                if (prev is not null && prev.Is("CALL"))
                    detectedKind = "PROCEDURE";
                else if (afterTok is not null && afterTok.IsSymbol("(") && knownFuncs.Contains(refName))
                    detectedKind = "FUNCTION";
                else if (prev is not null && prev.IsAny("FROM", "JOIN", "INTO", "UPDATE", "TABLE") && knownTables.TryGetValue(refName, out var tt))
                    detectedKind = tt;

                if (detectedKind is null) continue;

                var lineNo = LineOfOffset(body, identTok.Start);
                var snippet = LineSnippet(body, lineNo);

                if (isSelf)
                {
                    if (refName.Equals(targetName, StringComparison.OrdinalIgnoreCase) && detectedKind.Equals(targetKind, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var dedup = $"{detectedKind}:{refName}:{lineNo}";
                    if (seenCallee.Add(dedup))
                    {
                        callees.Add((JsonNode)new JsonObject
                        {
                            ["database"] = schema,
                            ["name"] = refName,
                            ["type"] = detectedKind,
                            ["line"] = lineNo,
                            ["snippet"] = snippet,
                        });
                    }
                }
                else if (refName.Equals(targetName, StringComparison.OrdinalIgnoreCase))
                {
                    var kindMatch = targetKind == detectedKind
                        || (targetKind is "TABLE" or "VIEW" && detectedKind is "TABLE" or "VIEW");
                    if (!kindMatch) continue;
                    var dedup = $"{kind}:{name}:{lineNo}";
                    if (seenCaller.Add(dedup))
                    {
                        callers.Add((JsonNode)new JsonObject
                        {
                            ["database"] = schema,
                            ["name"] = name,
                            ["type"] = kind,
                            ["line"] = lineNo,
                            ["snippet"] = snippet,
                        });
                    }
                }
            }
        }

        return new JsonObject
        {
            ["database"] = schema,
            ["name"] = targetName,
            ["type"] = targetKind,
            ["callers"] = callers,
            ["callees"] = callees,
        };
    }

    private static string RequireSchema(JsonNode? parameters)
    {
        var schema = RpcParams.RequireText(parameters, "database");
        if (!SqlIdent.IsValid(schema)) throw RpcError.Plugin(ErrorKinds.InvalidInput, "Database name is not a valid MySQL identifier");
        return schema;
    }
}
