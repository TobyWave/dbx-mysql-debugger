using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DbxMySqlDebugger.Logging;

namespace DbxMySqlDebugger.Protocol;

/// <summary>A request or notification received from the host.</summary>
public sealed record RpcRequest(JsonNode? Id, string Method, JsonNode? Parameters)
{
    public bool IsNotification => Id is null;
}

/// <summary>
/// JSON-RPC 2.0 over JSON Lines on stdin/stdout, the transport DBX uses for plugin
/// sidecars. Requests are answered concurrently, so responses may overtake each other;
/// only <c>plugin/initialize</c> is answered before anything else is dispatched.
/// </summary>
public sealed class JsonRpcServer : IDisposable
{
    public delegate Task<JsonNode?> Handler(RpcRequest request, CancellationToken cancellation);

    /// <summary>Same ceiling the DBX host applies to a single protocol message.</summary>
    private const int MaxMessageBytes = 8 * 1024 * 1024;

    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly Regex ValidName = new(@"\A[A-Za-z0-9][A-Za-z0-9._:/-]{0,255}\z", RegexOptions.Compiled);

    private readonly Stream _input;
    private readonly Stream _output;
    private readonly Log _log;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _shutdown = new();
    private int _running;

    /// <summary>A notification (no id) sent by the host.</summary>
    public event Action<string, JsonNode?>? NotificationReceived;

    public JsonRpcServer(Stream input, Stream output, Log log)
    {
        _input = input;
        _output = output;
        _log = log;
    }

    /// <param name="shutdown">
    /// Run once stdin is closed, before the handlers: what the plugin owns beyond single
    /// requests, its debug sessions, is ended there while there is still time for it.
    /// </param>
    public async Task ServeAsync(Handler handler, Func<CancellationToken, Task>? shutdown = null)
    {
        using var reader = new StreamReader(_input, new UTF8Encoding(false), false, 64 * 1024);
        while (true)
        {
            string? line;
            try
            {
                line = await reader.ReadLineAsync(_shutdown.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;
            await DispatchAsync(line, handler);
        }

        // stdin is closed: the host is shutting the sidecar down. Cancel anything still
        // pending, let the plugin end what it owns, and give handlers a moment to unwind.
        _shutdown.Cancel();
        if (shutdown is not null)
        {
            try
            {
                await shutdown(_shutdown.Token);
            }
            catch (Exception unexpected)
            {
                _log.Error("The plugin could not end what it owns while shutting down", unexpected);
            }
        }
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (Volatile.Read(ref _running) > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(20);
    }

    /// <summary>Sends a notification to the host; DBX forwards it to the plugin UI.</summary>
    public async Task EmitAsync(string method, JsonNode? parameters)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("method", method);
            writer.WritePropertyName("params");
            WriteValue(writer, parameters);
            writer.WriteEndObject();
        }
        if (buffer.WrittenCount > MaxMessageBytes)
        {
            // The host would drop the message; saying so here is all that can be done.
            _log.Warn($"Dropped the {method} notification: {buffer.WrittenCount} bytes exceed the {MaxMessageBytes} byte protocol limit");
            return;
        }
        await WriteAsync(buffer.WrittenMemory);
    }

    private async Task DispatchAsync(string line, Handler handler)
    {
        JsonNode? message;
        try
        {
            message = JsonNode.Parse(line);
        }
        catch (JsonException error)
        {
            _log.Warn($"Dropped a malformed message: {error.Message}");
            return;
        }

        if (message is not JsonObject obj
            || obj["jsonrpc"] is not JsonValue version || version.GetValueKind() != JsonValueKind.String
            || version.GetValue<string>() != "2.0"
            || obj["method"] is not JsonValue methodValue || methodValue.GetValueKind() != JsonValueKind.String)
        {
            _log.Warn("Dropped a message that is not a JSON-RPC 2.0 call");
            return;
        }

        var method = methodValue.GetValue<string>();
        if (!ValidName.IsMatch(method))
        {
            _log.Warn("Dropped a message with an invalid method name");
            return;
        }

        var id = obj.TryGetPropertyValue("id", out var idNode) ? idNode : null;
        var parameters = obj.TryGetPropertyValue("params", out var parameterNode) ? parameterNode : null;
        var request = new RpcRequest(id, method, parameters);
        if (request.IsNotification)
        {
            NotificationReceived?.Invoke(method, parameters);
            return;
        }

        if (method == "plugin/initialize")
        {
            // Answered before the next message is read, as the reference SDKs do.
            await AnswerAsync(request, (_, _) => Task.FromResult<JsonNode?>(PluginMeta.InitializeResult()));
            return;
        }

        Run(() => AnswerAsync(request, handler));
    }

    private async Task AnswerAsync(RpcRequest request, Handler handler)
    {
        JsonNode? result = null;
        RpcError? error = null;
        try
        {
            result = await handler(request, _shutdown.Token);
        }
        catch (RpcError rpcError)
        {
            error = rpcError;
            _log.Debug($"{request.Method} failed: {rpcError.Message}");
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
            return;
        }
        catch (Exception unexpected)
        {
            error = RpcError.Internal(unexpected.Message);
            _log.Error($"{request.Method} crashed", unexpected);
        }

        await WriteResponseAsync(request.Id, result, error);
    }

    private Task WriteResponseAsync(JsonNode? id, JsonNode? result, RpcError? error)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WritePropertyName("id");
            WriteValue(writer, id);
            if (error is null)
            {
                writer.WritePropertyName("result");
                WriteValue(writer, result);
            }
            else
            {
                writer.WritePropertyName("error");
                writer.WriteStartObject();
                writer.WriteNumber("code", error.Code);
                writer.WriteString("message", error.Message);
                if (error.Details is not null)
                {
                    writer.WritePropertyName("data");
                    error.Details.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
            writer.WriteEndObject();
        }

        if (buffer.WrittenCount > MaxMessageBytes)
        {
            return WriteResponseAsync(id, null, RpcError.Internal($"Response of {buffer.WrittenCount} bytes exceeds the {MaxMessageBytes} byte protocol limit"));
        }

        return WriteAsync(buffer.WrittenMemory);
    }

    private async Task WriteAsync(ReadOnlyMemory<byte> frame)
    {
        await _writeGate.WaitAsync();
        try
        {
            await _output.WriteAsync(frame);
            await _output.WriteAsync("\n"u8.ToArray());
            await _output.FlushAsync();
        }
        catch (IOException error)
        {
            _log.Warn($"Cannot write to the host: {error.Message}");
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private static void WriteValue(Utf8JsonWriter writer, JsonNode? node)
    {
        if (node is null) writer.WriteNullValue();
        else node.WriteTo(writer);
    }

    private void Run(Func<Task> action)
    {
        Interlocked.Increment(ref _running);
        _ = Task.Run(async () =>
        {
            try
            {
                await action();
            }
            catch (Exception unexpected)
            {
                _log.Error("Unhandled failure in a protocol task", unexpected);
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        });
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        _writeGate.Dispose();
        _shutdown.Dispose();
    }
}
