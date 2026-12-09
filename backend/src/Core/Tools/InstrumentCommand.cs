using System.Text;
using DbxMySqlDebugger.Sql;

namespace DbxMySqlDebugger.Tools;

/// <summary>
/// Command line access to the instrumentation, for experiments and for generating test
/// material: reads a CREATE PROCEDURE/FUNCTION statement from stdin and writes the
/// instrumented routine to stdout. Run with <c>dbx-mysql-debugger.exe instrument
/// [--engine schema] [--unit n] [--sql-mode modes]</c>.
/// </summary>
public static class InstrumentCommand
{
    public static async Task<int> RunAsync(string[] args, TextWriter error)
    {
        var engineSchema = "dbx_mysql_debug";
        var unit = 1;
        var sqlMode = "";
        for (var index = 0; index < args.Length; index++)
        {
            if (args[index] == "--engine" && index + 1 < args.Length) engineSchema = args[++index];
            else if (args[index] == "--sql-mode" && index + 1 < args.Length) sqlMode = args[++index];
            else if (args[index] == "--unit" && index + 1 < args.Length && int.TryParse(args[index + 1], out var parsed))
            {
                unit = parsed;
                index++;
            }
            else
            {
                await error.WriteLineAsync($"Unknown argument: {args[index]}");
                return 2;
            }
        }

        using var input = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        var createStatement = (await input.ReadToEndAsync()).Trim();
        if (createStatement.Length == 0)
        {
            await error.WriteLineAsync("Expected a CREATE PROCEDURE or CREATE FUNCTION statement on stdin.");
            return 2;
        }

        try
        {
            var instrumented = RoutineInstrumentation.Instrument(createStatement, unit, engineSchema, sqlMode);
            using var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
            await stdout.WriteLineAsync(instrumented.CreateStatement);
            // The statement map goes to stderr so that stdout holds nothing but SQL.
            await error.WriteLineAsync(string.Join(", ", instrumented.Statements.Select(statement => $"{statement.Id}->{statement.Line}")));
            return 0;
        }
        catch (SqlParseException failure)
        {
            await error.WriteLineAsync($"Cannot instrument this routine: {failure.Message}");
            return 1;
        }
    }
}
