using System.Text.Json.Nodes;

namespace DbxMySqlDebugger.Protocol;

/// <summary>
/// Renders the structure of a JSON value (paths and types, never values) so that host
/// payloads can be diagnosed in the log without leaking credentials or user data.
/// </summary>
public static class JsonShape
{
    private const int MaxDepth = 4;

    public static string Describe(JsonNode? node)
    {
        var text = new StringWriter();
        Write(text, node, "$", 0);
        return text.ToString().TrimEnd();
    }

    private static void Write(TextWriter output, JsonNode? node, string path, int depth)
    {
        switch (node)
        {
            case null:
                output.Write($"{path}=null ");
                break;
            case JsonObject obj:
                output.Write($"{path}=object ");
                if (depth >= MaxDepth) break;
                foreach (var (key, value) in obj)
                    Write(output, value, $"{path}.{key}", depth + 1);
                break;
            case JsonArray array:
                output.Write($"{path}=array ");
                if (depth >= MaxDepth || array.Count == 0) break;
                Write(output, array[0], $"{path}[0]", depth + 1);
                break;
            default:
                output.Write($"{path}={node.GetValueKind().ToString().ToLowerInvariant()} ");
                break;
        }
    }
}
