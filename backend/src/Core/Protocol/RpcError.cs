using System.Text.Json.Nodes;

namespace DbxMySqlDebugger.Protocol;

/// <summary>
/// A failure that is reported to the host as a JSON-RPC error object. The UI only sees
/// the message reliably, so the <see cref="Kind"/> is also baked into the message text.
/// </summary>
public sealed class RpcError : Exception
{
    public const int KindInvalidParams = -32602;
    public const int KindMethodNotFound = -32601;
    public const int KindInternal = -32603;
    public const int KindPlugin = -32000;

    public int Code { get; }
    public string Kind { get; }

    /// <summary>The message without the kind in front of it.</summary>
    public string Detail { get; }

    public JsonNode? Details { get; }

    public RpcError(int code, string kind, string message, JsonNode? details = null)
        : base($"{kind}: {message}")
    {
        Code = code;
        Kind = kind;
        Detail = message;
        Details = details;
    }

    public static RpcError InvalidParams(string message) => new(KindInvalidParams, "INVALID_PARAMS", message);

    public static RpcError MethodNotFound(string method) => new(KindMethodNotFound, "METHOD_NOT_FOUND", $"Method not found: {method}");

    public static RpcError Plugin(string kind, string message, JsonNode? data = null) => new(KindPlugin, kind, message, data);

    public static RpcError Internal(string message) => new(KindInternal, "INTERNAL_ERROR", message);
}
