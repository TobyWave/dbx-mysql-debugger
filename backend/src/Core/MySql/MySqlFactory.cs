using DbxMySqlDebugger.Connections;
using MySqlConnector;

namespace DbxMySqlDebugger.MySql;

public static class MySqlFactory
{
    /// <summary>
    /// Creates an unpooled connection. Debug sessions depend on per-session state (user
    /// variables, named locks, open transactions), so connections must never be shared.
    /// </summary>
    /// <param name="characterSet">
    /// The encoding of the connection, when it has to be something other than utf8mb4: a
    /// routine that is created again must be sent in the character set it records.
    /// </param>
    public static MySqlConnection Open(DbxConnectionEndpoint endpoint, string? database = null, string? characterSet = null)
    {
        var builder = new MySqlConnectionStringBuilder
        {
            Server = endpoint.Host,
            Port = endpoint.Port,
            UserID = endpoint.UserName,
            Password = endpoint.Password,
            SslMode = endpoint.SslMode,
            // Only consulted when TLS is off (or Preferred falls back to plain) and the account
            // uses caching_sha2_password (default in MySQL 8.0 / 8.4 / 9.x).
            AllowPublicKeyRetrieval = endpoint.SslMode is MySqlSslMode.None or MySqlSslMode.Preferred,
            CharacterSet = string.IsNullOrEmpty(characterSet) ? "utf8mb4" : characterSet,
            Pooling = false,
            AllowUserVariables = true,
            ConnectionTimeout = 15
        };
        if (!string.IsNullOrEmpty(endpoint.SslCa)) builder.SslCa = endpoint.SslCa;
        if (!string.IsNullOrEmpty(endpoint.SslCert)) builder.SslCert = endpoint.SslCert;
        if (!string.IsNullOrEmpty(endpoint.SslKey)) builder.SslKey = endpoint.SslKey;
        var target = database ?? endpoint.Database;
        if (!string.IsNullOrEmpty(target)) builder.Database = target;
        return new MySqlConnection(builder.ConnectionString);
    }
}
