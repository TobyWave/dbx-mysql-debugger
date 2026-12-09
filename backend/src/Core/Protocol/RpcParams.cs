using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DbxMySqlDebugger.Protocol;

/// <summary>Reads typed values from a request's <c>params</c> object.</summary>
public static class RpcParams
{
    public static string? Text(JsonNode? parameters, params string[] keys)
    {
        if (parameters is not JsonObject obj) return null;
        foreach (var key in keys)
        {
            if (obj.TryGetPropertyValue(key, out var node) && node is JsonValue value)
            {
                switch (value.GetValueKind())
                {
                    case JsonValueKind.String when !string.IsNullOrEmpty(value.GetValue<string>()):
                        return value.GetValue<string>();
                    case JsonValueKind.Number:
                        return value.ToJsonString();
                }
            }
        }
        return null;
    }

    public static int? Int(JsonNode? parameters, string key) =>
        int.TryParse(Text(parameters, key), out var number) ? number : null;

    public static long? Long(JsonNode? parameters, string key) =>
        long.TryParse(Text(parameters, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) ? number : null;

    public static bool Flag(JsonNode? parameters, string key)
    {
        if (parameters is not JsonObject obj) return false;
        if (!obj.TryGetPropertyValue(key, out var node) || node is not JsonValue value) return false;
        return value.GetValueKind() == JsonValueKind.True && value.GetValue<bool>();
    }

    public static JsonArray? Array(JsonNode? parameters, string key) =>
        parameters is JsonObject obj && obj.TryGetPropertyValue(key, out var node) && node is JsonArray array ? array : null;

    public static string RequireText(JsonNode? parameters, string key)
    {
        var value = Text(parameters, key);
        if (string.IsNullOrEmpty(value)) throw RpcError.InvalidParams($"'{key}' is required");
        return value;
    }
}
