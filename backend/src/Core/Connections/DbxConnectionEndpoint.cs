using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using DbxMySqlDebugger.MySql;
using DbxMySqlDebugger.Protocol;
using MySqlConnector;

namespace DbxMySqlDebugger.Connections;

/// <summary>
/// Everything the sidecar needs to reach one DBX connection that was created through this
/// plugin's connection form. The password arrives hydrated from the DBX secret store in the
/// connection lifecycle requests and is kept in memory only.
/// </summary>
public sealed class DbxConnectionEndpoint
{
    public const string DefaultEngineSchema = "dbx_mysql_debug";
    public const int DefaultParkTimeoutSecs = 3600;
    private const int MinParkTimeoutSecs = 30;
    private const int MaxParkTimeoutSecs = 7 * 24 * 3600;

    public string Id { get; }
    public string Name { get; }
    public string ProviderId { get; }
    public string Host { get; }
    public ushort Port { get; }
    public string UserName { get; }
    public string Password { get; }
    public string? Database { get; }
    public MySqlSslMode SslMode { get; }
    public string? SslCa { get; }
    public string? SslCert { get; }
    public string? SslKey { get; }
    public string? SshHost { get; }
    public ushort SshPort { get; }
    public string? SshUser { get; }
    public string? SshKeyPath { get; }
    public string? SshProxyJump { get; }
    public string EngineSchema { get; }
    public int ParkTimeoutSecs { get; }

    public bool UsesSshTunnel => !string.IsNullOrWhiteSpace(SshHost) && !string.IsNullOrWhiteSpace(SshUser);

    private DbxConnectionEndpoint(
        string id, string name, string providerId, string host, ushort port, string userName, string password,
        string? database, MySqlSslMode sslMode, string engineSchema, int parkTimeoutSecs,
        string? sslCa = null, string? sslCert = null, string? sslKey = null,
        string? sshHost = null, ushort sshPort = 22, string? sshUser = null, string? sshKeyPath = null, string? sshProxyJump = null)
    {
        Id = id;
        Name = name;
        ProviderId = providerId;
        Host = host;
        Port = port;
        UserName = userName;
        Password = password;
        Database = database;
        SslMode = sslMode;
        SslCa = string.IsNullOrWhiteSpace(sslCa) ? null : sslCa.Trim();
        SslCert = string.IsNullOrWhiteSpace(sslCert) ? null : sslCert.Trim();
        SslKey = string.IsNullOrWhiteSpace(sslKey) ? null : sslKey.Trim();
        SshHost = string.IsNullOrWhiteSpace(sshHost) ? null : sshHost.Trim();
        SshPort = sshPort == 0 ? (ushort)22 : sshPort;
        SshUser = string.IsNullOrWhiteSpace(sshUser) ? null : sshUser.Trim();
        SshKeyPath = string.IsNullOrWhiteSpace(sshKeyPath) ? null : sshKeyPath.Trim();
        SshProxyJump = string.IsNullOrWhiteSpace(sshProxyJump) ? null : sshProxyJump.Trim();
        EngineSchema = engineSchema;
        ParkTimeoutSecs = parkTimeoutSecs;
    }

    public DbxConnectionEndpoint WithForwardedEndpoint(string forwardedHost, ushort forwardedPort) =>
        new(Id, Name, ProviderId, forwardedHost, forwardedPort, UserName, Password,
            Database, SslMode, EngineSchema, ParkTimeoutSecs,
            SslCa, SslCert, SslKey, SshHost, SshPort, SshUser, SshKeyPath, SshProxyJump);

    public override string ToString() => $"{UserName}@{Host}:{Port} (connection {Id})";

    /// <summary>
    /// An endpoint built directly from its parts, for callers that do not receive a
    /// lifecycle payload from the host (tools, tests).
    /// </summary>
    public static DbxConnectionEndpoint Create(
        string id, string host, ushort port, string userName, string password, string? database,
        MySqlSslMode sslMode = MySqlSslMode.Preferred, string engineSchema = DefaultEngineSchema, int parkTimeoutSecs = DefaultParkTimeoutSecs,
        string name = "") =>
        new(id, name, "dbx-mysql-debugger.connection", host, port, userName, password, database, sslMode, engineSchema, parkTimeoutSecs);

    /// <summary>
    /// Reads the <c>connection/test|connect|disconnect</c> payload:
    /// <c>{ provider: {id, databaseType}, connection: {id, host, port, username, external_config,
    /// connection_secrets, ...}, runtime: {host, port} | null }</c>. Field names are also
    /// accepted in camelCase so a host spelling change does not break the plugin.
    /// </summary>
    public static DbxConnectionEndpoint FromLifecycle(JsonNode? parameters)
    {
        var connection = Object(parameters, "connection");
        var runtime = Object(parameters, "runtime");
        var provider = Object(parameters, "provider");

        var id = Text(connection?["id"]);
        if (string.IsNullOrEmpty(id)) throw RpcError.InvalidParams("connection id is missing");
        var name = Text(connection?["name"]) ?? string.Empty;

        // DBX resolves SSH tunnels and proxies into `runtime`; use it when present.
        var host = FirstText(Object(runtime, "endpoint")?["host"], runtime?["host"], connection?["host"]) ?? "127.0.0.1";
        var port = ParsePort(FirstText(Object(runtime, "endpoint")?["port"], runtime?["port"], connection?["port"]));

        var secrets = Object(connection, "connection_secrets", "connectionSecrets", "secrets");
        var config = Object(connection, "external_config", "externalConfig", "config");
        var userName = Text(connection?["username"]) ?? "root";
        var password = FirstText(secrets?["password"], connection?["password"]) ?? string.Empty;
        var database = FirstText(connection?["database"], connection?["default_database"], connection?["defaultDatabase"]);

        var sslMode = ParseSslMode(Text(config?["ssl_mode"]) ?? Text(config?["sslMode"]));
        var engineSchema = Text(config?["engine_schema"]) ?? Text(config?["engineSchema"]);
        if (string.IsNullOrWhiteSpace(engineSchema)) engineSchema = DefaultEngineSchema;
        if (!SqlIdent.IsValid(engineSchema)) throw RpcError.InvalidParams("helper schema is not a valid MySQL identifier");

        var parkTimeout = int.TryParse(Text(config?["park_timeout_secs"]) ?? Text(config?["parkTimeoutSecs"]), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, MinParkTimeoutSecs, MaxParkTimeoutSecs)
            : DefaultParkTimeoutSecs;

        return new DbxConnectionEndpoint(
            id, name, Text(provider?["id"]) ?? string.Empty, host, port, userName, password,
            string.IsNullOrEmpty(database) ? null : database, sslMode, engineSchema, parkTimeout);
    }

    /// <summary>
    /// Reads a quick-connect payload sent directly from the workbench modal:
    /// <c>{ id?, name, host, port, username, password, database?, sslMode?, engineSchema?, parkTimeoutSecs? }</c>.
    /// </summary>
    public static DbxConnectionEndpoint FromQuickConnect(JsonNode? parameters, string assignedId, string? passwordOverride = null)
    {
        if (parameters is not JsonObject obj)
            throw RpcError.InvalidParams("quick-connect parameters must be an object");

        var host = Text(obj["host"])?.Trim();
        if (string.IsNullOrEmpty(host))
            throw RpcError.InvalidParams("host is required");

        var portRaw = Text(obj["port"]);
        ushort port = 3306;
        if (!string.IsNullOrWhiteSpace(portRaw))
        {
            if (!ushort.TryParse(portRaw, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port == 0)
                throw RpcError.InvalidParams("port must be an integer between 1 and 65535");
        }

        var name = Text(obj["name"])?.Trim();
        if (string.IsNullOrEmpty(name)) name = $"{host}:{port} Debug";

        var userName = Text(obj["username"])?.Trim();
        if (string.IsNullOrEmpty(userName)) userName = "root";

        var password = passwordOverride ?? Text(obj["password"]) ?? string.Empty;
        var database = Text(obj["database"])?.Trim();
        var sslMode = ParseSslMode(Text(obj["sslMode"]) ?? Text(obj["ssl_mode"]));

        var engineSchema = Text(obj["engineSchema"]) ?? Text(obj["engine_schema"]);
        if (string.IsNullOrWhiteSpace(engineSchema)) engineSchema = DefaultEngineSchema;
        engineSchema = engineSchema.Trim();
        if (!SqlIdent.IsValid(engineSchema))
            throw RpcError.InvalidParams("helper schema is not a valid MySQL identifier");

        var parkTimeout = int.TryParse(Text(obj["parkTimeoutSecs"]) ?? Text(obj["park_timeout_secs"]), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, MinParkTimeoutSecs, MaxParkTimeoutSecs)
            : DefaultParkTimeoutSecs;

        var sslCa = Text(obj["sslCa"]) ?? Text(obj["ssl_ca"]);
        var sslCert = Text(obj["sslCert"]) ?? Text(obj["ssl_cert"]);
        var sslKey = Text(obj["sslKey"]) ?? Text(obj["ssl_key"]);
        var sshHost = Text(obj["sshHost"]) ?? Text(obj["ssh_host"]);
        var sshPortRaw = Text(obj["sshPort"]) ?? Text(obj["ssh_port"]);
        ushort sshPort = 22;
        if (!string.IsNullOrWhiteSpace(sshPortRaw) && ushort.TryParse(sshPortRaw, NumberStyles.None, CultureInfo.InvariantCulture, out var sp) && sp > 0)
            sshPort = sp;
        var sshUser = Text(obj["sshUser"]) ?? Text(obj["ssh_user"]);
        var sshKeyPath = Text(obj["sshKeyPath"]) ?? Text(obj["ssh_key_path"]);
        var sshProxyJump = Text(obj["sshProxyJump"]) ?? Text(obj["ssh_proxy_jump"]);

        return new DbxConnectionEndpoint(
            assignedId, name, "dbx-mysql-debugger.connection", host, port, userName, password,
            string.IsNullOrEmpty(database) ? null : database, sslMode, engineSchema, parkTimeout,
            sslCa, sslCert, sslKey, sshHost, sshPort, sshUser, sshKeyPath, sshProxyJump);
    }

    private static ushort ParsePort(string? text) =>
        ushort.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port != 0 ? port : (ushort)3306;

    private static MySqlSslMode ParseSslMode(string? text) => text?.ToLowerInvariant() switch
    {
        "disabled" or "none" => MySqlSslMode.None,
        "required" => MySqlSslMode.Required,
        "verify-ca" => MySqlSslMode.VerifyCA,
        "verify-full" => MySqlSslMode.VerifyFull,
        _ => MySqlSslMode.Preferred
    };

    private static JsonObject? Object(JsonNode? parent) => parent as JsonObject;

    /// <summary>The first child object stored under any of <paramref name="keys"/>.</summary>
    private static JsonObject? Object(JsonNode? parent, params string[] keys)
    {
        if (parent is not JsonObject obj) return null;
        foreach (var key in keys)
        {
            if (obj.TryGetPropertyValue(key, out var child) && child is JsonObject childObject) return childObject;
        }
        return null;
    }

    private static string? Text(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        return value.GetValueKind() switch
        {
            JsonValueKind.String => value.GetValue<string>(),
            JsonValueKind.Number => value.ToJsonString(),
            _ => null
        };
    }

    private static string? FirstText(params JsonNode?[] nodes)
    {
        foreach (var node in nodes)
        {
            if (Text(node) is { Length: > 0 } text) return text;
        }
        return null;
    }
}
