using System.Text.Json.Nodes;
using DbxMySqlDebugger.Connections;
using DbxMySqlDebugger.Engine;
using DbxMySqlDebugger.Logging;
using DbxMySqlDebugger.MySql;
using MySqlConnector;

namespace DbxMySqlDebugger.Tests;

/// <summary>
/// What the server says about a routine with SHOW CREATE: its definition, and the session
/// settings it records when the routine is created and replays when it runs.
/// </summary>
public sealed record RoutineRecord(string Definition, string SqlMode, string CharacterSet, string Collation);

/// <summary>
/// A throwaway MySQL server that the tests may create, replace and drop objects in. It must
/// not be one of the developer's own servers: the tests replace routines and write tables,
/// so the connection string has to name a sandbox.
/// </summary>
/// <example>
/// DBX_TEST_MYSQL="Server=127.0.0.1;Port=33906;User ID=root;SSL Mode=None;Database=dbg_demo"
/// </example>
public sealed class SandboxServer
{
    private const string EnvironmentVariable = "DBX_TEST_MYSQL";

    public string Version { get; }
    public string EngineSchema { get; } = "dbx_mysql_debug";
    public bool IsVersion8 => Version.StartsWith('8');

    private readonly MySqlConnectionStringBuilder _builder;

    private SandboxServer(MySqlConnectionStringBuilder builder, string version)
    {
        _builder = builder;
        Version = version;
    }

    /// <summary>The server named by the environment, or null when none is configured.</summary>
    public static async Task<SandboxServer?> ConnectAsync()
    {
        var settings = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (string.IsNullOrWhiteSpace(settings)) return null;
        var builder = new MySqlConnectionStringBuilder(settings) { Pooling = false, AllowUserVariables = true };

        // Refuse anything that does not look like a sandbox: these tests replace routines.
        if (!builder.Server.StartsWith("127.0.0.1") && builder.Server != "localhost")
            throw new InvalidOperationException($"{EnvironmentVariable} must point at a local sandbox server.");
        if (builder.Port is not (>= 33900 and <= 33999))
            throw new InvalidOperationException($"{EnvironmentVariable} must use a sandbox port (33900-33999), found {builder.Port}.");

        await using var connection = new MySqlConnection(builder.ConnectionString);
        await connection.OpenAsync();
        await using var command = new MySqlCommand("SELECT VERSION()", connection);
        return new SandboxServer(builder, (string)(await command.ExecuteScalarAsync())!);
    }

    /// <param name="parkTimeoutSecs">How long a routine of the session waits at a stop before it runs on by itself.</param>
    public DbxConnectionEndpoint Endpoint(int parkTimeoutSecs = 30) => DbxConnectionEndpoint.Create(
        "sandbox", _builder.Server, (ushort)_builder.Port, _builder.UserID, _builder.Password, "dbg_demo",
        MySqlSslMode.None, EngineSchema, parkTimeoutSecs);

    /// <summary>
    /// The payload of <c>connection/connect</c> for this server, shaped the way the host
    /// sends it, so that a test can connect a <c>Plugin</c> like the host does.
    /// </summary>
    /// <param name="connectionId">The id the host gives the connection; the plugin knows it by this.</param>
    /// <param name="user">Another account than the sandbox's own, such as one with fewer privileges.</param>
    public JsonObject Lifecycle(string connectionId = "sandbox", string? user = null, string? password = null)
    {
        var secrets = new JsonObject { ["password"] = password ?? _builder.Password };
        return new JsonObject
        {
            ["provider"] = new JsonObject { ["id"] = "dbx-mysql-debugger.connection", ["databaseType"] = "mysql-debug" },
            ["connection"] = new JsonObject
            {
                ["id"] = connectionId,
                ["host"] = _builder.Server,
                ["port"] = (int)_builder.Port,
                ["username"] = user ?? _builder.UserID,
                ["database"] = _builder.Database,
                ["connection_secrets"] = secrets,
                ["external_config"] = new JsonObject { ["engine_schema"] = EngineSchema, ["park_timeout_secs"] = 30 },
                ["read_only"] = false
            }
        };
    }

    /// <summary>What SHOW CREATE says about a routine: its definition, and the session settings the server recorded when it was created.</summary>
    public async Task<RoutineRecord> RoutineRecordAsync(string type, string name)
    {
        await using var connection = await OpenAsync();
        await connection.ChangeDatabaseAsync("dbg_demo");
        await using var command = new MySqlCommand($"SHOW CREATE {type} `{name}`", connection);
        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();
        return new RoutineRecord(reader.GetString(2), reader.GetString("sql_mode"), reader.GetString("character_set_client"), reader.GetString("collation_connection"));
    }

    /// <summary>A fresh, unpooled connection; sessions depend on per-connection state.</summary>
    public async Task<MySqlConnection> OpenAsync()
    {
        var connection = new MySqlConnection(_builder.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    /// <summary>
    /// Runs one statement, or a script whose statements are separated by a semicolon at
    /// the end of a line. A statement that contains semicolons itself, such as a CREATE
    /// PROCEDURE, has to be passed on its own.
    /// </summary>
    public async Task ExecuteAsync(string sql)
    {
        await using var connection = await OpenAsync();
        foreach (var statement in sql.Split(";\n").Select(part => part.Trim()).Where(part => part.Length > 0))
        {
            await using var command = new MySqlCommand(statement, connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    /// <summary>Runs one statement as a whole, whatever semicolons it contains.</summary>
    public async Task ExecuteStatementAsync(string sql)
    {
        await using var connection = await OpenAsync();
        await connection.ChangeDatabaseAsync("dbg_demo");
        await using var command = new MySqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>Creates a routine in dbg_demo from its CREATE statement, replacing one of the same name.</summary>
    public async Task CreateRoutineAsync(string keyword, string name, string createStatement)
    {
        await using (var drop = new MySqlCommand($"DROP {keyword} IF EXISTS dbg_demo.`{name}`", await OpenAsync()))
            await drop.ExecuteNonQueryAsync();
        await ExecuteStatementAsync(createStatement);
    }

    /// <summary>How many routines of dbg_demo have the given name.</summary>
    public async Task<long> CountRoutineAsync(string name)
    {
        await using var connection = await OpenAsync();
        await using var command = new MySqlCommand("SELECT COUNT(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = 'dbg_demo' AND ROUTINE_NAME = ?name", connection);
        command.Parameters.AddWithValue("name", name);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    /// <summary>The statement that creates the routine, or null when there is none.</summary>
    public async Task<string?> ShowCreateAsync(string type, string schema, string name)
    {
        await using var connection = await OpenAsync();
        await using var command = new MySqlCommand($"SHOW CREATE {type} `{schema}`.`{name}`", connection);
        try
        {
            await using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync()) return null;
            return reader.GetString(2);
        }
        catch (MySqlException error) when (error.Number == 1305)
        {
            // The server says the routine does not exist: list what it does have.
            var names = new List<string>();
            await using (var list = new MySqlCommand($"SELECT ROUTINE_NAME FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = ?schema", connection))
            {
                list.Parameters.AddWithValue("schema", schema);
                await using var reader = await list.ExecuteReaderAsync();
                while (await reader.ReadAsync()) names.Add(reader.GetString(0));
            }
            throw new InvalidOperationException($"{error.Message} (routines in {schema} seen from a new connection: {string.Join(", ", names)}; database of this connection: {connection.Database})");
        }
    }

    /// <summary>A single value as text.</summary>
    public async Task<string?> ScalarAsync(string sql)
    {
        await using var connection = await OpenAsync();
        await using var command = new MySqlCommand(sql, connection);
        return (await command.ExecuteScalarAsync())?.ToString();
    }

    public async Task EnsureEngineAsync()
    {
        await using var connection = await OpenAsync();
        await EngineInstaller.InstallAsync(connection, EngineSchema, Log.Open(), CancellationToken.None);
    }
}
