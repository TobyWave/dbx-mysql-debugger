using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using DbxMySqlDebugger.Connections;
using DbxMySqlDebugger.Logging;
using DbxMySqlDebugger.MySql;
using DbxMySqlDebugger.Protocol;
using DbxMySqlDebugger.Sql;
using MySqlConnector;

namespace DbxMySqlDebugger.Engine;

/// <summary>One routine that is replaced on the server, and what puts it back.</summary>
public sealed record JournalEntry(
    string SessionId, int Unit, string ObjectType, string Schema, string Name,
    string CreateStatement, string SqlMode, string CharacterSetClient, string CollationConnection);

/// <summary>Outcome of an on-demand (lazy) routine replacement while a session is already running.</summary>
public sealed record OnDemandReplaceResult(bool Succeeded, bool LockedOut, string? ErrorMessage = null);

/// <summary>
/// Replaces routines on the server by other definitions, and puts the originals back.
/// Every replacement is written to <c>dbg_journal</c> before the server is touched, so a
/// routine is never lost, whatever happens to the debugger: what was not put back is
/// found and restored by <see cref="RecoverPendingAsync"/>.
/// </summary>
public static class RoutineReplacer
{
    /// <summary>Maximum concurrent DDL worker connections used for batch replace/restore.</summary>
    private const int MaxDdlConcurrency = 4;

    /// <summary>Approximate SQL payload threshold per batched journal INSERT statement.</summary>
    private const int JournalBatchMaxChars = 512 * 1024;

    /// <summary>
    /// Replaces a single routine by <see cref="Unit.InstrumentedStatement"/>. When the new
    /// definition is rejected, the original is put back before the error is reported.
    /// </summary>
    public static async Task ReplaceAsync(DbxConnectionEndpoint endpoint, Unit unit, string sessionId, CancellationToken token)
    {
        await using var journal = MySqlFactory.Open(endpoint);
        await journal.OpenAsync(token);
        await ReplaceBatchAsync(endpoint, [unit], sessionId, journal, onReplaced: null, onProgress: null, token);
    }

    /// <summary>
    /// Replaces a batch of routines using a single batched journal write on <paramref name="journalConnection"/>
    /// and a small pool of reused DDL worker connections running in parallel.
    /// </summary>
    public static async Task ReplaceBatchAsync(
        DbxConnectionEndpoint endpoint,
        IReadOnlyList<Unit> units,
        string sessionId,
        MySqlConnection journalConnection,
        Action<Unit>? onReplaced,
        Action<int, int, Unit>? onProgress,
        CancellationToken token)
    {
        if (units.Count == 0) return;
        foreach (var unit in units) Validate(unit);

        // 1. Write all journal backups in batched multi-row INSERTs on the existing control connection.
        await WriteJournalBatchAsync(journalConnection, endpoint, units, sessionId, token);

        // 2. Group units by connection settings so each worker reuses its connection with minimal USE/SET roundtrips.
        var ordered = units
            .OrderBy(u => u.CharacterSetClient, StringComparer.OrdinalIgnoreCase)
            .ThenBy(u => u.CollationConnection, StringComparer.OrdinalIgnoreCase)
            .ThenBy(u => u.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(u => u.SqlMode, StringComparer.Ordinal)
            .ToArray();

        var workerCount = Math.Min(ordered.Length, MaxDdlConcurrency);
        var queue = new ConcurrentQueue<Unit>(ordered);
        var touched = new ConcurrentDictionary<int, byte>();
        var completed = 0;
        using var abortCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        Exception? firstError = null;

        async Task RunWorkerAsync()
        {
            await using var worker = new DdlWorker(endpoint);
            while (!abortCts.IsCancellationRequested && queue.TryDequeue(out var unit))
            {
                touched[unit.Id] = 1;
                try
                {
                    await worker.PrepareForAsync(unit, abortCts.Token);
                    await InstallAsync(worker.Connection!, unit, unit.InstrumentedStatement, abortCts.Token);
                    onReplaced?.Invoke(unit);
                    var done = Interlocked.Increment(ref completed);
                    onProgress?.Invoke(done, ordered.Length, unit);
                }
                catch (Exception error)
                {
                    // The original may have been dropped already: put it back at once (or drop temporary wrapper).
                    Exception? restoreFailure = null;
                    try
                    {
                        await worker.PrepareForAsync(unit, CancellationToken.None);
                        if (unit.IsTemporary)
                        {
                            await DropAsync(worker.Connection!, unit, CancellationToken.None);
                        }
                        else
                        {
                            await InstallAsync(worker.Connection!, unit, unit.OriginalStatement, CancellationToken.None);
                        }
                        await MarkRestoredBatchAsync(endpoint, [unit.Id], sessionId, existingConnection: null, CancellationToken.None);
                    }
                    catch (Exception restoreError)
                    {
                        restoreFailure = restoreError;
                        Log.Open().Error($"Could not restore {unit.QualifiedName} after a failed replacement", restoreError);
                    }

                    var wrapped = RpcError.Plugin(ErrorKinds.InstrumentationFailed,
                        $"The server rejected the instrumented {unit.ObjectType.ToLowerInvariant()} {unit.QualifiedName}: {error.Message}"
                        + (restoreFailure is null ? "" : $" Putting the original back failed as well: {restoreFailure.Message}"));
                    if (Interlocked.CompareExchange(ref firstError, wrapped, null) is null)
                    {
                        try { abortCts.Cancel(); } catch { }
                    }
                    return;
                }
            }
        }

        var workers = Enumerable.Range(0, workerCount).Select(_ => RunWorkerAsync()).ToArray();
        await Task.WhenAll(workers);

        if (firstError is not null)
        {
            // Close journal entries for units that were never touched before aborting.
            var untouchedIds = ordered.Where(u => !touched.ContainsKey(u.Id)).Select(u => u.Id).ToArray();
            if (untouchedIds.Length > 0)
            {
                await MarkRestoredBatchAsync(endpoint, untouchedIds, sessionId, journalConnection, CancellationToken.None);
            }
            throw firstError;
        }
    }

    /// <summary>
    /// Dynamically instruments and replaces a single callee while a debug session is paused.
    /// Uses a short <c>lock_wait_timeout</c> so if the target session holds an active MDL lock
    /// on the callee (e.g. inside a rollback sandbox transaction after an earlier call), the DDL
    /// fails cleanly instead of deadlocking the session.
    /// </summary>
    public static async Task<OnDemandReplaceResult> ReplaceSingleOnDemandAsync(
        DbxConnectionEndpoint endpoint,
        Unit unit,
        string sessionId,
        MySqlConnection journalConnection,
        int lockWaitTimeoutSecs,
        CancellationToken token)
    {
        Validate(unit);
        await WriteJournalBatchAsync(journalConnection, endpoint, [unit], sessionId, token);

        await using var worker = new DdlWorker(endpoint);
        try
        {
            await worker.PrepareForAsync(unit, token);
            await using (var timeoutCmd = Command(worker.Connection!, $"SET SESSION lock_wait_timeout = {Math.Clamp(lockWaitTimeoutSecs, 1, 30)}"))
                await timeoutCmd.ExecuteNonQueryAsync(token);

            await InstallAsync(worker.Connection!, unit, unit.InstrumentedStatement, token);
            return new OnDemandReplaceResult(true, false);
        }
        catch (MySqlException error) when (error.Number == 1205)
        {
            // Lock wait timeout: DROP PROCEDURE did not run, so the original routine is untouched.
            await MarkRestoredBatchAsync(endpoint, [unit.Id], sessionId, journalConnection, CancellationToken.None);
            return new OnDemandReplaceResult(
                false,
                true,
                $"Could not instrument {unit.QualifiedName} on demand because it is locked by the active transaction (lock wait timeout).");
        }
        catch (Exception error)
        {
            try
            {
                await worker.PrepareForAsync(unit, CancellationToken.None);
                await InstallAsync(worker.Connection!, unit, unit.OriginalStatement, CancellationToken.None);
                await MarkRestoredBatchAsync(endpoint, [unit.Id], sessionId, journalConnection, CancellationToken.None);
            }
            catch (Exception restoreError)
            {
                Log.Open().Error($"Could not restore {unit.QualifiedName} after failed on-demand replacement", restoreError);
            }
            return new OnDemandReplaceResult(
                false,
                false,
                $"The server rejected the instrumented {unit.ObjectType.ToLowerInvariant()} {unit.QualifiedName}: {error.Message}");
        }
    }

    /// <summary>Puts the original definition of one routine back and closes its journal entry.</summary>
    public static Task RestoreAsync(DbxConnectionEndpoint endpoint, Unit unit, string sessionId, CancellationToken token) =>
        RestoreSingleAsync(endpoint, unit, sessionId, everyEntry: false, journalConnection: null, token);

    /// <summary>
    /// Restores a batch of replaced routines concurrently on reused worker connections and closes
    /// their journal entries in a single batched UPDATE.
    /// </summary>
    public static async Task<IReadOnlyList<Unit>> RestoreBatchAsync(
        DbxConnectionEndpoint endpoint,
        IReadOnlyList<Unit> units,
        string sessionId,
        MySqlConnection? journalConnection,
        Log log,
        CancellationToken token)
    {
        if (units.Count == 0) return [];

        var ordered = units
            .OrderBy(u => u.CharacterSetClient, StringComparer.OrdinalIgnoreCase)
            .ThenBy(u => u.CollationConnection, StringComparer.OrdinalIgnoreCase)
            .ThenBy(u => u.Schema, StringComparer.OrdinalIgnoreCase)
            .ThenBy(u => u.SqlMode, StringComparer.Ordinal)
            .ToArray();

        var workerCount = Math.Min(ordered.Length, MaxDdlConcurrency);
        var queue = new ConcurrentQueue<Unit>(ordered);
        var restoredUnits = new ConcurrentBag<Unit>();

        async Task RunWorkerAsync()
        {
            await using var worker = new DdlWorker(endpoint);
            while (queue.TryDequeue(out var unit))
            {
                try
                {
                    Validate(unit);
                    await worker.PrepareForAsync(unit, token);
                    if (unit.IsTemporary)
                    {
                        await DropAsync(worker.Connection!, unit, token);
                    }
                    else
                    {
                        await InstallAsync(worker.Connection!, unit, unit.OriginalStatement, token);
                        await VerifyRestoredAsync(worker.Connection!, unit, token);
                    }
                    restoredUnits.Add(unit);
                }
                catch (Exception error)
                {
                    // Stays in the journal: the next session start tries again.
                    log.Error($"Could not restore {unit.QualifiedName}; it stays instrumented until the next debug session starts", error);
                }
            }
        }

        var workers = Enumerable.Range(0, workerCount).Select(_ => RunWorkerAsync()).ToArray();
        await Task.WhenAll(workers);

        var restored = restoredUnits.ToArray();
        if (restored.Length > 0)
        {
            await MarkRestoredBatchAsync(endpoint, restored.Select(u => u.Id).ToArray(), sessionId, journalConnection, token);
        }
        return restored;
    }

    private static async Task RestoreSingleAsync(
        DbxConnectionEndpoint endpoint, Unit unit, string sessionId, bool everyEntry, MySqlConnection? journalConnection, CancellationToken token)
    {
        Validate(unit);
        await using var worker = new DdlWorker(endpoint);
        await worker.PrepareForAsync(unit, token);
        await InstallAsync(worker.Connection!, unit, unit.OriginalStatement, token);
        await VerifyRestoredAsync(worker.Connection!, unit, token);
        await MarkRestoredAsync(endpoint, unit, sessionId, journalConnection, token, everyEntry);
    }

    /// <summary>
    /// Puts back every routine that an earlier session replaced and did not restore
    /// because the debugger was closed or crashed. A session that is still alive on this
    /// server owns its entries and is left alone.
    /// </summary>
    public static async Task<int> RecoverPendingAsync(DbxConnectionEndpoint endpoint, Log log, CancellationToken token)
    {
        await using var connection = MySqlFactory.Open(endpoint);
        await connection.OpenAsync(token);
        return await RecoverPendingAsync(endpoint, log, connection, token);
    }

    /// <summary>Reuses an already-open connection to check for and recover any abandoned journal entries.</summary>
    public static async Task<int> RecoverPendingAsync(
        DbxConnectionEndpoint endpoint, Log log, MySqlConnection existingConnection, CancellationToken token)
    {
        var entries = new List<JournalEntry>();
        await using (var command = Command(existingConnection,
            "SELECT j.sid, j.unit, j.object_type, j.object_schema, j.object_name, j.create_statement, j.sql_mode, j.character_set_client, j.collation_connection " +
            $"FROM {Engine(endpoint)}.dbg_journal j " +
            "WHERE j.restored_at IS NULL AND IS_USED_LOCK(CONCAT('dbxdbg.', j.sid, '.alive')) IS NULL " +
            "ORDER BY j.seq"))
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            while (await reader.ReadAsync(token))
            {
                entries.Add(new JournalEntry(
                    reader.GetString(0), reader.GetInt32(1), reader.GetString(2), reader.GetString(3), reader.GetString(4),
                    reader.GetString(5), reader.GetString(6), reader.GetString(7), reader.GetString(8)));
            }
        }

        if (entries.Count == 0) return 0;

        // One routine can have several open entries, when sessions failed one after the
        // other. The oldest holds what the routine was before the first of them replaced
        // it, so that one is put back and the others are closed with it.
        var earliest = new Dictionary<(string Type, string Schema, string Name), JournalEntry>();
        foreach (var entry in entries)
        {
            var key = (entry.ObjectType, entry.Schema, entry.Name);
            if (!earliest.ContainsKey(key)) earliest[key] = entry;
        }

        var restored = 0;
        await using var worker = new DdlWorker(endpoint);
        foreach (var entry in earliest.Values)
        {
            try
            {
                var isTemp = string.Equals(entry.ObjectType, "TEMP_PROCEDURE", StringComparison.OrdinalIgnoreCase);
                var unit = new Unit
                {
                    Id = entry.Unit,
                    ObjectType = isTemp ? "PROCEDURE" : entry.ObjectType,
                    Schema = entry.Schema,
                    Name = entry.Name,
                    IsTemporary = isTemp,
                    OriginalStatement = entry.CreateStatement,
                    InstrumentedStatement = entry.CreateStatement,
                    SqlMode = entry.SqlMode,
                    CharacterSetClient = entry.CharacterSetClient,
                    CollationConnection = entry.CollationConnection,
                    Parameters = [],
                    Statements = [],
                    References = [],
                    Scope = new Dictionary<int, IReadOnlyList<VisibleVariable>>(),
                };
                Validate(unit);
                await worker.PrepareForAsync(unit, token);
                if (isTemp)
                {
                    await DropAsync(worker.Connection!, unit, token);
                }
                else
                {
                    await InstallAsync(worker.Connection!, unit, unit.OriginalStatement, token);
                    await VerifyRestoredAsync(worker.Connection!, unit, token);
                }
                await MarkRestoredAsync(endpoint, unit, entry.SessionId, existingConnection, token, everyEntry: true, journalTypeOverride: entry.ObjectType);
                restored++;
                log.Info(isTemp
                    ? $"Dropped temporary script procedure {entry.Schema}.{entry.Name} from an interrupted debug session"
                    : $"Restored {entry.ObjectType} {entry.Schema}.{entry.Name} from an interrupted debug session");
            }
            catch (Exception error)
            {
                log.Error($"Could not restore {entry.ObjectType} {entry.Schema}.{entry.Name}; it stays in the journal", error);
            }
        }
        return restored;
    }

    // ------------------------------------------------------------ helpers

    private static async Task WriteJournalBatchAsync(
        MySqlConnection connection, DbxConnectionEndpoint endpoint, IReadOnlyList<Unit> units, string sessionId, CancellationToken token)
    {
        var engine = Engine(endpoint);
        var idx = 0;
        while (idx < units.Count)
        {
            var sql = new StringBuilder();
            sql.Append($"INSERT INTO {engine}.dbg_journal (sid, unit, object_type, object_schema, object_name, create_statement, sql_mode, character_set_client, collation_connection) VALUES ");
            await using var cmd = new MySqlCommand { Connection = connection, CommandTimeout = 0 };
            cmd.Parameters.AddWithValue("sid", sessionId);

            var batchChars = 0;
            var batchCount = 0;
            while (idx < units.Count && (batchCount == 0 || batchChars + units[idx].OriginalStatement.Length <= JournalBatchMaxChars))
            {
                var u = units[idx];
                if (batchCount > 0) sql.Append(',');
                var p = batchCount.ToString(CultureInfo.InvariantCulture);
                sql.Append($"(?sid,?u{p},?t{p},?s{p},?n{p},?st{p},?m{p},?c{p},?co{p})");
                cmd.Parameters.AddWithValue($"u{p}", u.Id);
                cmd.Parameters.AddWithValue($"t{p}", u.IsTemporary ? "TEMP_PROCEDURE" : u.ObjectType);
                cmd.Parameters.AddWithValue($"s{p}", u.Schema);
                cmd.Parameters.AddWithValue($"n{p}", u.ActualName);
                cmd.Parameters.AddWithValue($"st{p}", u.IsTemporary ? string.Empty : u.OriginalStatement);
                cmd.Parameters.AddWithValue($"m{p}", u.SqlMode);
                cmd.Parameters.AddWithValue($"c{p}", u.CharacterSetClient);
                cmd.Parameters.AddWithValue($"co{p}", u.CollationConnection);
                batchChars += u.OriginalStatement.Length;
                batchCount++;
                idx++;
            }

            cmd.CommandText = sql.ToString();
            await cmd.ExecuteNonQueryAsync(token);
        }
    }

    private static async Task VerifyRestoredAsync(MySqlConnection connection, Unit unit, CancellationToken token)
    {
        // Confirmed from the server before the entry is closed: a routine that is gone, or
        // still the instrumented one, is not restored.
        string? definition;
        if (unit.ObjectType == "TRIGGER")
        {
            await using var check = Command(connection,
                "SELECT ACTION_STATEMENT FROM information_schema.TRIGGERS WHERE TRIGGER_SCHEMA = ?schema AND TRIGGER_NAME = ?name",
                ("schema", unit.Schema), ("name", unit.Name));
            definition = (await check.ExecuteScalarAsync(token)) as string;
        }
        else
        {
            await using var check = Command(connection,
                "SELECT ROUTINE_DEFINITION FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = ?schema AND ROUTINE_NAME = ?name AND ROUTINE_TYPE = ?type",
                ("schema", unit.Schema), ("name", unit.Name), ("type", unit.ObjectType));
            definition = (await check.ExecuteScalarAsync(token)) as string;
        }
        if (definition is null)
            throw new InvalidOperationException($"{unit.ObjectType} {unit.QualifiedName} does not exist after restoring it.");
        if (definition.Contains(Instrumenter.ReservedPrefix, StringComparison.Ordinal))
            throw new InvalidOperationException($"{unit.ObjectType} {unit.QualifiedName} is still the instrumented version after restoring it.");
    }

    /// <summary>Routine and schema names become part of DROP statements: they must be plain identifiers.</summary>
    private static void Validate(Unit unit)
    {
        if (!SqlIdent.IsValid(unit.Schema) || !SqlIdent.IsValid(unit.ActualName))
            throw RpcError.Plugin(ErrorKinds.InvalidInput, $"{unit.QualifiedName} is not a valid routine name.");
        if (unit.ActualObjectType is not ("PROCEDURE" or "FUNCTION" or "TRIGGER"))
            throw RpcError.Plugin(ErrorKinds.InvalidInput, $"{unit.ObjectType} routines cannot be replaced.");
    }

    private static string Engine(DbxConnectionEndpoint endpoint) => SqlIdent.Quote(endpoint.EngineSchema);

    /// <summary>Drops a routine (used for temporary script/event wrapper cleanup).</summary>
    private static async Task DropAsync(MySqlConnection connection, Unit unit, CancellationToken token)
    {
        await using var drop = new MySqlCommand($"DROP {unit.ActualObjectType} IF EXISTS {SqlIdent.QuoteQualified(unit.Schema, unit.ActualName)}", connection) { CommandTimeout = 0 };
        await drop.ExecuteNonQueryAsync(token);
    }

    /// <summary>Drops the routine and creates it again from <paramref name="statement"/>.</summary>
    private static async Task InstallAsync(MySqlConnection connection, Unit unit, string statement, CancellationToken token)
    {
        // The routine is dropped by its qualified name, so that DROP does not depend on
        // which database the connection has selected; the definition is sent exactly as
        // it is, which is how SHOW CREATE returns it.
        await using (var drop = new MySqlCommand($"DROP {unit.ActualObjectType} IF EXISTS {SqlIdent.QuoteQualified(unit.Schema, unit.ActualName)}", connection) { CommandTimeout = 0 })
            await drop.ExecuteNonQueryAsync(token);
        await using var install = new MySqlCommand(statement.TrimEnd(), connection) { CommandTimeout = 0 };
        await install.ExecuteNonQueryAsync(token);
    }

    private static async Task MarkRestoredBatchAsync(
        DbxConnectionEndpoint endpoint, IReadOnlyList<int> unitIds, string sessionId, MySqlConnection? existingConnection, CancellationToken token)
    {
        if (unitIds.Count == 0) return;
        try
        {
            var ownsConnection = existingConnection is null || existingConnection.State != System.Data.ConnectionState.Open;
            var connection = ownsConnection ? MySqlFactory.Open(endpoint) : existingConnection!;
            try
            {
                if (ownsConnection) await connection.OpenAsync(token);
                var idList = string.Join(",", unitIds.Select(id => id.ToString(CultureInfo.InvariantCulture)));
                await using var command = Command(connection,
                    $"UPDATE {Engine(endpoint)}.dbg_journal SET restored_at = NOW() " +
                    $"WHERE restored_at IS NULL AND sid = ?sid AND unit IN ({idList})",
                    ("sid", sessionId));
                await command.ExecuteNonQueryAsync(token);
            }
            finally
            {
                if (ownsConnection) await connection.DisposeAsync();
            }
        }
        catch (Exception error)
        {
            Log.Open().Warn($"Restored {unitIds.Count} routine(s) but could not close their journal entries: {error.Message}");
        }
    }

    /// <summary>
    /// Closes the journal entries of one routine. When recovering, the routine is put
    /// back once and every open entry of it is closed, whichever session wrote it.
    /// </summary>
    private static async Task MarkRestoredAsync(
        DbxConnectionEndpoint endpoint, Unit unit, string sessionId, MySqlConnection? existingConnection, CancellationToken token, bool everyEntry = false, string? journalTypeOverride = null)
    {
        try
        {
            var ownsConnection = existingConnection is null || existingConnection.State != System.Data.ConnectionState.Open;
            var connection = ownsConnection ? MySqlFactory.Open(endpoint) : existingConnection!;
            try
            {
                if (ownsConnection) await connection.OpenAsync(token);
                await using var command = Command(connection,
                    $"UPDATE {Engine(endpoint)}.dbg_journal SET restored_at = NOW() " +
                    "WHERE restored_at IS NULL AND object_type = ?type AND object_schema = ?schema AND object_name = ?name"
                    + (everyEntry ? "" : " AND sid = ?sid AND unit = ?unit"),
                    ("type", journalTypeOverride ?? (unit.IsTemporary ? "TEMP_PROCEDURE" : unit.ObjectType)), ("schema", unit.Schema), ("name", unit.ActualName),
                    ("sid", sessionId), ("unit", unit.Id));
                await command.ExecuteNonQueryAsync(token);
            }
            finally
            {
                if (ownsConnection) await connection.DisposeAsync();
            }
        }
        catch (Exception error)
        {
            // The routine is back on the server; a stale open entry only costs one more restore attempt.
            Log.Open().Warn($"Restored {unit.QualifiedName} but could not close its journal entry: {error.Message}");
        }
    }

    private static MySqlCommand Command(MySqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        var command = new MySqlCommand(sql, connection) { CommandTimeout = 0 };
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        return command;
    }

    /// <summary>
    /// Reuses a single MySQL connection across multiple DDL operations, only reconnecting when
    /// the client character set changes and only sending USE/SET when database, collation, or sql_mode changes.
    /// </summary>
    private sealed class DdlWorker(DbxConnectionEndpoint endpoint) : IAsyncDisposable
    {
        private string? _charset;
        private string? _collation;
        private string? _schema;
        private string? _sqlMode;

        public MySqlConnection? Connection { get; private set; }

        public async Task PrepareForAsync(Unit unit, CancellationToken token)
        {
            var wantedCharset = string.IsNullOrEmpty(unit.CharacterSetClient) ? "utf8mb4" : unit.CharacterSetClient;
            if (Connection is null || Connection.State != System.Data.ConnectionState.Open
                || !string.Equals(_charset, wantedCharset, StringComparison.OrdinalIgnoreCase))
            {
                await DisposeConnectionAsync();
                Connection = MySqlFactory.Open(endpoint, unit.Schema, unit.CharacterSetClient);
                await Connection.OpenAsync(token);
                _charset = wantedCharset;
                _schema = null;
                _collation = null;
                _sqlMode = null;
            }

            if (!string.Equals(_schema, unit.Schema, StringComparison.Ordinal))
            {
                await Connection.ChangeDatabaseAsync(unit.Schema, token);
                _schema = unit.Schema;
            }

            if (!string.IsNullOrEmpty(unit.CharacterSetClient))
            {
                var wantedCollation = unit.CollationConnection ?? string.Empty;
                if (!string.Equals(_collation, wantedCollation, StringComparison.OrdinalIgnoreCase))
                {
                    await using var names = Command(Connection,
                        "SET NAMES ?charset" + (string.IsNullOrEmpty(wantedCollation) ? "" : " COLLATE ?collation"),
                        ("charset", unit.CharacterSetClient), ("collation", wantedCollation));
                    await names.ExecuteNonQueryAsync(token);
                    _collation = wantedCollation;
                }
            }

            if (string.IsNullOrEmpty(unit.SqlMode))
            {
                if (_sqlMode is not null)
                {
                    await using var mode = Command(Connection, "SET SESSION sql_mode = DEFAULT");
                    await mode.ExecuteNonQueryAsync(token);
                    _sqlMode = null;
                }
            }
            else if (!string.Equals(_sqlMode, unit.SqlMode, StringComparison.Ordinal))
            {
                await using var mode = Command(Connection, "SET SESSION sql_mode = ?mode", ("mode", unit.SqlMode));
                await mode.ExecuteNonQueryAsync(token);
                _sqlMode = unit.SqlMode;
            }
        }

        private async Task DisposeConnectionAsync()
        {
            if (Connection is null) return;
            try { await Connection.DisposeAsync(); } catch { }
            Connection = null;
        }

        public ValueTask DisposeAsync() => new(DisposeConnectionAsync());
    }
}
