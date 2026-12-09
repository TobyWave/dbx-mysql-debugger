using DbxMySqlDebugger.Protocol;

namespace DbxMySqlDebugger.Connections;

/// <summary>The DBX connections this plugin currently holds credentials for.</summary>
public sealed class ConnectionRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<string, DbxConnectionEndpoint> _endpoints = new(StringComparer.Ordinal);

    public void Register(DbxConnectionEndpoint endpoint)
    {
        lock (_gate) _endpoints[endpoint.Id] = endpoint;
    }

    public DbxConnectionEndpoint? Remove(string? connectionId)
    {
        if (string.IsNullOrEmpty(connectionId)) return null;
        lock (_gate) return _endpoints.Remove(connectionId, out var endpoint) ? endpoint : null;
    }

    public DbxConnectionEndpoint? Find(string? connectionId)
    {
        if (string.IsNullOrEmpty(connectionId)) return null;
        lock (_gate) return _endpoints.GetValueOrDefault(connectionId);
    }

    public IReadOnlyList<DbxConnectionEndpoint> List()
    {
        lock (_gate) return _endpoints.Values.ToArray();
    }

    public DbxConnectionEndpoint Require(string? connectionId) =>
        Find(connectionId)
        ?? throw RpcError.Plugin(ErrorKinds.ConnectionInactive,
            "This connection is not active. Open it through the MySQL Debugger workbench after connecting it in DBX.");
}

public static class ErrorKinds
{
    public const string ConnectionInactive = "CONNECTION_INACTIVE";
    public const string NotFound = "NOT_FOUND";
    public const string InvalidInput = "INVALID_INPUT";
    public const string Mysql = "MYSQL_ERROR";
    public const string EngineMissing = "ENGINE_MISSING";
    public const string Unsupported = "UNSUPPORTED";
    public const string NotPaused = "NOT_PAUSED";
    public const string SessionActive = "SESSION_ACTIVE";
    /// <summary>A request named a session that is not known: one that is over is still known, one the sidecar forgot is not.</summary>
    public const string SessionNotFound = "SESSION_NOT_FOUND";
    public const string InstrumentationFailed = "INSTRUMENTATION_FAILED";
    /// <summary>The routine cannot be instrumented, because of its syntax or of a reserved name it uses.</summary>
    public const string UnsupportedRoutine = "UNSUPPORTED_ROUTINE";
    /// <summary>The account may list the routine, but the server does not show its definition to it.</summary>
    public const string RoutineHidden = "ROUTINE_HIDDEN";
    public const string Internal = "INTERNAL_ERROR";
}
