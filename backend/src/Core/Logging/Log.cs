using System.Globalization;
using System.Text;

namespace DbxMySqlDebugger.Logging;

/// <summary>
/// Diagnostics sink. Lines go to stderr (the host ignores it) and to a daily file under
/// the plugin data directory. Never write credentials here.
/// </summary>
public sealed class Log : IDisposable
{
    private const string DataDirVariable = "DBX_PLUGIN_DATA_DIR";
    private const string VerboseVariable = "DBX_MYSQL_DEBUGGER_VERBOSE";

    private readonly object _gate = new();
    private readonly StreamWriter? _file;
    private readonly bool _verbose = Environment.GetEnvironmentVariable(VerboseVariable) == "1";

    private Log(StreamWriter? file) => _file = file;

    public static string? DataDir => Environment.GetEnvironmentVariable(DataDirVariable);

    public static Log Open()
    {
        try
        {
            var root = DataDir is { Length: > 0 } dir
                ? Path.Combine(dir, "logs")
                : Path.Combine(Path.GetTempPath(), "dbx-mysql-debugger", "logs");
            Directory.CreateDirectory(root);
            var file = new StreamWriter(
                new FileStream(Path.Combine(root, $"sidecar-{DateTime.Now:yyyyMMdd}.log"),
                    FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
                new UTF8Encoding(false)) { AutoFlush = true };
            return new Log(file);
        }
        catch
        {
            return new Log(null);
        }
    }

    public void Info(string message) => Write("INFO", message, null);

    public void Warn(string message) => Write("WARN", message, null);

    public void Error(string message, Exception? error = null) => Write("ERROR", message, error);

    public void Debug(string message)
    {
        if (_verbose) Write("DEBUG", message, null);
    }

    private void Write(string level, string message, Exception? error)
    {
        var line = new StringBuilder()
            .Append(DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture))
            .Append(' ').Append(level).Append(' ').Append(message);
        if (error is not null) line.Append(" | ").Append(error);
        var text = line.AppendLine().ToString();
        lock (_gate)
        {
            Console.Error.Write(text);
            _file?.Write(text);
        }
    }

    public void Dispose() => _file?.Dispose();
}
