using System.Text;
using DbxMySqlDebugger.Connections;
using DbxMySqlDebugger.Logging;
using DbxMySqlDebugger.MySql;
using DbxMySqlDebugger.Protocol;
using MySqlConnector;

namespace DbxMySqlDebugger.Engine;

/// <summary>The state of the helper objects on one server.</summary>
public sealed record EngineStatus(string Schema, bool Installed, string? Version)
{
    public string Latest => EngineInfo.LatestVersion;
    public bool UpToDate => Version == EngineInfo.LatestVersion;
}

/// <summary>Installs and upgrades the helper objects on the MySQL server.</summary>
public static class EngineInstaller
{
    /// <summary>
    /// A line that starts with this text begins a new statement of the engine script; the
    /// rest of the line may carry a comment.
    /// </summary>
    private const string Marker = "--;;";

    /// <summary>
    /// The statements of the engine script that ships with the sidecar, in order. Comment
    /// lines that precede a statement are dropped; comments inside a statement are kept.
    /// </summary>
    public static IReadOnlyList<string> Statements()
    {
        // Embedded resources carry the assembly's default namespace as a prefix.
        const string resource = "DbxMySqlDebugger.engine.engine.sql";
        using var stream = typeof(EngineInstaller).Assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"The engine script is missing from the sidecar ({resource}).");
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var statements = new List<string>();
        var lines = new List<string>();
        foreach (var rawLine in reader.ReadToEnd().Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.StartsWith(Marker, StringComparison.Ordinal))
            {
                Flush(lines, statements);
                continue;
            }
            lines.Add(line);
        }
        Flush(lines, statements);
        return statements;
    }

    private static void Flush(List<string> lines, List<string> statements)
    {
        var first = lines.FindIndex(line => line.Trim().Length > 0 && !line.TrimStart().StartsWith("--", StringComparison.Ordinal));
        if (first >= 0) statements.Add(string.Join('\n', lines.Skip(first)).Trim());
        lines.Clear();
    }

    /// <summary>Reads which engine version, if any, is installed in <paramref name="schema"/>.</summary>
    public static async Task<EngineStatus> ReadStatusAsync(
        MySqlConnection connection, string schema, CancellationToken cancellation)
    {
        long schemas;
        await using (var command = new MySqlCommand(
            "SELECT COUNT(*) FROM information_schema.SCHEMATA WHERE SCHEMA_NAME = ?name", connection))
        {
            command.Parameters.AddWithValue("name", schema);
            schemas = Convert.ToInt64(await command.ExecuteScalarAsync(cancellation), System.Globalization.CultureInfo.InvariantCulture);
        }
        if (schemas == 0) return new EngineStatus(schema, false, null);

        try
        {
            await using var command = new MySqlCommand(
                $"SELECT version FROM {SqlIdent.Quote(schema)}.dbg_version ORDER BY installed_at DESC LIMIT 1", connection);
            var version = await command.ExecuteScalarAsync(cancellation) as string;
            return new EngineStatus(schema, version is not null, version);
        }
        catch (MySqlException error) when (error.Number is 1146 or 1054)
        {
            // The schema exists but holds no engine tables: nothing is installed.
            return new EngineStatus(schema, false, null);
        }
    }

    private static readonly string[] RuntimeTables =
        ["dbg_session", "dbg_target_state", "dbg_unit", "dbg_breakpoint", "dbg_frame", "dbg_variable", "dbg_override", "dbg_touch", "dbg_eval_req", "dbg_eval_res"];

    /// <summary>
    /// Returns true when the server has <c>enforce_gtid_consistency=ON</c> or MyISAM is disabled,
    /// in which case the helper runtime tables must use InnoDB instead of MyISAM to avoid
    /// MySQL Error 1785 / Error 3161.
    /// </summary>
    public static async Task<bool> ShouldUseInnoDbRuntimeAsync(MySqlConnection connection, CancellationToken cancellation)
    {
        try
        {
            await using var cmd = new MySqlCommand("SELECT @@enforce_gtid_consistency", connection);
            var gtid = (await cmd.ExecuteScalarAsync(cancellation))?.ToString();
            if (string.Equals(gtid, "ON", StringComparison.OrdinalIgnoreCase) || gtid == "1")
                return true;
        }
        catch (MySqlException)
        {
            // Older servers without enforce_gtid_consistency.
        }

        try
        {
            await using var cmd = new MySqlCommand("SELECT @@disabled_storage_engines", connection);
            var disabled = (await cmd.ExecuteScalarAsync(cancellation))?.ToString() ?? string.Empty;
            if (disabled.Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Any(e => e.Trim().Equals("MyISAM", StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        catch (MySqlException)
        {
            // Older servers without disabled_storage_engines.
        }

        try
        {
            await using var cmd = new MySqlCommand(
                "SELECT SUPPORT FROM information_schema.ENGINES WHERE ENGINE = 'MyISAM'", connection);
            var support = (await cmd.ExecuteScalarAsync(cancellation))?.ToString();
            if (string.IsNullOrEmpty(support)
                || support.Equals("NO", StringComparison.OrdinalIgnoreCase)
                || support.Equals("DISABLED", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        catch (MySqlException)
        {
        }

        return false;
    }

    /// <summary>Returns true when <c>dbg_session</c> in <paramref name="schema"/> uses InnoDB.</summary>
    public static async Task<bool> IsInnoDbRuntimeAsync(MySqlConnection connection, string schema, CancellationToken cancellation)
    {
        try
        {
            await using var cmd = new MySqlCommand(
                "SELECT ENGINE FROM information_schema.TABLES WHERE TABLE_SCHEMA = ?schema AND TABLE_NAME = 'dbg_session'",
                connection);
            cmd.Parameters.AddWithValue("schema", schema);
            var engine = (await cmd.ExecuteScalarAsync(cancellation))?.ToString();
            return string.Equals(engine, "InnoDB", StringComparison.OrdinalIgnoreCase);
        }
        catch (MySqlException)
        {
            return false;
        }
    }

    /// <summary>
    /// Installs the engine, or upgrades it when an older version is present. Creating the
    /// objects again is harmless: a running debug session keeps its rows, and the hook
    /// routines are replaced by ones with the same names and signatures.
    /// Automatically uses InnoDB for runtime tables when GTID consistency is enforced or MyISAM is disabled.
    /// </summary>
    public static async Task<EngineStatus> InstallAsync(
        MySqlConnection connection, string schema, Log log, CancellationToken cancellation, bool? forceInnoDb = null)
    {
        if (!SqlIdent.IsValid(schema))
            throw RpcError.Plugin(ErrorKinds.InvalidInput, "helper schema name is not a valid MySQL identifier");

        var useInnoDb = forceInnoDb ?? await ShouldUseInnoDbRuntimeAsync(connection, cancellation);
        var quoted = SqlIdent.Quote(schema);
        await ExecuteAsync(connection, $"CREATE DATABASE IF NOT EXISTS {quoted}", cancellation);
        await connection.ChangeDatabaseAsync(schema, cancellation);

        // The script relies on MySQL's default behaviour for everything sql_mode restricts.
        await ExecuteAsync(connection, "SET SESSION sql_mode = ''", cancellation);
        var statements = Statements();
        foreach (var rawStatement in statements)
        {
            var statement = useInnoDb
                ? rawStatement.Replace("ENGINE = MyISAM", "ENGINE = InnoDB", StringComparison.OrdinalIgnoreCase)
                : rawStatement;
            // Table and routine names are fixed in the script; the schema is the current database.
            await ExecuteAsync(connection, statement, cancellation);
        }

        // Upgrade compatibility (0.2.3 -> 0.2.4): ensure dbg_target_state has target_conn_id column.
        try
        {
            await using var colCheck = new MySqlCommand(
                "SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = ?schema AND TABLE_NAME = 'dbg_target_state' AND COLUMN_NAME = 'target_conn_id'",
                connection);
            colCheck.Parameters.AddWithValue("schema", schema);
            var hasCol = Convert.ToInt64(await colCheck.ExecuteScalarAsync(cancellation), System.Globalization.CultureInfo.InvariantCulture) > 0;
            if (!hasCol)
                await ExecuteAsync(connection, "ALTER TABLE `dbg_target_state` ADD COLUMN `target_conn_id` BIGINT NULL DEFAULT NULL", cancellation);
        }
        catch (MySqlException)
        {
        }

        // If upgrading an existing MyISAM installation on a GTID / non-MyISAM server, migrate runtime tables to InnoDB.
        if (useInnoDb)
        {
            foreach (var table in RuntimeTables)
                await ExecuteAsync(connection, $"ALTER TABLE `{table}` ENGINE = InnoDB", cancellation);
        }

        // One row says what is installed. Rows of earlier versions would make that a
        // question of timestamps, which are exact only to the second: an upgrade right
        // after an install could then read as not installed. Both statements are one
        // transaction, so an interrupted install leaves nothing that reads as a version.
        await using (var transaction = await connection.BeginTransactionAsync(cancellation))
        {
            await using (var clear = new MySqlCommand("DELETE FROM dbg_version", connection) { Transaction = transaction })
                await clear.ExecuteNonQueryAsync(cancellation);
            await using (var version = new MySqlCommand("INSERT INTO dbg_version (version) VALUES (?version)", connection) { Transaction = transaction })
            {
                version.Parameters.AddWithValue("version", EngineInfo.LatestVersion);
                await version.ExecuteNonQueryAsync(cancellation);
            }
            await transaction.CommitAsync(cancellation);
        }
        log.Info($"Installed debug engine {EngineInfo.LatestVersion} into `{schema}` ({statements.Count} statements, runtime={(useInnoDb ? "InnoDB" : "MyISAM")})");

        return await ReadStatusAsync(connection, schema, cancellation);
    }

    /// <summary>
    /// Drops the helper debug schema after verifying no live debug sessions or unclosed journal
    /// entries remain on the server.
    /// </summary>
    public static async Task<EngineStatus> UninstallAsync(
        MySqlConnection connection, string schema, Log log, CancellationToken cancellation)
    {
        if (!SqlIdent.IsValid(schema))
            throw RpcError.Plugin(ErrorKinds.InvalidInput, "helper schema name is not a valid MySQL identifier");

        var current = await ReadStatusAsync(connection, schema, cancellation);
        if (!current.Installed) return current;

        var quoted = SqlIdent.Quote(schema);
        try
        {
            await using var liveCmd = new MySqlCommand(
                $"SELECT COUNT(*) FROM {quoted}.dbg_session s WHERE IS_USED_LOCK(CONCAT('dbxdbg.', s.sid, '.alive')) IS NOT NULL",
                connection);
            var live = Convert.ToInt64(await liveCmd.ExecuteScalarAsync(cancellation), System.Globalization.CultureInfo.InvariantCulture);
            if (live > 0)
                throw RpcError.Plugin(ErrorKinds.SessionActive, "Cannot uninstall the debug engine while a debug session is active on this server.");
        }
        catch (MySqlException error) when (error.Number is 1146 or 1049)
        {
        }

        await ExecuteAsync(connection, $"DROP DATABASE IF EXISTS {quoted}", cancellation);
        log.Info($"Uninstalled debug engine schema `{schema}`");
        return new EngineStatus(schema, false, null);
    }

    private static async Task ExecuteAsync(MySqlConnection connection, string sql, CancellationToken cancellation)
    {
        await using var command = new MySqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellation);
    }
}
