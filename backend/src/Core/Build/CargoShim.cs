using System.Text.RegularExpressions;
using DbxMySqlDebugger.Protocol;

namespace DbxMySqlDebugger.Build;

/// <summary>
/// Answers the <c>cargo build</c> call the DBX plugin CLI makes for a declared Rust backend
/// by placing the already published sidecar where cargo would have put its output. No Rust
/// toolchain is involved: <c>scripts/build.ps1</c> publishes this executable as a
/// self-contained single file, copies it to <c>tools/bin/cargo.exe</c> and puts that
/// directory first on PATH, so the stand-in is the sidecar itself.
/// </summary>
public static class CargoShim
{
    private const string VerboseVariable = "DBX_MYSQL_DEBUGGER_VERBOSE";
    private const string TargetDirectoryVariable = "CARGO_TARGET_DIR";
    private const string TargetTripleVariable = "CARGO_BUILD_TARGET";

    private static readonly Regex PackageName = new(@"(?m)^\s*name\s*=\s*""([^""]+)""", RegexOptions.Compiled);

    public static int Run(string[] args, TextWriter error)
    {
        try
        {
            var directory = Environment.CurrentDirectory;
            var targetDirectory = Environment.GetEnvironmentVariable(TargetDirectoryVariable);
            var triple = ArgumentValue(args, "--target") ?? Environment.GetEnvironmentVariable(TargetTripleVariable);
            if (Environment.GetEnvironmentVariable(VerboseVariable) == "1")
            {
                error.WriteLine($"[cargo stand-in] args: {string.Join(" ", args)}");
                error.WriteLine($"[cargo stand-in] cwd: {directory}; {TargetDirectoryVariable}={targetDirectory ?? "<unset>"}; target={triple ?? "<unset>"}");
            }

            // The CLI passes the manifest explicitly and runs from the plugin root, so
            // the backend directory cannot be assumed to be the working directory.
            var manifest = ArgumentValue(args, "--manifest-path") ?? Path.Combine(directory, "Cargo.toml");
            if (!File.Exists(manifest))
            {
                error.WriteLine($"[cargo stand-in] {manifest} not found; run scripts/build.ps1 from the plugin root.");
                return 1;
            }

            var match = PackageName.Match(File.ReadAllText(manifest));
            var binary = match.Success ? match.Groups[1].Value : PluginMeta.Id;
            if (string.IsNullOrWhiteSpace(targetDirectory)) targetDirectory = Path.Combine(directory, "target");

            var published = Environment.GetEnvironmentVariable("DBX_SIDECAR_BINARY");
            if (string.IsNullOrWhiteSpace(published)) published = Environment.ProcessPath;
            if (published is null || !File.Exists(published))
            {
                error.WriteLine("[cargo stand-in] Cannot locate the published sidecar executable.");
                return 1;
            }

            var isWindowsTarget = !string.IsNullOrWhiteSpace(triple)
                ? triple.Contains("windows", StringComparison.OrdinalIgnoreCase)
                : published.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || OperatingSystem.IsWindows();
            var suffix = isWindowsTarget ? ".exe" : string.Empty;

            // Cargo writes to <target-dir>/release without --target and to
            // <target-dir>/<triple>/release with it; provide both so either layout works.
            var outputs = new List<string> { Path.Combine(targetDirectory, "release") };
            if (!string.IsNullOrWhiteSpace(triple))
            {
                outputs.Add(Path.Combine(targetDirectory, triple, "release"));
                outputs.Add(Path.Combine(targetDirectory, triple.TrimEnd('-'), "release"));
            }

            foreach (var output in outputs)
            {
                Directory.CreateDirectory(output);
                var destination = Path.Combine(output, binary + suffix);
                File.Copy(published, destination, overwrite: true);
                if (!OperatingSystem.IsWindows())
                {
                    try
                    {
                        File.SetUnixFileMode(destination,
                            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                            | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                    }
                    catch { }
                }
                if (Environment.GetEnvironmentVariable(VerboseVariable) == "1")
                    error.WriteLine($"[cargo stand-in] copied sidecar to {destination}");
            }

            return 0;
        }
        catch (Exception failure)
        {
            error.WriteLine($"[cargo stand-in] {failure.Message}");
            return 1;
        }
    }

    private static string? ArgumentValue(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        if (index >= 0 && index + 1 < args.Length) return args[index + 1];
        foreach (var argument in args)
        {
            if (argument.StartsWith(name + "=", StringComparison.Ordinal)) return argument[(name.Length + 1)..];
        }
        return null;
    }
}
