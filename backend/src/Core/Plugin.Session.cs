using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DbxMySqlDebugger.Connections;
using DbxMySqlDebugger.Engine;
using DbxMySqlDebugger.Metadata;
using DbxMySqlDebugger.MySql;
using DbxMySqlDebugger.Protocol;
using DbxMySqlDebugger.Sql;
using MySqlConnector;

namespace DbxMySqlDebugger;

/// <summary>
/// Debug sessions: what the UI needs to offer a routine, and starting, steering and
/// following a session. A session outlives the request that started it, so the UI follows
/// it through snapshots that carry everything it shows (see <see cref="SessionSnapshot"/>).
/// </summary>
public sealed partial class Plugin
{
    /// <summary>The routine the user starts is the first unit of its session.</summary>
    private const int EntryUnit = 1;

    /// <summary>
    /// How long the UI may stay silent before a session that is not over is stopped. The
    /// UI keeps asking while it shows a session, so a session whose workbench was closed,
    /// or lost its host, is ended and its routine put back, instead of staying stopped
    /// until it times out.
    /// </summary>
    public static TimeSpan SessionLease { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How long <c>debug/waitEvent</c> waits for a change when the UI does not say: under the usual request timeout of the host.</summary>
    private static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(90);

    private sealed class SessionEntry
    {
        public required string ConnectionId { get; init; }
        public required DebugSession Session { get; init; }

        /// <summary>When the UI last asked about the session.</summary>
        public DateTime Contact { get; set; } = DateTime.UtcNow;
    }

    /// <summary>
    /// The latest session of every connection that started one, by connection id: a
    /// connection has one session at a time, and the one it had stays to be read until
    /// another starts.
    /// </summary>
    private readonly Dictionary<string, SessionEntry> _sessions = new(StringComparer.Ordinal);
    private readonly object _sessionGate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private JsonRpcServer? _server;
    private Task? _watchdog;

    /// <summary>Connects the plugin to its transport, for telling the UI about sessions without being asked.</summary>
    public void Attach(JsonRpcServer server) => _server = server;

    private Task<JsonNode?> HandleSessionAsync(string method, JsonNode? parameters, CancellationToken cancellation) => method switch
    {
        "debug/prepare" => WithConnectionAsync(parameters, PrepareAsync, cancellation),
        "debug/prepareScript" => Task.FromResult(PrepareScript(parameters)),
        "debug/start" => StartSessionAsync(parameters, cancellation),
        "debug/startAttach" => StartAttachSessionAsync(parameters, cancellation),
        "debug/startScript" => StartScriptSessionAsync(parameters, cancellation),
        "debug/runFunction" => RunFunctionAsync(parameters, cancellation),
        // No session to tell of is an empty answer and not a failure: every workbench asks when it opens.
        "debug/state" => Task.FromResult(FindKnownSession(parameters) is { } known
            ? SessionSnapshot.Of(known.Session, includeUnits: true).ToJson()
            : null),
        "debug/continue" => ResumeSessionAsync(parameters),
        "debug/pause" => PauseSessionAsync(parameters, cancellation),
        "debug/stop" => StopSessionAsync(parameters),
        "debug/setBreakpoints" => SetSessionBreakpointsAsync(parameters, cancellation),
        "debug/enableBreakpoints" => EnableSessionBreakpointsAsync(parameters, cancellation),
        "debug/setWatchpoints" => Task.FromResult(SetSessionWatchpoints(parameters)),
        "debug/waitEvent" => WaitSessionEventAsync(parameters, cancellation),
        "debug/evaluate" => EvaluateSessionAsync(parameters, cancellation),
        "debug/setVariable" => SetSessionVariableAsync(parameters, cancellation),
        "debug/setOptions" => SetSessionOptionsAsync(parameters, cancellation),
        _ => throw RpcError.MethodNotFound(method)
    };

    // ------------------------------------------------------------ before a session

    /// <summary>
    /// <c>debug/prepare</c>: what the UI needs to offer the routine for debugging, which
    /// is what <c>debug/getRoutine</c> gives plus the parameters and the lines the
    /// statements are on. Nothing on the server changes. A routine that cannot be
    /// instrumented still has its source here, with the reason in <c>issue</c>.
    /// </summary>
    private async Task<JsonNode?> PrepareAsync(
        DbxConnectionEndpoint endpoint, MySqlConnection connection, JsonNode? parameters, CancellationToken cancellation)
    {
        var (schema, name, type) = RoutineKey(parameters);

        // A routine of this connection's session is told of from the session. On the
        // server it is its instrumented form until the session has ended, which is not
        // a routine of the user's and cannot be instrumented a second time.
        var session = FindKnownSession(parameters)?.Session;
        if (session is { Result: null } && session.Units.FirstOrDefault(unit =>
                unit.ObjectType == type
                && unit.Schema.Equals(schema, StringComparison.OrdinalIgnoreCase)
                && unit.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } known)
        {
            var inSession = PreparedRoutine(schema, new RoutineSource(
                name, type, known.OriginalStatement, known.SqlMode, known.CharacterSetClient, known.CollationConnection, ""));
            inSession["unit"] = SessionSnapshot.ToJson(SessionSnapshot.Describe(known));
            return inSession;
        }

        var source = await RoutineAsWrittenAsync(connection, endpoint, schema, name, type, cancellation)
            ?? throw RpcError.Plugin(ErrorKinds.NotFound, $"Routine not found: {type} {schema}.{name}");
        var prepared = PreparedRoutine(schema, source);
        var pauseOnExit = RpcParams.Flag(parameters, "pauseOnExit");
        try
        {
            prepared["unit"] = SessionSnapshot.ToJson(SessionSnapshot.Describe(
                CreateUnit(EntryUnit, type, schema, name, source, endpoint.EngineSchema, pauseOnExit)));
        }
        catch (RpcError error) when (error.Kind == ErrorKinds.UnsupportedRoutine)
        {
            var issue = new JsonObject { ["message"] = error.Detail };
            if (error.Details is JsonObject details && details["line"] is { } line) issue["line"] = line.DeepClone();
            prepared["issue"] = issue;
        }
        return prepared;
    }

    /// <summary>The routine's source as the server records it: what <c>debug/getRoutine</c> gives.</summary>
    private static JsonObject PreparedRoutine(string schema, RoutineSource source) => new()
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

    /// <summary>
    /// Prepares a routine for a session. The settings the server recorded for it go along:
    /// the instrumented routine, and the original when it is put back, have to be created
    /// under the same ones, or the server stores others and the routine means something else.
    /// </summary>
    /// <exception cref="RpcError">The routine cannot be instrumented; the reason is fit to show.</exception>
    private static Unit CreateUnit(
        int id, string type, string schema, string name, RoutineSource source, string engineSchema,
        bool includeExitStop = false, string? attachSessionId = null, int attachParkSecs = 3600)
    {
        try
        {
            if (type.Equals("EVENT", StringComparison.OrdinalIgnoreCase))
            {
                var tempName = $"__dbx_event_{Guid.NewGuid():N}"[..20];
                return UnitFactory.CreateEvent(id, schema, name, tempName, source.CreateStatement, engineSchema,
                    source.SqlMode, source.CharacterSetClient, source.CollationConnection, includeExitStop);
            }
            return UnitFactory.Create(id, type, schema, name, source.CreateStatement, engineSchema,
                source.SqlMode, source.CharacterSetClient, source.CollationConnection, includeExitStop,
                attachSessionId, attachParkSecs);
        }
        catch (SqlParseException failure)
        {
            throw RpcError.Plugin(ErrorKinds.UnsupportedRoutine, failure.Message, new JsonObject { ["line"] = failure.Line });
        }
    }

    /// <summary>The database, name and type of the routine a request names, checked before they reach a statement.</summary>
    private static (string Schema, string Name, string Type) RoutineKey(JsonNode? parameters)
    {
        var schema = RequireSchema(parameters);
        var name = RpcParams.RequireText(parameters, "name");
        var type = (RpcParams.Text(parameters, "type") ?? "PROCEDURE").ToUpperInvariant();
        if (type is not ("PROCEDURE" or "FUNCTION" or "TRIGGER" or "EVENT"))
            throw RpcError.Plugin(ErrorKinds.InvalidInput, "type must be PROCEDURE, FUNCTION, TRIGGER or EVENT");
        if (!SqlIdent.IsValid(name)) throw RpcError.Plugin(ErrorKinds.InvalidInput, "Routine name is not a valid MySQL identifier");
        return (schema, name, type);
    }

    // ------------------------------------------------------------ start

    /// <summary>
    /// <c>debug/start</c>: replaces the routine, and the procedures it calls, and runs it.
    /// Supports Stored Procedures, Stored Functions (lockless), and Triggers (lockless with triggerSql).
    /// The answer comes before anything is replaced on the server, because a session can
    /// run for as long as the routine does; how it goes is in the snapshots that follow.
    /// </summary>
    private async Task<JsonNode?> StartSessionAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        var connectionId = RpcParams.RequireText(parameters, "connectionId");
        var endpoint = _connections.Require(connectionId);
        var (schema, name, type) = RoutineKey(parameters);
        var initial = RpcParams.Text(parameters, "initial")?.ToLowerInvariant() switch
        {
            null or "continue" => StepRequest.Continue,
            "into" => StepRequest.Into,
            var other => throw RpcError.InvalidParams($"'initial' must be continue or into, not {other}.")
        };

        var options = ParseSessionOptions(parameters?["options"]);
        if (type == "TRIGGER" && string.IsNullOrWhiteSpace(options.TriggerSql))
            throw RpcError.Plugin(ErrorKinds.InvalidInput,
                "Debugging a trigger requires a triggering SQL statement (options.triggerSql), e.g. INSERT / UPDATE / DELETE on the target table.");
        var requestedUnitBps = CollectEnabledBreakpointRoutines(parameters?["unitBreakpoints"]);

        lock (_sessionGate)
        {
            if (_sessions.TryGetValue(connectionId, out var running) && running.Session.Result is null)
                throw RpcError.Plugin(ErrorKinds.SessionActive,
                    "This connection already has a debug session. Stop it before starting another.");
        }

        SessionPlan plan;
        try
        {
            await using var connection = MySqlFactory.Open(endpoint);
            await connection.OpenAsync(cancellation);
            plan = await PlanAsync(connection, endpoint, type, schema, name, options.InstrumentScope, requestedUnitBps, options.PauseOnExit, cancellation);
        }
        catch (MySqlException error)
        {
            throw MysqlError(error);
        }

        var session = DebugSession.Open(endpoint, Log, plan.Skipped, options);
        foreach (var unit in plan.Units) session.AddUnit(unit);
        foreach (var (parameter, value) in Arguments(parameters?["parameters"], session.Units[0])) session.SetParameter(parameter, value);
        foreach (var bp in BreakpointSpecs(parameters?["breakpoints"], session, EntryUnit))
            session.SetBreakpoint(bp.Unit, bp.Statement, bp.Enabled, bp.Condition, bp.HitCount, bp.LogMessage);
        foreach (var (unit, lines) in UnitBreakpoints(parameters?["unitBreakpoints"], session))
            foreach (var bp in BreakpointSpecs(lines, session, unit.Id))
                session.SetBreakpoint(bp.Unit, bp.Statement, bp.Enabled, bp.Condition, bp.HitCount, bp.LogMessage);
        foreach (var (identity, specs) in DeferredUnitBreakpoints(parameters?["unitBreakpoints"], session))
            session.SetDeferredBreakpoints(identity, specs);
        if (ParseWatchpoints(parameters?["watchpoints"]) is { Count: > 0 } initWatchpoints)
            session.SetWatchpoints(initWatchpoints);

        var entry = new SessionEntry { ConnectionId = connectionId, Session = session };
        long seen = session.Seq;
        lock (_sessionGate)
        {
            _sessions[connectionId] = entry;
            _watchdog ??= Task.Run(WatchAsync);
        }
        _ = FollowAsync(session, seen);
        _ = StartInBackgroundAsync(session, session.Units[0], initial);
        return SessionSnapshot.Of(session, includeUnits: true).ToJson();
    }

    /// <summary>
    /// <c>debug/startAttach</c>: instruments the target Stored Procedure, Function, or Trigger with
    /// an atomic claim hook and listens for an external MySQL client/application to invoke it.
    /// Automatically restores all objects on completion, detach/stop, lease expiry, or crash recovery.
    /// </summary>
    private async Task<JsonNode?> StartAttachSessionAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        var connectionId = RpcParams.RequireText(parameters, "connectionId");
        var endpoint = _connections.Require(connectionId);
        var (schema, name, type) = RoutineKey(parameters);
        if (type == "EVENT")
            throw RpcError.Plugin(ErrorKinds.InvalidInput, "Attach mode supports PROCEDURE, FUNCTION, and TRIGGER (use normal Start for EVENT).");

        var initial = RpcParams.Text(parameters, "initial")?.ToLowerInvariant() switch
        {
            null or "continue" => StepRequest.Continue,
            "into" => StepRequest.Into,
            var other => throw RpcError.InvalidParams($"'initial' must be continue or into, not {other}.")
        };

        var options = ParseSessionOptions(parameters?["options"]) with { AttachMode = true };
        var requestedUnitBps = CollectEnabledBreakpointRoutines(parameters?["unitBreakpoints"]);

        lock (_sessionGate)
        {
            if (_sessions.TryGetValue(connectionId, out var running) && running.Session.Result is null)
                throw RpcError.Plugin(ErrorKinds.SessionActive,
                    "This connection already has a debug session. Stop it before starting another.");
        }

        var sessionId = DebugSession.NewId();
        SessionPlan plan;
        try
        {
            await using var connection = MySqlFactory.Open(endpoint);
            await connection.OpenAsync(cancellation);
            plan = await PlanAsync(connection, endpoint, type, schema, name, options.InstrumentScope, requestedUnitBps, options.PauseOnExit, cancellation,
                attachSessionId: sessionId, attachParkSecs: endpoint.ParkTimeoutSecs);
        }
        catch (MySqlException error)
        {
            throw MysqlError(error);
        }

        var session = DebugSession.Open(endpoint, Log, plan.Skipped, options, sessionId);
        foreach (var unit in plan.Units) session.AddUnit(unit);
        foreach (var bp in BreakpointSpecs(parameters?["breakpoints"], session, EntryUnit))
            session.SetBreakpoint(bp.Unit, bp.Statement, bp.Enabled, bp.Condition, bp.HitCount, bp.LogMessage);
        foreach (var (unit, lines) in UnitBreakpoints(parameters?["unitBreakpoints"], session))
            foreach (var bp in BreakpointSpecs(lines, session, unit.Id))
                session.SetBreakpoint(bp.Unit, bp.Statement, bp.Enabled, bp.Condition, bp.HitCount, bp.LogMessage);
        foreach (var (identity, specs) in DeferredUnitBreakpoints(parameters?["unitBreakpoints"], session))
            session.SetDeferredBreakpoints(identity, specs);
        if (ParseWatchpoints(parameters?["watchpoints"]) is { Count: > 0 } initWatchpoints)
            session.SetWatchpoints(initWatchpoints);

        var entry = new SessionEntry { ConnectionId = connectionId, Session = session };
        long seen = session.Seq;
        lock (_sessionGate)
        {
            _sessions[connectionId] = entry;
            _watchdog ??= Task.Run(WatchAsync);
        }
        _ = FollowAsync(session, seen);
        _ = StartInBackgroundAsync(session, session.Units[0], initial);
        return SessionSnapshot.Of(session, includeUnits: true).ToJson();
    }

    /// <summary>
    /// <c>debug/prepareScript</c>: parses a standalone SQL script locally (no server changes)
    /// and returns its statement map or parse issue. Supports both direct client-side mode
    /// and stored-procedure wrapper mode.
    /// </summary>
    private JsonNode? PrepareScript(JsonNode? parameters)
    {
        var connectionId = RpcParams.RequireText(parameters, "connectionId");
        var endpoint = _connections.Require(connectionId);
        var schema = RequireSchema(parameters);
        var script = RpcParams.RequireText(parameters, "script");
        var displayName = RpcParams.Text(parameters, "name") ?? "script.sql";
        var requestedMode = (RpcParams.Text(parameters, "scriptMode") ?? "auto").ToLowerInvariant();
        var useDirect = UnitFactory.ShouldUseDirectScript(script, requestedMode);
        var response = new JsonObject
        {
            ["database"] = schema,
            ["name"] = displayName,
            ["type"] = "SCRIPT",
            ["source"] = script,
            ["resolvedScriptMode"] = useDirect ? "direct" : "procedure",
        };
        try
        {
            var unit = useDirect
                ? UnitFactory.CreateDirectScript(EntryUnit, schema, displayName, script)
                : UnitFactory.CreateScript(EntryUnit, schema, "__dbx_script_preview", script, endpoint.EngineSchema);
            response["unit"] = SessionSnapshot.ToJson(SessionSnapshot.Describe(unit));
        }
        catch (SqlParseException failure)
        {
            response["issue"] = new JsonObject
            {
                ["message"] = failure.Message,
                ["line"] = failure.Line
            };
        }
        return response;
    }

    /// <summary>
    /// <c>debug/startScript</c>: executes a standalone multi-statement SQL script either in
    /// client-side direct mode (zero DDL, supports USE / DDL / TEMPORARY TABLE / Set Next Statement)
    /// or wrapped in an ephemeral procedure (supports DECLARE / IF / WHILE / LOOP / HANDLER).
    /// </summary>
    private async Task<JsonNode?> StartScriptSessionAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        var connectionId = RpcParams.RequireText(parameters, "connectionId");
        var endpoint = _connections.Require(connectionId);
        var schema = RequireSchema(parameters);
        var script = RpcParams.RequireText(parameters, "script");
        var displayName = RpcParams.Text(parameters, "name") ?? $"__dbx_script_{Guid.NewGuid():N}"[..21];
        var initial = RpcParams.Text(parameters, "initial")?.ToLowerInvariant() switch
        {
            null or "continue" => StepRequest.Continue,
            "into" => StepRequest.Into,
            var other => throw RpcError.InvalidParams($"'initial' must be continue or into, not {other}.")
        };

        var options = ParseSessionOptions(parameters?["options"]);
        var requestedUnitBps = CollectEnabledBreakpointRoutines(parameters?["unitBreakpoints"]);

        lock (_sessionGate)
        {
            if (_sessions.TryGetValue(connectionId, out var running) && running.Session.Result is null)
                throw RpcError.Plugin(ErrorKinds.SessionActive,
                    "This connection already has a debug session. Stop it before starting another.");
        }

        var useDirect = UnitFactory.ShouldUseDirectScript(script, options.ScriptMode);
        var startLine = RpcParams.Int(parameters, "startLine") is { } sl && sl > 1 ? sl : 1;
        var lineOffset = startLine - 1;
        Unit entryUnit;
        try
        {
            if (useDirect)
            {
                entryUnit = UnitFactory.CreateDirectScript(EntryUnit, schema, displayName, script, lineOffset);
            }
            else
            {
                var tempName = $"__dbx_script_{Guid.NewGuid():N}"[..21];
                entryUnit = UnitFactory.CreateScript(EntryUnit, schema, tempName, script, endpoint.EngineSchema, options.PauseOnExit, lineOffset);
            }
        }
        catch (SqlParseException failure)
        {
            throw RpcError.Plugin(ErrorKinds.UnsupportedRoutine, failure.Message, new JsonObject { ["line"] = failure.Line });
        }

        SessionPlan plan;
        if (useDirect)
        {
            plan = new SessionPlan([entryUnit], []);
        }
        else
        {
            try
            {
                await using var connection = MySqlFactory.Open(endpoint);
                await connection.OpenAsync(cancellation);
                var pendingJournals = await LoadPendingJournalsAsync(connection, endpoint, cancellation);
                plan = await PlanCalleesAsync(connection, endpoint, pendingJournals, entryUnit, options.InstrumentScope, requestedUnitBps, options.PauseOnExit, cancellation);
            }
            catch (MySqlException error)
            {
                throw MysqlError(error);
            }
        }

        var session = DebugSession.Open(endpoint, Log, plan.Skipped, options);
        foreach (var unit in plan.Units) session.AddUnit(unit);
        foreach (var bp in BreakpointSpecs(parameters?["breakpoints"], session, EntryUnit))
            session.SetBreakpoint(bp.Unit, bp.Statement, bp.Enabled, bp.Condition, bp.HitCount, bp.LogMessage);
        foreach (var (unit, lines) in UnitBreakpoints(parameters?["unitBreakpoints"], session))
            foreach (var bp in BreakpointSpecs(lines, session, unit.Id))
                session.SetBreakpoint(bp.Unit, bp.Statement, bp.Enabled, bp.Condition, bp.HitCount, bp.LogMessage);
        foreach (var (identity, specs) in DeferredUnitBreakpoints(parameters?["unitBreakpoints"], session))
            session.SetDeferredBreakpoints(identity, specs);
        if (ParseWatchpoints(parameters?["watchpoints"]) is { Count: > 0 } initWatchpoints)
            session.SetWatchpoints(initWatchpoints);

        var entry = new SessionEntry { ConnectionId = connectionId, Session = session };
        long seen = session.Seq;
        lock (_sessionGate)
        {
            _sessions[connectionId] = entry;
            _watchdog ??= Task.Run(WatchAsync);
        }
        _ = FollowAsync(session, seen);
        _ = StartInBackgroundAsync(session, session.Units[0], initial);
        return SessionSnapshot.Of(session, includeUnits: true).ToJson();
    }

    /// <summary>
    /// <c>debug/runFunction</c>: executes a stored function directly (without instrumentation or stepping)
    /// and returns its return value as a <see cref="ResultInfo"/> payload so the UI can show it in Results.
    /// Supports <c>preambleSql</c> and <c>rollbackOnFinish</c>.
    /// </summary>
    private async Task<JsonNode?> RunFunctionAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        var connectionId = RpcParams.RequireText(parameters, "connectionId");
        var endpoint = _connections.Require(connectionId);
        var schema = RequireSchema(parameters);
        var name = RpcParams.RequireText(parameters, "name");
        if (!SqlIdent.IsValid(name))
            throw RpcError.Plugin(ErrorKinds.InvalidInput, "Routine name is not a valid MySQL identifier");

        var options = ParseSessionOptions(parameters?["options"]);
        await using var connection = MySqlFactory.Open(endpoint, schema);
        try
        {
            await connection.OpenAsync(cancellation);
        }
        catch (MySqlException error)
        {
            throw MysqlError(error);
        }

        var source = await RoutineAsWrittenAsync(connection, endpoint, schema, name, "FUNCTION", cancellation)
            ?? throw RpcError.Plugin(ErrorKinds.NotFound, $"Routine not found: FUNCTION {schema}.{name}");
        var parts = RoutineInstrumentation.Split(source.CreateStatement, source.SqlMode);
        var argMap = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        if (parameters?["parameters"] is { } rawParams)
        {
            var values = rawParams switch
            {
                JsonObject map => map.Select(p => (p.Key, p.Value)),
                JsonArray list => list.Select(item => item is JsonObject g
                    ? (RpcParams.RequireText(g, "name"), g["value"])
                    : throw RpcError.InvalidParams("Each parameter must be an object with a name and a value.")),
                _ => throw RpcError.InvalidParams("'parameters' must be an object or an array.")
            };
            foreach (var (paramName, val) in values)
            {
                var spec = parts.Parameters.FirstOrDefault(p => string.Equals(p.Name, paramName, StringComparison.OrdinalIgnoreCase))
                    ?? throw RpcError.Plugin(ErrorKinds.InvalidInput, $"{schema}.{name} has no parameter named {paramName}.");
                argMap[spec.Name] = Argument(spec, val);
            }
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var rolledBack = false;
        var resultsArray = new JsonArray();
        try
        {
            if (options.RollbackOnFinish)
            {
                await using var tx = new MySqlCommand("START TRANSACTION", connection);
                await tx.ExecuteNonQueryAsync(cancellation);
            }
            if (!string.IsNullOrWhiteSpace(options.PreambleSql))
            {
                foreach (var stmt in ExpressionEvaluator.SplitStatements(options.PreambleSql))
                {
                    await using var pre = new MySqlCommand(stmt, connection);
                    await pre.ExecuteNonQueryAsync(cancellation);
                }
            }

            await using var cmd = new MySqlCommand(
                $"SELECT {SqlIdent.QuoteQualified(schema, name)}({string.Join(", ", parts.Parameters.Select(_ => "?"))}) AS result",
                connection);
            foreach (var spec in parts.Parameters)
            {
                var value = argMap.GetValueOrDefault(spec.Name) ?? DBNull.Value;
                cmd.Parameters.Add(new MySqlParameter(spec.Name, MySqlTypes.Of(spec.TypeName)) { Value = value });
            }

            await using var reader = await cmd.ExecuteReaderAsync(cancellation);
            if (reader.FieldCount > 0)
            {
                var cols = new JsonArray();
                for (var i = 0; i < reader.FieldCount; i++) cols.Add((JsonNode)JsonValue.Create(reader.GetName(i))!);
                var rows = new JsonArray();
                while (await reader.ReadAsync(cancellation))
                {
                    var row = new JsonArray();
                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        row.Add((JsonNode?)(reader.IsDBNull(i) ? null : JsonValue.Create(MySqlText.Of(reader.GetValue(i)))));
                    }
                    rows.Add((JsonNode)row);
                }
                resultsArray.Add((JsonNode)new JsonObject
                {
                    ["columns"] = cols,
                    ["rows"] = rows,
                    ["truncated"] = false
                });
            }
            await reader.CloseAsync();

            if (options.RollbackOnFinish && connection.State == System.Data.ConnectionState.Open)
            {
                await using var rb = new MySqlCommand("ROLLBACK", connection);
                await rb.ExecuteNonQueryAsync(CancellationToken.None);
                rolledBack = true;
            }

            return new JsonObject
            {
                ["outcome"] = "finished",
                ["reason"] = null,
                ["errorKind"] = null,
                ["errorCode"] = null,
                ["sqlState"] = null,
                ["message"] = null,
                ["outputs"] = new JsonArray(),
                ["results"] = resultsArray,
                ["rolledBack"] = rolledBack,
                ["elapsedMs"] = sw.ElapsedMilliseconds
            };
        }
        catch (MySqlException error)
        {
            if (options.RollbackOnFinish && connection.State == System.Data.ConnectionState.Open)
            {
                try
                {
                    await using var rb = new MySqlCommand("ROLLBACK", connection);
                    await rb.ExecuteNonQueryAsync(CancellationToken.None);
                    rolledBack = true;
                }
                catch { }
            }
            return new JsonObject
            {
                ["outcome"] = "failed",
                ["reason"] = null,
                ["errorKind"] = ErrorKinds.Mysql,
                ["errorCode"] = error.Number,
                ["sqlState"] = error.SqlState,
                ["message"] = error.Message,
                ["outputs"] = new JsonArray(),
                ["results"] = resultsArray,
                ["rolledBack"] = rolledBack,
                ["elapsedMs"] = sw.ElapsedMilliseconds
            };
        }
    }

    /// <summary>Most routines one session replaces: the one started, and those it calls through one another.</summary>
    private const int MaxUnits = 64;

    /// <summary>The routines a session replaces, and those it calls that it cannot.</summary>
    private sealed record SessionPlan(IReadOnlyList<Unit> Units, IReadOnlyList<SkippedRoutine> Skipped);

    /// <summary>
    /// The routines of a session: the one started, and every procedure it calls, directly
    /// or through procedures of its own, so that stepping into any of them stops in it.
    /// One among them that cannot be instrumented, or read, is left as it is and said so;
    /// the routine that calls it runs through the call. The one started has to be
    /// instrumentable: starting it is refused with the reason. Nothing on the server
    /// changes here. A stored function the routine uses is not among them; see
    /// <see cref="ReferenceAnalyzer.Find"/>.
    /// </summary>
    private static SessionOptions ParseSessionOptions(JsonNode? node)
    {
        if (node is not JsonObject obj) return SessionOptions.Default;
        var pauseOnCaught = obj.TryGetPropertyValue("pauseOnCaughtError", out var pe) && pe is JsonValue pv
            ? pv.GetValueKind() != JsonValueKind.False
            : true;
        var rollback = RpcParams.Flag(obj, "rollbackOnFinish");
        var scope = (RpcParams.Text(obj, "instrumentScope") ?? "all").ToLowerInvariant();
        if (scope is not ("lazy" or "all" or "breakpoints" or "entry")) scope = "all";
        var preamble = RpcParams.Text(obj, "preambleSql");
        var triggerSql = RpcParams.Text(obj, "triggerSql");
        var pauseOnExit = RpcParams.Flag(obj, "pauseOnExit");
        var scriptMode = (RpcParams.Text(obj, "scriptMode") ?? "auto").ToLowerInvariant();
        if (scriptMode is not ("auto" or "direct" or "procedure")) scriptMode = "auto";
        var attachMode = RpcParams.Flag(obj, "attachMode");
        var maxRows = RpcParams.Int(obj, "maxResultRows") is { } mr ? Math.Clamp(mr, 50, 5000) : 500;
        return new SessionOptions(pauseOnCaught, rollback, scope, preamble, triggerSql, pauseOnExit, scriptMode, attachMode, maxRows);
    }

    private static HashSet<RoutineIdentity> CollectEnabledBreakpointRoutines(JsonNode? node)
    {
        var set = new HashSet<RoutineIdentity>();
        if (node is not JsonArray asked) return set;
        foreach (var item in asked)
        {
            if (item is not JsonObject entry || entry["breakpoints"] is not JsonArray lines || lines.Count == 0) continue;
            var hasEnabled = lines.Any(bp => bp is JsonValue || (bp is JsonObject bo && !(bo["enabled"] is JsonValue ev && ev.GetValueKind() == JsonValueKind.False)));
            if (!hasEnabled) continue;
            var schema = RpcParams.Text(entry, "database");
            var name = RpcParams.Text(entry, "name");
            var type = (RpcParams.Text(entry, "type") ?? "PROCEDURE").ToUpperInvariant();
            if (!string.IsNullOrEmpty(schema) && !string.IsNullOrEmpty(name))
                set.Add(new RoutineIdentity(type, schema, name));
        }
        return set;
    }

    private sealed record PendingJournalRecord(
        string CreateStatement, string SqlMode, string CharacterSetClient, string CollationConnection, bool IsAlive);

    /// <summary>
    /// Reads all unclosed journal entries once per session plan so individual routine lookups
    /// never need a second roundtrip to <c>dbg_journal</c>.
    /// </summary>
    private static async Task<Dictionary<RoutineIdentity, PendingJournalRecord>> LoadPendingJournalsAsync(
        MySqlConnection connection, DbxConnectionEndpoint endpoint, CancellationToken cancellation)
    {
        var map = new Dictionary<RoutineIdentity, PendingJournalRecord>();
        try
        {
            await using var command = new MySqlCommand(
                "SELECT j.object_type, j.object_schema, j.object_name, j.create_statement, j.sql_mode, j.character_set_client, j.collation_connection, " +
                "       IS_USED_LOCK(CONCAT('dbxdbg.', j.sid, '.alive')) IS NOT NULL " +
                "FROM " + SqlIdent.Quote(endpoint.EngineSchema) + ".dbg_journal j " +
                "WHERE j.restored_at IS NULL ORDER BY j.seq", connection);
            await using var reader = await command.ExecuteReaderAsync(cancellation);
            while (await reader.ReadAsync(cancellation))
            {
                var identity = new RoutineIdentity(reader.GetString(0), reader.GetString(1), reader.GetString(2));
                var isAlive = Convert.ToInt64(reader.GetValue(7), CultureInfo.InvariantCulture) != 0;
                if (map.TryGetValue(identity, out var existing))
                {
                    if (isAlive && !existing.IsAlive) map[identity] = existing with { IsAlive = true };
                    continue;
                }
                map[identity] = new PendingJournalRecord(
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    isAlive);
            }
        }
        catch (MySqlException error) when (error.Number is 1146 or 1049 or 1142 or 1044)
        {
            // No engine schema, no journal table, or no privilege to read it yet.
        }
        return map;
    }

    private static async Task<RoutineSource?> RoutineFromCatalogAsync(
        MySqlConnection connection,
        Dictionary<RoutineIdentity, PendingJournalRecord> pendingJournals,
        string schema, string name, string type, CancellationToken cancellation)
    {
        var source = await RoutineCatalog.GetRoutineAsync(connection, schema, name, type, cancellation);
        if (source is null) return null;
        if (!pendingJournals.TryGetValue(new RoutineIdentity(type, schema, name), out var journal))
            return source;
        if (journal.IsAlive)
            throw RpcError.Plugin(ErrorKinds.SessionActive,
                $"The {type.ToLowerInvariant()} {schema}.{name} is being debugged in another session. Wait until that session has ended.");
        return source with
        {
            CreateStatement = journal.CreateStatement,
            SqlMode = journal.SqlMode,
            CharacterSetClient = journal.CharacterSetClient,
            CollationConnection = journal.CollationConnection,
        };
    }

    private const int PlanFetchConcurrency = 4;
    private const int MaxInitialBreakpointUnits = 16;

    private async Task<SessionPlan> PlanAsync(
        MySqlConnection connection, DbxConnectionEndpoint endpoint, string type, string schema, string name,
        string instrumentScope, HashSet<RoutineIdentity> breakpointRoutines, bool includeExitStop, CancellationToken cancellation,
        string? attachSessionId = null, int attachParkSecs = 3600)
    {
        var pendingJournals = await LoadPendingJournalsAsync(connection, endpoint, cancellation);
        var source = await RoutineFromCatalogAsync(connection, pendingJournals, schema, name, type, cancellation)
            ?? throw RpcError.Plugin(ErrorKinds.NotFound, $"Routine not found: {type} {schema}.{name}");

        var entryUnit = CreateUnit(EntryUnit, type, schema, name, source, endpoint.EngineSchema, includeExitStop, attachSessionId, attachParkSecs);
        return await PlanCalleesAsync(connection, endpoint, pendingJournals, entryUnit, instrumentScope, breakpointRoutines, includeExitStop, cancellation);
    }

    private async Task<SessionPlan> PlanCalleesAsync(
        MySqlConnection connection, DbxConnectionEndpoint endpoint,
        Dictionary<RoutineIdentity, PendingJournalRecord> pendingJournals,
        Unit entryUnit, string instrumentScope, HashSet<RoutineIdentity> breakpointRoutines, bool includeExitStop, CancellationToken cancellation)
    {
        var type = entryUnit.ObjectType;
        var schema = entryUnit.Schema;
        var name = entryUnit.Name;
        if (instrumentScope == "entry")
            return new SessionPlan([entryUnit], []);

        // For lockless entry units (Stored Functions / Triggers), MySQL prelocks every nested
        // function/trigger they call at statement start, so on-demand DDL mid-call would hit MDL.
        // Pre-instrument statically called functions (and breakpoint units) before starting.
        if (entryUnit.IsLockless)
        {
            var locklessUnits = new List<Unit> { entryUnit };
            var locklessSkipped = new List<SkippedRoutine>();
            var locklessSeen = new HashSet<RoutineIdentity> { new(type, schema, name) };
            var queue = new Queue<Unit>();
            queue.Enqueue(entryUnit);

            while (queue.Count > 0 && locklessUnits.Count < MaxUnits)
            {
                var current = queue.Dequeue();
                var candidateFns = current.FunctionCalls.Values.SelectMany(list => list).ToArray();
                if (candidateFns.Length == 0) continue;
                var resolved = await DebugSession.ResolveExistingFunctionsAsync(connection, current.Schema, candidateFns, cancellation);
                var toFetch = resolved
                    .Select(pair => new RoutineIdentity("FUNCTION", pair.Schema, pair.Name))
                    .Where(id => locklessSeen.Add(id))
                    .Take(Math.Max(0, MaxUnits - locklessUnits.Count))
                    .ToArray();
                if (toFetch.Length == 0) continue;
                var fetchedFns = await FetchSourcesParallelAsync(connection, endpoint, pendingJournals, toFetch, cancellation);
                foreach (var (target, targetSource, fetchError) in fetchedFns)
                {
                    if (fetchError is not null || targetSource is null) continue;
                    try
                    {
                        var child = CreateUnit(locklessUnits.Count + 1, target.Type, target.Schema, target.Name, targetSource, endpoint.EngineSchema, includeExitStop);
                        locklessUnits.Add(child);
                        queue.Enqueue(child);
                    }
                    catch (RpcError error) when (error.Kind == ErrorKinds.UnsupportedRoutine)
                    {
                        locklessSkipped.Add(new SkippedRoutine(target.Type, target.Schema, target.Name, error.Detail, SkipReasons.Unsupported));
                    }
                }
            }

            return new SessionPlan(locklessUnits, locklessSkipped);
        }

        // Fast path for "lazy" (on-demand Step Into) and "breakpoints": skip BFS over the entire
        // call graph completely! Only instrument the entry routine plus routines (procedures,
        // functions, or triggers) that actually have enabled breakpoints right now.
        if (instrumentScope is "lazy" or "breakpoints")
        {
            var entryIdentity = new RoutineIdentity(type, schema, name);
            var targets = breakpointRoutines
                .Where(id => (id.Type.Equals("PROCEDURE", StringComparison.OrdinalIgnoreCase)
                    || id.Type.Equals("FUNCTION", StringComparison.OrdinalIgnoreCase)
                    || id.Type.Equals("TRIGGER", StringComparison.OrdinalIgnoreCase))
                    && !id.Equals(entryIdentity))
                .Take(MaxInitialBreakpointUnits)
                .ToArray();
            if (targets.Length == 0)
                return new SessionPlan([entryUnit], []);

            var units = new List<Unit> { entryUnit };
            var skipped = new List<SkippedRoutine>();
            var fetched = await FetchSourcesParallelAsync(connection, endpoint, pendingJournals, targets, cancellation);
            var buildTasks = new List<(RoutineIdentity Target, Task<Unit?> Build)>();
            var nextId = 2;
            foreach (var (target, targetSource, fetchError) in fetched)
            {
                if (fetchError is not null || targetSource is null) continue;
                var unitId = nextId++;
                buildTasks.Add((target, Task.Run(() =>
                {
                    try
                    {
                        return (Unit?)CreateUnit(unitId, target.Type, target.Schema, target.Name, targetSource, endpoint.EngineSchema, includeExitStop);
                    }
                    catch (RpcError error) when (error.Kind == ErrorKinds.UnsupportedRoutine)
                    {
                        Log.Info($"The {target.Type.ToLowerInvariant()} {target.Schema}.{target.Name} is run as it is: {error.Detail}");
                        lock (skipped) skipped.Add(new SkippedRoutine(target.Type, target.Schema, target.Name, error.Detail, SkipReasons.Unsupported));
                        return null;
                    }
                }, cancellation)));
            }
            foreach (var (_, buildTask) in buildTasks)
            {
                var built = await buildTask;
                if (built is not null) units.Add(built);
            }
            // Keep contiguous unit ids in case a breakpoint routine was skipped.
            if (units.Count > 1)
            {
                for (var i = 0; i < units.Count; i++)
                {
                    if (units[i].Id != i + 1)
                    {
                        var u = units[i];
                        units[i] = CreateUnit(i + 1, u.ObjectType, u.Schema, u.Name,
                            new RoutineSource(u.Name, u.ObjectType, u.OriginalStatement, u.SqlMode, u.CharacterSetClient, u.CollationConnection, ""),
                            endpoint.EngineSchema, includeExitStop);
                    }
                }
            }
            return new SessionPlan(units, skipped);
        }

        // "all" scope: level-by-level parallel BFS using up to PlanFetchConcurrency connections and
        // parallel local parsing/instrumentation.
        var allUnits = new List<Unit> { entryUnit };
        var allSkipped = new List<SkippedRoutine>();
        var seen = new HashSet<RoutineIdentity> { new(type, schema, name) };
        var frontier = CollectNextFrontier(entryUnit.Schema, entryUnit.References, type, schema, name, seen, allUnits.Count, allSkipped);

        while (frontier.Count > 0)
        {
            var fetched = await FetchSourcesParallelAsync(connection, endpoint, pendingJournals, frontier, cancellation);
            var nextRefs = new List<(string ParentSchema, IReadOnlyList<RoutineReference> Refs)>();

            // Build all fetched routines of this BFS wave in parallel (preserving deterministic unit order).
            var candidates = new List<(RoutineIdentity Id, RoutineSource Source)>();
            foreach (var (target, targetSource, fetchError) in fetched)
            {
                if (fetchError is not null)
                {
                    if (fetchError.Kind is ErrorKinds.NotFound or ErrorKinds.RoutineHidden)
                    {
                        var reason = fetchError.Kind == ErrorKinds.NotFound ? SkipReasons.Missing : SkipReasons.Hidden;
                        Log.Info($"The procedure {target.Schema}.{target.Name} is run as it is ({reason}): {fetchError.Detail}");
                        allSkipped.Add(new SkippedRoutine("PROCEDURE", target.Schema, target.Name, fetchError.Detail, reason));
                        continue;
                    }
                    throw fetchError;
                }
                if (targetSource is null)
                {
                    var detail = $"Routine not found: PROCEDURE {target.Schema}.{target.Name}";
                    Log.Info($"The procedure {target.Schema}.{target.Name} is run as it is ({SkipReasons.Missing}): {detail}");
                    allSkipped.Add(new SkippedRoutine("PROCEDURE", target.Schema, target.Name, detail, SkipReasons.Missing));
                    continue;
                }
                candidates.Add((target, targetSource));
            }

            if (candidates.Count == 0) break;

            // Pre-assign tentative unit ids sequentially and parse/instrument in parallel.
            var startId = allUnits.Count + 1;
            var builtWave = await Task.WhenAll(candidates.Select((item, idx) => Task.Run<(RoutineIdentity Id, Unit? Unit, RpcError? Error)>(() =>
            {
                try
                {
                    var u = CreateUnit(startId + idx, item.Id.Type, item.Id.Schema, item.Id.Name, item.Source, endpoint.EngineSchema, includeExitStop);
                    return (item.Id, u, null);
                }
                catch (RpcError error) when (error.Kind == ErrorKinds.UnsupportedRoutine)
                {
                    return (item.Id, null, error);
                }
            }, cancellation)));

            var needReindex = false;
            foreach (var (target, builtUnit, buildError) in builtWave)
            {
                if (buildError is not null || builtUnit is null)
                {
                    var detail = buildError?.Detail ?? "Routine could not be instrumented.";
                    Log.Info($"The procedure {target.Schema}.{target.Name} is run as it is: {detail}");
                    allSkipped.Add(new SkippedRoutine(target.Type, target.Schema, target.Name, detail, SkipReasons.Unsupported));
                    needReindex = true;
                    continue;
                }
                var finalUnit = needReindex
                    ? CreateUnit(allUnits.Count + 1, builtUnit.ObjectType, builtUnit.Schema, builtUnit.Name,
                        new RoutineSource(builtUnit.Name, builtUnit.ObjectType, builtUnit.OriginalStatement, builtUnit.SqlMode, builtUnit.CharacterSetClient, builtUnit.CollationConnection, ""),
                        endpoint.EngineSchema, includeExitStop)
                    : builtUnit;
                allUnits.Add(finalUnit);
                nextRefs.Add((finalUnit.Schema, finalUnit.References));
            }

            frontier = [];
            foreach (var (parentSchema, refs) in nextRefs)
            {
                var more = CollectNextFrontier(parentSchema, refs, type, schema, name, seen, allUnits.Count + frontier.Count, allSkipped);
                frontier.AddRange(more);
            }
        }

        // Also include any Stored Function or Trigger that has enabled breakpoints set by the user,
        // so Continue / Step Over / Step Into can stop at breakpoints inside functions & triggers.
        var locklessBpTargets = breakpointRoutines
            .Where(id => (id.Type.Equals("FUNCTION", StringComparison.OrdinalIgnoreCase)
                || id.Type.Equals("TRIGGER", StringComparison.OrdinalIgnoreCase))
                && seen.Add(id))
            .Take(Math.Max(0, MaxUnits - allUnits.Count))
            .ToArray();
        if (locklessBpTargets.Length > 0)
        {
            var fetchedLockless = await FetchSourcesParallelAsync(connection, endpoint, pendingJournals, locklessBpTargets, cancellation);
            foreach (var (target, targetSource, fetchError) in fetchedLockless)
            {
                if (fetchError is not null || targetSource is null) continue;
                try
                {
                    allUnits.Add(CreateUnit(allUnits.Count + 1, target.Type, target.Schema, target.Name, targetSource, endpoint.EngineSchema, includeExitStop));
                }
                catch (RpcError error) when (error.Kind == ErrorKinds.UnsupportedRoutine)
                {
                    allSkipped.Add(new SkippedRoutine(target.Type, target.Schema, target.Name, error.Detail, SkipReasons.Unsupported));
                }
            }
        }

        return new SessionPlan(allUnits, allSkipped);
    }

    private List<RoutineIdentity> CollectNextFrontier(
        string parentSchema,
        IReadOnlyList<RoutineReference> references,
        string entryType, string entrySchema, string entryName,
        HashSet<RoutineIdentity> seen,
        int currentPlannedCount,
        List<SkippedRoutine> skipped)
    {
        var result = new List<RoutineIdentity>();
        foreach (var reference in references)
        {
            var referenceSchema = reference.Schema ?? parentSchema;
            var identity = new RoutineIdentity("PROCEDURE", referenceSchema, reference.Name);
            if (!seen.Add(identity)) continue;
            if (currentPlannedCount + result.Count >= MaxUnits)
            {
                Log.Warn($"More than {MaxUnits} procedures are called from {entryType} {entrySchema}.{entryName}; the rest are not debugged");
                skipped.Add(new SkippedRoutine("PROCEDURE", referenceSchema, reference.Name,
                    $"More than {MaxUnits} procedures are called from the routine that was started; this one is among the rest.",
                    SkipReasons.Unsupported));
                continue;
            }
            result.Add(identity);
        }
        return result;
    }

    private static async Task<(RoutineIdentity Target, RoutineSource? Source, RpcError? Error)[]> FetchSourcesParallelAsync(
        MySqlConnection primaryConnection,
        DbxConnectionEndpoint endpoint,
        Dictionary<RoutineIdentity, PendingJournalRecord> pendingJournals,
        IReadOnlyList<RoutineIdentity> targets,
        CancellationToken cancellation)
    {
        if (targets.Count == 0) return [];
        if (targets.Count == 1)
        {
            var only = targets[0];
            try
            {
                var src = await RoutineFromCatalogAsync(primaryConnection, pendingJournals, only.Schema, only.Name, only.Type, cancellation);
                return [(only, src, null)];
            }
            catch (RpcError error)
            {
                return [(only, null, error)];
            }
        }

        var results = new (RoutineIdentity Target, RoutineSource? Source, RpcError? Error)[targets.Count];
        var workerCount = Math.Min(targets.Count, PlanFetchConcurrency);
        var nextIndex = -1;

        async Task RunWorkerAsync(MySqlConnection? borrowed)
        {
            MySqlConnection conn;
            var owns = borrowed is null;
            if (owns)
            {
                conn = MySqlFactory.Open(endpoint);
                await conn.OpenAsync(cancellation);
            }
            else
            {
                conn = borrowed!;
            }
            try
            {
                while (true)
                {
                    var idx = Interlocked.Increment(ref nextIndex);
                    if (idx >= targets.Count) return;
                    var target = targets[idx];
                    try
                    {
                        var src = await RoutineFromCatalogAsync(conn, pendingJournals, target.Schema, target.Name, target.Type, cancellation);
                        results[idx] = (target, src, null);
                    }
                    catch (RpcError error)
                    {
                        results[idx] = (target, null, error);
                    }
                }
            }
            finally
            {
                if (owns) await conn.DisposeAsync();
            }
        }

        var workers = new Task[workerCount];
        workers[0] = RunWorkerAsync(primaryConnection);
        for (var i = 1; i < workerCount; i++) workers[i] = RunWorkerAsync(null);
        await Task.WhenAll(workers);
        return results;
    }

    /// <summary>
    /// The routine as the user wrote it. A routine that a live session debugs is refused:
    /// on the server it is that session's instrumented form, which is not a routine of the
    /// user's. One that an interrupted session left behind is its instrumented form on the
    /// server as well; what it was before is written in the journal, and that is what is
    /// returned, so that the routine is shown and debugged as the user wrote it instead of
    /// being refused for a name the debugger itself put there.
    /// </summary>
    private static async Task<RoutineSource?> RoutineAsWrittenAsync(
        MySqlConnection connection, DbxConnectionEndpoint endpoint, string schema, string name, string type, CancellationToken cancellation)
    {
        var source = await RoutineCatalog.GetRoutineAsync(connection, schema, name, type, cancellation);
        if (source is null) return null;
        try
        {
            // The oldest entry that is not closed holds what the routine was before the first session replaced it.
            await using var command = new MySqlCommand(
                "SELECT j.create_statement, j.sql_mode, j.character_set_client, j.collation_connection, " +
                "       IS_USED_LOCK(CONCAT('dbxdbg.', j.sid, '.alive')) IS NOT NULL " +
                "FROM " + SqlIdent.Quote(endpoint.EngineSchema) + @".dbg_journal j
                   WHERE j.restored_at IS NULL AND j.object_schema = ?schema AND j.object_name = ?name AND j.object_type = ?type
                   ORDER BY j.seq LIMIT 1", connection);
            command.Parameters.AddWithValue("schema", schema);
            command.Parameters.AddWithValue("name", name);
            command.Parameters.AddWithValue("type", type);
            await using var reader = await command.ExecuteReaderAsync(cancellation);
            if (!await reader.ReadAsync(cancellation)) return source;
            if (Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture) != 0)
                throw RpcError.Plugin(ErrorKinds.SessionActive,
                    $"The {type.ToLowerInvariant()} {schema}.{name} is being debugged in another session. Wait until that session has ended.");
            return source with
            {
                CreateStatement = reader.GetString(0),
                SqlMode = reader.GetString(1),
                CharacterSetClient = reader.GetString(2),
                CollationConnection = reader.GetString(3),
            };
        }
        catch (MySqlException error) when (error.Number is 1146 or 1049 or 1142 or 1044)
        {
            // No engine schema, no journal in it, or no right to read it: the server's definition is all there is.
            return source;
        }
    }

    /// <summary>
    /// The breakpoints asked for the other routines of the session, from
    /// <c>unitBreakpoints: [{ database, name, type, breakpoints }]</c>: those the UI shows
    /// on tabs of routines the started one calls. Those of the started routine come in
    /// <c>breakpoints</c> and are not taken from here. A routine the session does not
    /// have, because it is not run from the started one or could not be instrumented,
    /// is passed over.
    /// </summary>
    private static IEnumerable<(Unit Unit, JsonArray Lines)> UnitBreakpoints(JsonNode? node, DebugSession session)
    {
        if (node is not JsonArray asked) yield break;
        foreach (var item in asked)
        {
            if (item is not JsonObject entry || entry["breakpoints"] is not JsonArray lines) continue;
            var schema = RpcParams.Text(entry, "database");
            var name = RpcParams.Text(entry, "name");
            var type = (RpcParams.Text(entry, "type") ?? "PROCEDURE").ToUpperInvariant();
            var unit = session.Units.FirstOrDefault(candidate => candidate.Id != EntryUnit
                && candidate.ObjectType.Equals(type, StringComparison.OrdinalIgnoreCase)
                && candidate.Schema.Equals(schema, StringComparison.OrdinalIgnoreCase)
                && candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (unit is not null) yield return (unit, lines);
        }
    }

    private static IEnumerable<(RoutineIdentity Identity, IReadOnlyList<DeferredBreakpointSpec> Breakpoints)> DeferredUnitBreakpoints(
        JsonNode? node, DebugSession session)
    {
        if (node is not JsonArray asked) yield break;
        var units = session.Units;
        foreach (var item in asked)
        {
            if (item is not JsonObject entry || entry["breakpoints"] is not JsonArray lines) continue;
            var schema = RpcParams.Text(entry, "database");
            var name = RpcParams.Text(entry, "name");
            var type = (RpcParams.Text(entry, "type") ?? "PROCEDURE").ToUpperInvariant();
            if (string.IsNullOrEmpty(schema) || string.IsNullOrEmpty(name)) continue;
            var alreadyInSession = units.Any(candidate =>
                candidate.ObjectType.Equals(type, StringComparison.OrdinalIgnoreCase)
                && candidate.Schema.Equals(schema, StringComparison.OrdinalIgnoreCase)
                && candidate.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (alreadyInSession) continue;
            var specs = ParseDeferredBreakpoints(lines);
            if (specs.Count > 0) yield return (new RoutineIdentity(type, schema, name), specs);
        }
    }

    private static List<DeferredBreakpointSpec> ParseDeferredBreakpoints(JsonNode? items)
    {
        if (items is not JsonArray wanted) return [];
        var list = new List<DeferredBreakpointSpec>();
        foreach (var item in wanted)
        {
            if (item is JsonValue value && value.TryGetValue(out int number))
            {
                list.Add(new DeferredBreakpointSpec(number));
            }
            else if (item is JsonObject obj && RpcParams.Int(obj, "line") is { } objLine)
            {
                var enabled = !(obj.TryGetPropertyValue("enabled", out var en) && en is JsonValue ev && ev.GetValueKind() == JsonValueKind.False);
                list.Add(new DeferredBreakpointSpec(objLine, enabled, RpcParams.Text(obj, "condition"), RpcParams.Int(obj, "hitCount"), RpcParams.Text(obj, "logMessage")));
            }
        }
        return list;
    }

    /// <summary>
    /// Starts the session outside of the request that asked for it. It is not cancelled
    /// from outside on purpose: a replacement cut short could leave a routine missing
    /// until the next session starts. Stopping goes through the session, which waits for
    /// a point where nothing is half done.
    /// </summary>
    private async Task StartInBackgroundAsync(DebugSession session, Unit unit, StepRequest initial)
    {
        try
        {
            await session.StartAsync(unit, initial, CancellationToken.None);
        }
        catch (Exception error)
        {
            // How it went is in the session, which the UI follows; the message is for the log.
            Log.Warn($"Session {session.Id} did not start: {error.Message}");
        }
    }

    /// <summary>
    /// Tells the UI about every change of the session as it happens, from change
    /// <paramref name="seen"/> on. The UI does not depend on it (it asks with
    /// <c>debug/waitEvent</c> as well), so a failure here is logged and otherwise left alone.
    /// </summary>
    private async Task FollowAsync(DebugSession session, long seen)
    {
        var server = _server;
        if (server is null) return;
        var seenUnitsSeq = session.LastUnitsSeq;
        while (true)
        {
            try
            {
                if (!await session.WaitForChangeAsync(seen, TimeSpan.FromMinutes(1), CancellationToken.None)) continue;
                seen = session.Seq;
                var currentUnitsSeq = session.LastUnitsSeq;
                var includeUnits = currentUnitsSeq != seenUnitsSeq;
                seenUnitsSeq = currentUnitsSeq;
                await server.EmitAsync("debug/event", SessionSnapshot.Of(session, includeUnits).ToJson());
            }
            catch (Exception error)
            {
                Log.Warn($"Session {session.Id}: could not tell the UI about a change: {error.Message}");
            }
            if (session.Result is not null) return;
        }
    }

    /// <summary>
    /// The arguments of the call in the parameters' own types, from <c>{ name: value }</c>
    /// or <c>[{ name, value }]</c>. A parameter that is not given is NULL.
    /// </summary>
    private static IEnumerable<(string Name, object Value)> Arguments(JsonNode? node, Unit unit)
    {
        if (node is null) yield break;
        IEnumerable<(string Name, JsonNode? Value)> values = node switch
        {
            JsonObject map => map.Select(property => (property.Key, property.Value)),
            JsonArray list => list.Select(item => item is JsonObject given
                ? (RpcParams.RequireText(given, "name"), given["value"])
                : throw RpcError.InvalidParams("Each parameter must be an object with a name and a value.")),
            _ => throw RpcError.InvalidParams("'parameters' must be an object or an array.")
        };
        foreach (var (name, value) in values)
        {
            var parameter = unit.Parameters.FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? throw RpcError.Plugin(ErrorKinds.InvalidInput, $"{unit.QualifiedName} has no parameter named {name}.");
            yield return (parameter.Name, Argument(parameter, value));
        }
    }

    /// <summary>
    /// One argument in its parameter's type. Text is checked here rather than left to the
    /// server, which turns what it cannot read into 0 or an empty string with a warning.
    /// </summary>
    private static object Argument(ParameterInfo parameter, JsonNode? value)
    {
        if (value is null || value.GetValueKind() == JsonValueKind.Null) return DBNull.Value;
        var text = value.GetValueKind() switch
        {
            JsonValueKind.String => value.GetValue<string>(),
            JsonValueKind.True => "1",
            JsonValueKind.False => "0",
            // The literal as it was written, so that not a digit is lost on the way.
            JsonValueKind.Number => value.ToJsonString(),
            _ => throw RpcError.Plugin(ErrorKinds.InvalidInput, $"The value of {parameter.Name} must be text, a number, a boolean or null.")
        };
        object Invalid() => throw RpcError.Plugin(ErrorKinds.InvalidInput,
            $"'{text}' is not a valid {parameter.TypeName} value for parameter {parameter.Name}. Enter one, or choose NULL.");
        try
        {
            return MySqlTypes.Of(parameter.TypeName) switch
            {
                MySqlDbType.Int64 => long.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture),
                MySqlDbType.UInt64 => ulong.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture),
                MySqlDbType.Int16 => short.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture),
                MySqlDbType.Bit => ulong.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture),
                MySqlDbType.Decimal => decimal.Parse(text, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture),
                MySqlDbType.Double => double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture),
                MySqlDbType.Date or MySqlDbType.DateTime => DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces),
                MySqlDbType.Time => TimeSpan.Parse(text, CultureInfo.InvariantCulture),
                _ => text
            };
        }
        catch (Exception error) when (error is FormatException or OverflowException)
        {
            return Invalid();
        }
    }

    // ------------------------------------------------------------ follow and steer

    /// <summary>The session a request about a session names; there has to be one, or the request is refused.</summary>
    private SessionEntry FindSession(JsonNode? parameters)
    {
        var sessionId = RpcParams.Text(parameters, "sessionId");
        var connectionId = RpcParams.Text(parameters, "connectionId");
        lock (_sessionGate)
        {
            // A handful of sessions at most: looking at each of them is quicker than a second map to keep in step.
            var found = _sessions.Values.FirstOrDefault(entry =>
                sessionId is not null ? entry.Session.Id == sessionId : entry.ConnectionId == connectionId);
            if (found is null)
                throw RpcError.Plugin(ErrorKinds.SessionNotFound,
                    "There is no debug session with this id. The debugger may have been restarted since it started.");
            // The UI asked about it now, which is what keeps the session going.
            found.Contact = DateTime.UtcNow;
            return found;
        }
    }

    /// <summary>
    /// The latest session of a connection, whether over or not, or null when it started
    /// none. It is looked for by id or by connection, and asking does not count as
    /// following it.
    /// </summary>
    private SessionEntry? FindKnownSession(JsonNode? parameters)
    {
        var sessionId = RpcParams.Text(parameters, "sessionId");
        var connectionId = RpcParams.Text(parameters, "connectionId");
        lock (_sessionGate)
        {
            return _sessions.Values.FirstOrDefault(entry =>
                sessionId is not null ? entry.Session.Id == sessionId : entry.ConnectionId == connectionId);
        }
    }

    /// <summary><c>debug/waitEvent</c>: the session once it changed after sequence number <c>after</c>, or when <c>waitMs</c> passed, or at once when the session is over.</summary>
    private async Task<JsonNode?> WaitSessionEventAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        var entry = FindSession(parameters);
        var wait = TimeSpan.FromMilliseconds(Math.Clamp(
            RpcParams.Int(parameters, "waitMs") ?? (int)DefaultWait.TotalMilliseconds, 0, (int)MaxWait.TotalMilliseconds));
        var after = RpcParams.Long(parameters, "after");
        // Without a number the UI only wants the state as it is now.
        if (after is { } seenSeq)
        {
            await entry.Session.WaitForChangeAsync(seenSeq, wait, cancellation);
            // Counted again at the end: a long wait is the UI asking all along.
            entry.Contact = DateTime.UtcNow;
        }
        var includeUnits = after is { } prev && entry.Session.LastUnitsSeq > prev;
        return SessionSnapshot.Of(entry.Session, includeUnits).ToJson();
    }

    private Task<JsonNode?> ResumeSessionAsync(JsonNode? parameters)
    {
        var session = FindSession(parameters).Session;
        if (!session.Resume(Step(session, parameters)))
            throw RpcError.Plugin(ErrorKinds.NotPaused, "Execution is not stopped.");
        return Task.FromResult<JsonNode?>(SessionSnapshot.Of(session).ToJson());
    }

    private async Task<JsonNode?> PauseSessionAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        var session = FindSession(parameters).Session;
        await session.PauseAsync(cancellation);
        return SessionSnapshot.Of(session).ToJson();
    }

    /// <summary>The step asked of a stopped session; <c>runTo</c> names the line to run to.</summary>
    private static StepRequest Step(DebugSession session, JsonNode? parameters)
    {
        var step = RpcParams.Text(parameters, "step")?.ToLowerInvariant();
        var unit = RpcParams.Int(parameters, "unit") ?? EntryUnit;
        if (step is "runto" or "setnext")
        {
            var line = RpcParams.Int(parameters, "line") ?? throw RpcError.InvalidParams($"'line' is required for {step}.");
            var statement = StatementAt(session, unit, line)
                ?? throw RpcError.Plugin(ErrorKinds.InvalidInput, $"No statement of the routine is at line {line}.");
            return new StepRequest(step == "setnext" ? StepMode.SetNext : StepMode.RunTo, unit, statement.Id);
        }
        return step switch
        {
            null or "continue" => StepRequest.Continue,
            "into" => StepRequest.Into,
            "over" => StepRequest.Over,
            "out" => StepRequest.Out,
            var other => throw RpcError.InvalidParams($"'step' must be continue, into, over, out, runTo or setNext, not {other}.")
        };
    }

    /// <summary>
    /// <c>debug/previewTable</c>: previews rows from a table or view. When a debug session is
    /// currently paused on this connection, queries via the session's READ UNCOMMITTED eval
    /// connection (or target connection in direct script mode) so uncommitted transaction/sandbox
    /// changes are immediately visible!
    /// </summary>
    private async Task<JsonNode?> PreviewTableRpcAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        var connectionId = RpcParams.RequireText(parameters, "connectionId");
        var endpoint = _connections.Require(connectionId);
        var schema = RequireSchema(parameters);
        var name = RpcParams.RequireText(parameters, "name");
        if (!SqlIdent.IsValid(name))
            throw RpcError.Plugin(ErrorKinds.InvalidInput, "Table name is not a valid MySQL identifier");
        var limit = Math.Clamp(RpcParams.Int(parameters, "limit") ?? 100, 1, 500);

        ResultTable table;
        var uncommitted = false;
        var live = FindLiveSession(connectionId);
        try
        {
            if (live is { IsPaused: true })
            {
                table = await live.PreviewTableAsync(schema, name, limit, cancellation);
                uncommitted = true;
            }
            else
            {
                await using var conn = MySqlFactory.Open(endpoint, schema);
                await conn.OpenAsync(cancellation);
                await using var cmd = new MySqlCommand($"SELECT * FROM {SqlIdent.QuoteQualified(schema, name)} LIMIT {limit}", conn) { CommandTimeout = 10 };
                await using var reader = await cmd.ExecuteReaderAsync(cancellation);
                var cols = new string[reader.FieldCount];
                for (var i = 0; i < cols.Length; i++) cols[i] = reader.GetName(i);
                var rows = new List<IReadOnlyList<object?>>();
                while (await reader.ReadAsync(cancellation))
                {
                    var row = new object?[cols.Length];
                    for (var i = 0; i < cols.Length; i++) row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    rows.Add(row);
                }
                table = new ResultTable(cols, rows, rows.Count >= limit);
            }
        }
        catch (MySqlException error)
        {
            throw MysqlError(error);
        }

        var colsJson = new JsonArray(table.Columns.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray());
        var rowsJson = new JsonArray();
        foreach (var r in table.Rows)
        {
            var rowArr = new JsonArray();
            foreach (var cell in r)
            {
                var text = MySqlText.Of(cell);
                if (text is not null && text.Length > 2048) text = text[..2048] + "…";
                rowArr.Add((JsonNode?)(text is null ? null : JsonValue.Create(text)));
            }
            rowsJson.Add((JsonNode)rowArr);
        }
        return new JsonObject
        {
            ["database"] = schema,
            ["name"] = name,
            ["uncommitted"] = uncommitted,
            ["columns"] = colsJson,
            ["rows"] = rowsJson,
            ["truncated"] = table.Truncated
        };
    }

    private async Task<JsonNode?> StopSessionAsync(JsonNode? parameters)
    {
        var entry = FindSession(parameters);
        await EndAsync(entry, null);
        return SessionSnapshot.Of(entry.Session).ToJson();
    }

    /// <summary>
    /// <c>debug/setBreakpoints</c>: the lines the UI shows breakpoints on replace the
    /// breakpoints of one routine. They are in force at once, also while the routine runs.
    /// When <c>database</c> and <c>name</c> are given instead of <c>unit</c>, supports
    /// dynamically instrumenting a callee on demand in lazy/breakpoints modes.
    /// </summary>
    private async Task<JsonNode?> SetSessionBreakpointsAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        var session = FindSession(parameters).Session;
        if (RpcParams.Int(parameters, "unit") is { } unitId)
        {
            await session.SetBreakpointsAsync(unitId, BreakpointSpecs(parameters?["breakpoints"], session, unitId), cancellation);
            return SessionSnapshot.Of(session).ToJson();
        }
        if (RpcParams.Text(parameters, "database") is { Length: > 0 } schema
            && RpcParams.Text(parameters, "name") is { Length: > 0 } name)
        {
            var type = (RpcParams.Text(parameters, "type") ?? "PROCEDURE").ToUpperInvariant();
            if (!SqlIdent.IsValid(schema) || !SqlIdent.IsValid(name))
                throw RpcError.Plugin(ErrorKinds.InvalidInput, "Routine name is not a valid MySQL identifier");
            var beforeUnitsSeq = session.LastUnitsSeq;
            await session.SetBreakpointsForRoutineAsync(schema, name, type, ParseDeferredBreakpoints(parameters?["breakpoints"]), cancellation);
            return SessionSnapshot.Of(session, includeUnits: session.LastUnitsSeq != beforeUnitsSeq).ToJson();
        }
        await session.SetBreakpointsAsync(EntryUnit, BreakpointSpecs(parameters?["breakpoints"], session, EntryUnit), cancellation);
        return SessionSnapshot.Of(session).ToJson();
    }

    private async Task<JsonNode?> EnableSessionBreakpointsAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        var session = FindSession(parameters).Session;
        session.EnableBreakpoints(RpcParams.Flag(parameters, "enabled"));
        await session.ApplyBreakpointsAsync(cancellation);
        return SessionSnapshot.Of(session).ToJson();
    }

    private async Task<JsonNode?> EvaluateSessionAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        var session = FindSession(parameters).Session;
        var depth = RpcParams.Int(parameters, "depth") ?? 0;
        var expression = RpcParams.RequireText(parameters, "expression");
        var result = await session.EvaluateAsync(depth, expression, cancellation);
        return new JsonObject
        {
            ["value"] = result.Value,
            ["isNull"] = result.IsNull,
            ["type"] = result.Type,
            ["error"] = result.Error
        };
    }

    private async Task<JsonNode?> SetSessionVariableAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        var session = FindSession(parameters).Session;
        var depth = RpcParams.Int(parameters, "depth") ?? 0;
        var name = RpcParams.RequireText(parameters, "name");
        var isNull = RpcParams.Flag(parameters, "isNull")
            || (parameters is JsonObject obj && obj.TryGetPropertyValue("value", out var valNode) && valNode is null);
        string? text = null;
        if (!isNull && parameters is JsonObject o && o.TryGetPropertyValue("value", out var vNode) && vNode is JsonValue jv)
        {
            text = jv.GetValueKind() switch
            {
                JsonValueKind.String => jv.GetValue<string>(),
                JsonValueKind.True => "1",
                JsonValueKind.False => "0",
                JsonValueKind.Number => jv.ToJsonString(),
                _ => null
            };
        }
        await session.SetVariableAsync(depth, name, text, isNull, cancellation);
        return SessionSnapshot.Of(session).ToJson();
    }

    private async Task<JsonNode?> SetSessionOptionsAsync(JsonNode? parameters, CancellationToken cancellation)
    {
        var session = FindSession(parameters).Session;
        if (parameters is JsonObject obj && obj.TryGetPropertyValue("pauseOnCaughtError", out var pe) && pe is JsonValue pv)
        {
            var enabled = pv.GetValueKind() != JsonValueKind.False;
            await session.SetPauseOnCaughtErrorAsync(enabled, cancellation);
        }
        return SessionSnapshot.Of(session).ToJson();
    }

    private JsonNode? SetSessionWatchpoints(JsonNode? parameters)
    {
        var session = FindSession(parameters).Session;
        session.SetWatchpoints(ParseWatchpoints(parameters?["watchpoints"]));
        return SessionSnapshot.Of(session).ToJson();
    }

    private static List<string> ParseWatchpoints(JsonNode? node)
    {
        var list = new List<string>();
        if (node is not JsonArray arr) return list;
        foreach (var item in arr)
        {
            if (item is JsonValue v && v.TryGetValue(out string? name) && !string.IsNullOrWhiteSpace(name))
                list.Add(name.Trim());
        }
        return list;
    }

    /// <summary>
    /// Parses breakpoints from either plain line numbers (<c>[10, 20]</c>) or rich objects
    /// (<c>[{ line: 10, enabled: true, condition: "v &gt; 0", hitCount: 3, logMessage: "x={v}" }]</c>).
    /// </summary>
    private static List<SessionBreakpoint> BreakpointSpecs(JsonNode? items, DebugSession session, int unit)
    {
        if (items is not JsonArray wanted) return [];
        var byStmt = new Dictionary<int, SessionBreakpoint>();
        foreach (var item in wanted)
        {
            int line;
            var enabled = true;
            string? condition = null;
            int? hitCount = null;
            string? logMessage = null;

            if (item is JsonValue value && value.TryGetValue(out int number))
            {
                line = number;
            }
            else if (item is JsonObject obj && RpcParams.Int(obj, "line") is { } objLine)
            {
                line = objLine;
                if (obj.TryGetPropertyValue("enabled", out var en) && en is JsonValue ev && ev.GetValueKind() == JsonValueKind.False)
                    enabled = false;
                condition = RpcParams.Text(obj, "condition");
                hitCount = RpcParams.Int(obj, "hitCount");
                logMessage = RpcParams.Text(obj, "logMessage");
            }
            else
            {
                continue;
            }

            if (StatementAt(session, unit, line) is { } statement && !byStmt.ContainsKey(statement.Id))
                byStmt[statement.Id] = new SessionBreakpoint(unit, statement.Id, enabled, condition, hitCount, logMessage);
        }
        return byStmt.Values.ToList();
    }

    /// <summary>The statement a line of the routine belongs to, or null when there is none.</summary>
    private static StatementMap? StatementAt(DebugSession session, int unit, int line)
    {
        var statements = session.Units.FirstOrDefault(candidate => candidate.Id == unit)?.Statements;
        if (statements is null) return null;
        // Statements are in source order, so the first match is the one that starts first when two share a line.
        return statements.FirstOrDefault(statement => statement.Line <= line && line <= statement.EndLine);
    }

    // ------------------------------------------------------------ ends

    /// <summary>Ends a session that is not over, whatever goes wrong on the way: a stop must not fail the request that asked for it twice.</summary>
    private async Task EndAsync(SessionEntry entry, string? reason)
    {
        if (entry.Session.Result is not null) return;
        try
        {
            await entry.Session.StopAsync(reason);
        }
        catch (Exception error)
        {
            Log.Error($"Session {entry.Session.Id}: could not be stopped", error);
        }
    }

    /// <summary>
    /// Ends the session of a connection, when it has one that is not over. It is waited
    /// for, but not forever: a connection is often closed because its server is not there.
    /// </summary>
    private async Task EndSessionsOfAsync(string? connectionId, string reason)
    {
        SessionEntry? entry = null;
        if (connectionId is not null) lock (_sessionGate) _sessions.TryGetValue(connectionId, out entry);
        if (entry is null || entry.Session.Result is not null) return;
        try
        {
            // Not bound to the request's token: when the host is shutting down it is cancelled already, and the routine must still be put back.
            await entry.Session.StopAsync(reason).WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException)
        {
            Log.Warn($"Session {entry.Session.Id}: could not be ended in time; it ends once the workbench stops asking about it");
        }
    }

    /// <summary>
    /// Ends every session before the sidecar goes away, so that no routine stays
    /// instrumented. What cannot be ended in time stays in the journal on the server and
    /// is put back when the next session starts.
    /// </summary>
    public async Task ShutdownAsync(CancellationToken cancellation)
    {
        _lifetime.Cancel();
        SessionEntry[] entries;
        lock (_sessionGate) entries = _sessions.Values.ToArray();
        var ends = entries
            .Where(entry => entry.Session.Result is null)
            .Select(entry => EndAsync(entry, SessionReasons.DebuggerShutdown));
        try
        {
            // The token is cancelled by the time this runs: it says the host is going away, which is why the sessions are ended here, in the time that is left.
            await Task.WhenAll(ends).WaitAsync(TimeSpan.FromSeconds(4));
        }
        catch (Exception error) when (error is TimeoutException or OperationCanceledException)
        {
            Log.Warn("Not every debug session could be ended before shutting down; what is left is put back when the next session starts");
        }
        finally
        {
            _sshTunnels.Dispose();
        }
    }

    /// <summary>
    /// Stops sessions whose UI stopped asking about them (see <see cref="SessionLease"/>):
    /// a routine would otherwise stay stopped, and stay instrumented, until it timed out.
    /// </summary>
    private async Task WatchAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(_lifetime.Token))
            {
                SessionEntry[] quiet;
                lock (_sessionGate)
                {
                    quiet = _sessions.Values
                        .Where(entry => entry.Session.Result is null && DateTime.UtcNow - entry.Contact > SessionLease)
                        .ToArray();
                }
                foreach (var entry in quiet)
                {
                    Log.Warn($"Session {entry.Session.Id}: the workbench stopped asking about it; stopping it");
                    await EndAsync(entry, SessionReasons.WorkbenchGone);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The sidecar is shutting down.
        }
    }
}
