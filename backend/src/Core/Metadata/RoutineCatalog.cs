using DbxMySqlDebugger.Connections;
using DbxMySqlDebugger.MySql;
using DbxMySqlDebugger.Protocol;
using MySqlConnector;

namespace DbxMySqlDebugger.Metadata;

public sealed record RoutineInfo(string Name, string Type, string? ReturnType, string? Comment);

public sealed record TriggerInfo(string Name, string Table, string Timing, string Event);

public sealed record EventInfo(string Name, string Status, string EventType, string? Schedule);

/// <summary>A table or a view. <paramref name="Type"/> is <c>TABLE</c> or <c>VIEW</c>.</summary>
public sealed record TableInfo(string Name, string Type);

/// <summary>What SHOW CREATE TABLE says of a table or a view: the statement that creates it.</summary>
public sealed record TableSource(string Type, string Definition);

/// <summary>Routines, triggers, events, tables and views of every user schema, grouped by schema name.</summary>
public sealed class ServerObjects
{
    public required IReadOnlyList<string> Databases { get; init; }
    public required IReadOnlyDictionary<string, IReadOnlyList<RoutineInfo>> Routines { get; init; }
    public required IReadOnlyDictionary<string, IReadOnlyList<TriggerInfo>> Triggers { get; init; }
    public required IReadOnlyDictionary<string, IReadOnlyList<EventInfo>> Events { get; init; }
    public required IReadOnlyDictionary<string, IReadOnlyList<TableInfo>> Tables { get; init; }
}

/// <summary>The server's own copy of a routine, as returned by SHOW CREATE.</summary>
public sealed record RoutineSource(
    string Name, string Type, string CreateStatement, string SqlMode,
    string CharacterSetClient, string CollationConnection, string DatabaseCollation);

/// <summary>Reads routine metadata from the MySQL server.</summary>
public static class RoutineCatalog
{
    private static readonly HashSet<string> SystemSchemas = new(StringComparer.OrdinalIgnoreCase)
    {
        "information_schema", "performance_schema", "mysql", "sys"
    };

    public static bool IsSystemSchema(string schema) => SystemSchemas.Contains(schema);

    /// <summary>
    /// Lists every user schema with its routines, triggers, tables and views in four
    /// information_schema queries. Schemas the account cannot see into still appear,
    /// without entries. Of the tables only names and types are read.
    /// </summary>
    public static async Task<ServerObjects> ListAllAsync(MySqlConnection connection, CancellationToken cancellation)
    {
        var databases = new List<string>();
        var routines = new Dictionary<string, List<RoutineInfo>>(StringComparer.Ordinal);
        var triggers = new Dictionary<string, List<TriggerInfo>>(StringComparer.Ordinal);
        var events = new Dictionary<string, List<EventInfo>>(StringComparer.Ordinal);
        var tables = new Dictionary<string, List<TableInfo>>(StringComparer.Ordinal);

        await using (var command = new MySqlCommand("SELECT SCHEMA_NAME FROM information_schema.SCHEMATA ORDER BY SCHEMA_NAME", connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellation))
        {
            while (await reader.ReadAsync(cancellation))
            {
                if (reader.IsDBNull(0)) continue;
                var schema = reader.GetString(0);
                if (schema.Length == 0 || SystemSchemas.Contains(schema)) continue;
                databases.Add(schema);
                routines[schema] = [];
                triggers[schema] = [];
                events[schema] = [];
                tables[schema] = [];
            }
        }

        await using (var command = new MySqlCommand(
            """
            SELECT ROUTINE_SCHEMA, ROUTINE_NAME, ROUTINE_TYPE, DTD_IDENTIFIER, ROUTINE_COMMENT
            FROM information_schema.ROUTINES
            ORDER BY ROUTINE_SCHEMA, ROUTINE_TYPE, ROUTINE_NAME
            """, connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellation))
        {
            while (await reader.ReadAsync(cancellation))
            {
                if (reader.IsDBNull(0) || !routines.TryGetValue(reader.GetString(0), out var list)) continue;
                list.Add(new RoutineInfo(
                    GetString(reader, 1) ?? string.Empty, GetString(reader, 2) ?? string.Empty,
                    GetString(reader, 3), GetString(reader, 4)));
            }
        }

        await using (var command = new MySqlCommand(
            """
            SELECT TRIGGER_SCHEMA, TRIGGER_NAME, EVENT_OBJECT_TABLE, ACTION_TIMING, EVENT_MANIPULATION
            FROM information_schema.TRIGGERS
            ORDER BY TRIGGER_SCHEMA, EVENT_OBJECT_TABLE, ACTION_ORDER
            """, connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellation))
        {
            while (await reader.ReadAsync(cancellation))
            {
                if (reader.IsDBNull(0) || !triggers.TryGetValue(reader.GetString(0), out var list)) continue;
                list.Add(new TriggerInfo(
                    GetString(reader, 1) ?? string.Empty, GetString(reader, 2) ?? string.Empty,
                    GetString(reader, 3) ?? string.Empty, GetString(reader, 4) ?? string.Empty));
            }
        }

        try
        {
            await using var command = new MySqlCommand(
                """
                SELECT EVENT_SCHEMA, EVENT_NAME, STATUS, EVENT_TYPE, INTERVAL_VALUE, INTERVAL_FIELD, EXECUTE_AT
                FROM information_schema.EVENTS
                ORDER BY EVENT_SCHEMA, EVENT_NAME
                """, connection);
            await using var reader = await command.ExecuteReaderAsync(cancellation);
            while (await reader.ReadAsync(cancellation))
            {
                if (reader.IsDBNull(0) || !events.TryGetValue(reader.GetString(0), out var list)) continue;
                var status = GetString(reader, 2) ?? string.Empty;
                var eventType = GetString(reader, 3) ?? string.Empty;
                var intervalVal = GetString(reader, 4);
                var intervalField = GetString(reader, 5);
                var executeAt = reader.IsDBNull(6) ? null : reader.GetValue(6)?.ToString();
                var schedule = !string.IsNullOrEmpty(intervalVal) && !string.IsNullOrEmpty(intervalField)
                    ? $"EVERY {intervalVal} {intervalField}"
                    : executeAt;
                list.Add(new EventInfo(GetString(reader, 1) ?? string.Empty, status, eventType, schedule));
            }
        }
        catch (MySqlException)
        {
            // Account may not have privileges to query information_schema.EVENTS.
        }

        await using (var command = new MySqlCommand(
            """
            SELECT TABLE_SCHEMA, TABLE_NAME, TABLE_TYPE
            FROM information_schema.TABLES
            WHERE TABLE_TYPE IN ('BASE TABLE', 'VIEW')
            ORDER BY TABLE_SCHEMA, TABLE_NAME
            """, connection))
        await using (var reader = await command.ExecuteReaderAsync(cancellation))
        {
            while (await reader.ReadAsync(cancellation))
            {
                if (reader.IsDBNull(0) || !tables.TryGetValue(reader.GetString(0), out var list)) continue;
                list.Add(new TableInfo(GetString(reader, 1) ?? string.Empty, GetString(reader, 2) == "VIEW" ? "VIEW" : "TABLE"));
            }
        }

        return new ServerObjects
        {
            Databases = databases,
            Routines = routines.ToDictionary(entry => entry.Key, entry => (IReadOnlyList<RoutineInfo>)entry.Value, StringComparer.Ordinal),
            Triggers = triggers.ToDictionary(entry => entry.Key, entry => (IReadOnlyList<TriggerInfo>)entry.Value, StringComparer.Ordinal),
            Events = events.ToDictionary(entry => entry.Key, entry => (IReadOnlyList<EventInfo>)entry.Value, StringComparer.Ordinal),
            Tables = tables.ToDictionary(entry => entry.Key, entry => (IReadOnlyList<TableInfo>)entry.Value, StringComparer.Ordinal)
        };
    }

    /// <summary>Returns column names grouped by table/view name for <paramref name="schema"/> (for editor autocomplete).</summary>
    public static async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> GetTableColumnsAsync(
        MySqlConnection connection, string schema, IReadOnlyList<string>? tableFilter, CancellationToken cancellation)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var hasFilter = tableFilter is { Count: > 0 };
        await using var command = new MySqlCommand { Connection = connection };
        if (hasFilter)
        {
            var placeholders = new List<string>(tableFilter!.Count);
            for (var i = 0; i < tableFilter.Count && i < 128; i++)
            {
                var p = $"t{i}";
                placeholders.Add("?" + p);
                command.Parameters.AddWithValue(p, tableFilter[i]);
            }
            command.CommandText =
                $"SELECT TABLE_NAME, COLUMN_NAME FROM information_schema.COLUMNS " +
                $"WHERE TABLE_SCHEMA = ?schema AND TABLE_NAME IN ({string.Join(",", placeholders)}) " +
                "ORDER BY TABLE_NAME, ORDINAL_POSITION";
        }
        else
        {
            command.CommandText =
                "SELECT TABLE_NAME, COLUMN_NAME FROM information_schema.COLUMNS " +
                "WHERE TABLE_SCHEMA = ?schema ORDER BY TABLE_NAME, ORDINAL_POSITION LIMIT 12000";
        }
        command.Parameters.AddWithValue("schema", schema);
        await using var reader = await command.ExecuteReaderAsync(cancellation);
        while (await reader.ReadAsync(cancellation))
        {
            var table = GetString(reader, 0);
            var col = GetString(reader, 1);
            if (string.IsNullOrEmpty(table) || string.IsNullOrEmpty(col)) continue;
            if (!result.TryGetValue(table, out var cols)) result[table] = cols = [];
            cols.Add(col);
        }
        return result.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The statement that creates a table or a view, as SHOW CREATE TABLE gives it: it is
    /// SHOW CREATE TABLE for a view as well. A name that is no table or view of the schema
    /// is reported as not found, and not as an error of the server's.
    /// </summary>
    public static async Task<TableSource?> GetTableAsync(
        MySqlConnection connection, string schema, string name, CancellationToken cancellation)
    {
        // Identifiers cannot be bound as parameters; both are validated and quoted.
        await using var command = new MySqlCommand($"SHOW CREATE TABLE {SqlIdent.QuoteQualified(schema, name)}", connection);
        MySqlDataReader reader;
        try
        {
            reader = await command.ExecuteReaderAsync(cancellation);
        }
        catch (MySqlException error) when (error.Number == 1146)
        {
            return null;
        }
        await using (reader)
        {
            if (!await reader.ReadAsync(cancellation)) return null;
            var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
            // A view answers with "Create View" in place of "Create Table".
            var view = Array.IndexOf(columns, "Create View");
            var definition = view >= 0 ? view : Array.IndexOf(columns, "Create Table");
            if (definition < 0 || reader.IsDBNull(definition))
                throw new InvalidOperationException($"SHOW CREATE TABLE {schema}.{name} came back without the statement.");
            return new TableSource(view >= 0 ? "VIEW" : "TABLE", reader.GetString(definition));
        }
    }

    /// <summary>
    /// The server's own copy of a routine, as returned by SHOW CREATE. A name that is no
    /// procedure or function of the schema is reported as not found, and not as an error
    /// of the server's: the server does not look at what a CALL names until the call runs,
    /// so a routine can call one that is not there.
    /// </summary>
    /// <param name="type"><c>PROCEDURE</c> or <c>FUNCTION</c>.</param>
    /// <exception cref="RpcError">The account may list the routine but not read it: the server then answers with a definition that is NULL.</exception>
    public static async Task<RoutineSource?> GetRoutineAsync(
        MySqlConnection connection, string schema, string name, string type, CancellationToken cancellation)
    {
        if (type.Equals("TRIGGER", StringComparison.OrdinalIgnoreCase))
            return await GetTriggerSourceAsync(connection, schema, name, cancellation);
        if (type.Equals("EVENT", StringComparison.OrdinalIgnoreCase))
            return await GetEventSourceAsync(connection, schema, name, cancellation);

        var keyword = type.Equals("FUNCTION", StringComparison.OrdinalIgnoreCase) ? "FUNCTION" : "PROCEDURE";
        // Identifiers cannot be bound as parameters; both are validated and quoted.
        await using var command = new MySqlCommand(
            $"SHOW CREATE {keyword} {SqlIdent.QuoteQualified(schema, name)}", connection);
        MySqlDataReader reader;
        try
        {
            reader = await command.ExecuteReaderAsync(cancellation);
        }
        catch (MySqlException error) when (error.Number == 1305)
        {
            return null;
        }
        await using (reader)
        {
            if (!await reader.ReadAsync(cancellation)) return null;

            var definition = reader.GetOrdinal(keyword == "FUNCTION" ? "Create Function" : "Create Procedure");
            // The server lists a routine to every account, but shows what it is only to some.
            if (reader.IsDBNull(definition))
                throw RpcError.Plugin(ErrorKinds.RoutineHidden,
                    $"The server does not show the definition of {keyword} {schema}.{name} to this account. The account has to be the one the routine was created by (its DEFINER), "
                    + "or have the SHOW ROUTINE privilege (MySQL 8.0.20 and later), or be allowed to read mysql.proc (MySQL 5.7).");
            return new RoutineSource(
                name, keyword,
                reader.GetString(definition),
                GetString(reader, reader.GetOrdinal("sql_mode")) ?? string.Empty,
                GetString(reader, reader.GetOrdinal("character_set_client")) ?? string.Empty,
                GetString(reader, reader.GetOrdinal("collation_connection")) ?? string.Empty,
                GetString(reader, reader.GetOrdinal("Database Collation")) ?? string.Empty);
        }
    }

    public static async Task<RoutineSource?> GetEventSourceAsync(
        MySqlConnection connection, string schema, string name, CancellationToken cancellation)
    {
        await using var command = new MySqlCommand($"SHOW CREATE EVENT {SqlIdent.QuoteQualified(schema, name)}", connection);
        MySqlDataReader reader;
        try
        {
            reader = await command.ExecuteReaderAsync(cancellation);
        }
        catch (MySqlException error) when (error.Number == 1539)
        {
            return null;
        }
        await using (reader)
        {
            if (!await reader.ReadAsync(cancellation)) return null;
            var ordinal = reader.GetOrdinal("Create Event");
            if (reader.IsDBNull(ordinal))
                throw RpcError.Plugin(ErrorKinds.RoutineHidden,
                    $"The server does not show the definition of EVENT {schema}.{name} to this account.");
            return new RoutineSource(
                name, "EVENT",
                reader.GetString(ordinal),
                GetString(reader, reader.GetOrdinal("sql_mode")) ?? string.Empty,
                GetString(reader, reader.GetOrdinal("character_set_client")) ?? string.Empty,
                GetString(reader, reader.GetOrdinal("collation_connection")) ?? string.Empty,
                GetString(reader, reader.GetOrdinal("Database Collation")) ?? string.Empty);
        }
    }

    public static async Task<RoutineSource?> GetTriggerSourceAsync(
        MySqlConnection connection, string schema, string name, CancellationToken cancellation)
    {
        await using var command = new MySqlCommand($"SHOW CREATE TRIGGER {SqlIdent.QuoteQualified(schema, name)}", connection);
        MySqlDataReader reader;
        try
        {
            reader = await command.ExecuteReaderAsync(cancellation);
        }
        catch (MySqlException error) when (error.Number == 1360)
        {
            return null;
        }
        await using (reader)
        {
            if (!await reader.ReadAsync(cancellation)) return null;
            var ordinal = reader.GetOrdinal("SQL Original Statement");
            if (reader.IsDBNull(ordinal))
                throw RpcError.Plugin(ErrorKinds.RoutineHidden,
                    $"The server does not show the definition of TRIGGER {schema}.{name} to this account.");
            return new RoutineSource(
                name, "TRIGGER",
                reader.GetString(ordinal),
                GetString(reader, reader.GetOrdinal("sql_mode")) ?? string.Empty,
                GetString(reader, reader.GetOrdinal("character_set_client")) ?? string.Empty,
                GetString(reader, reader.GetOrdinal("collation_connection")) ?? string.Empty,
                GetString(reader, reader.GetOrdinal("Database Collation")) ?? string.Empty);
        }
    }

    /// <summary>
    /// The statement that creates a trigger, as SHOW CREATE TRIGGER gives it. A name that
    /// is no trigger of the schema is reported as not found, and not as an error of the
    /// server's.
    /// </summary>
    public static async Task<string?> GetTriggerAsync(
        MySqlConnection connection, string schema, string name, CancellationToken cancellation)
    {
        await using var command = new MySqlCommand($"SHOW CREATE TRIGGER {SqlIdent.QuoteQualified(schema, name)}", connection);
        MySqlDataReader reader;
        try
        {
            reader = await command.ExecuteReaderAsync(cancellation);
        }
        catch (MySqlException error) when (error.Number == 1360)
        {
            return null;
        }
        await using (reader)
        {
            if (!await reader.ReadAsync(cancellation)) return null;
            var ordinal = reader.GetOrdinal("SQL Original Statement");
            return reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
        }
    }

    private static string? GetString(MySqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
