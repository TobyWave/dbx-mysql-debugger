using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using DbxMySqlDebugger.MySql;
using DbxMySqlDebugger.Sql;

namespace DbxMySqlDebugger.Engine;

/// <summary>A routine of the session as the UI needs it: what it takes, where its statements are, and its source.</summary>
/// <param name="Source">
/// The routine as the user wrote it. While the session runs the server has the
/// instrumented form, so this is the only place the UI can get the original from: its
/// lines are the ones the statements are on.
/// </param>
public sealed record UnitInfo(
    int Id, string Type, string Database, string Name,
    IReadOnlyList<ParameterSpec> Parameters, IReadOnlyList<StatementMap> Statements, string Source,
    bool IsDirectScript = false);

/// <summary>A parameter of a routine of the session.</summary>
/// <param name="Direction"><c>in</c>, <c>out</c> or <c>inout</c>.</param>
public sealed record ParameterSpec(string Name, string Type, string Direction);

/// <summary>
/// A breakpoint as the session holds it. <paramref name="Line"/> is the line the statement
/// starts on, or null when the routine has no such statement.
/// </summary>
public sealed record BreakpointInfo(
    int Unit, int StatementId, int? Line, bool Enabled = true, string? Condition = null, int? HitCount = null, int CurrentHits = 0, string? LogMessage = null);

/// <summary>
/// A routine the debugged one runs that the session could not instrument. Stepping into
/// it runs it to its end; <paramref name="Reason"/> is one of <see cref="SkipReasons"/>,
/// and <paramref name="Message"/> says why it could not.
/// </summary>
public sealed record SkippedInfo(string Type, string Database, string Name, string Message, string Reason);

/// <summary>A frame of the call stack while execution is stopped.</summary>
public sealed record FrameInfo(
    int Depth, int Unit, string Type, string Database, string Name, int StatementId, int? Line, int? EndLine,
    bool IsError, int? ErrorCode, string? SqlState, string? Message, IReadOnlyList<VariableInfo>? Variables = null);

/// <summary>A variable of the stopped frame. <paramref name="Value"/> is cut, and flagged, when it is very long.</summary>
public sealed record VariableInfo(string Name, string Type, string? Value, bool Truncated);

/// <summary>Details of a data breakpoint (watchpoint) that caused the pause.</summary>
public sealed record WatchpointHitInfo(string Name, string? OldValue, string? NewValue);

/// <summary>One trace log entry produced by a Logpoint or Watchpoint during the session.</summary>
public sealed record TraceLogInfo(long Seq, string Timestamp, int Unit, string Routine, int? Line, string Kind, string Message);

/// <summary>Where execution stopped: the stack, and the variables of its innermost frame.</summary>
public sealed record PauseInfo(
    IReadOnlyList<FrameInfo> Stack, IReadOnlyList<VariableInfo> Variables, long? StepElapsedMs = null,
    WatchpointHitInfo? WatchpointHit = null);

/// <summary>
/// A result set the debugged routine produced. Every cell is text, as MySQL shows it, so
/// no number loses digits on the way to the UI.
/// </summary>
public sealed record TableInfo(IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<string?>> Rows, bool Truncated);

/// <summary>An output parameter of the debugged routine, as text.</summary>
public sealed record NameValue(string Name, string? Value);

/// <summary>How the session ended and what it produced.</summary>
/// <param name="Outcome"><c>finished</c>, <c>failed</c>, <c>stopped</c> or <c>notStarted</c>.</param>
/// <param name="Reason">
/// When the end was neither the routine's own course nor a stop the user asked for: a word
/// for the same in the UI's language, such as <c>pauseTimeout</c> or <c>connectionClosed</c>.
/// </param>
/// <param name="ErrorKind">
/// For <c>notStarted</c>, the kind of failure: the word the sidecar puts in front of its
/// error messages. The routine's own error is described by the other fields instead.
/// </param>
public sealed record ResultInfo(
    string Outcome, string? Reason, string? ErrorKind, int? ErrorCode, string? SqlState, string? Message,
    IReadOnlyList<NameValue> Outputs, IReadOnlyList<TableInfo> Results, bool RolledBack = false, long ElapsedMs = 0);

/// <summary>Progress details while starting a session or dynamically instrumenting a callee.</summary>
public sealed record ProgressInfo(string Phase, int Current, int Total, string? Detail);

/// <summary>Accumulated execution timing for one statement in the session.</summary>
public sealed record StatementTimingInfo(int Unit, int StatementId, int? Line, long TotalMs, long LastMs, int Hits);

/// <summary>
/// The session at one moment: everything the UI shows, in one answer. The same shape is
/// the answer of <c>debug/start</c>, <c>debug/state</c> and <c>debug/waitEvent</c>, and the
/// payload of the <c>debug/event</c> notification (without the units, which never change unless
/// on-demand instrumentation adds a callee).
/// A snapshot with a lower <paramref name="Seq"/> than one already seen is older and is
/// dropped by the receiver.
/// </summary>
/// <param name="Status"><c>starting</c>, <c>running</c>, <c>paused</c> or <c>ended</c>.</param>
/// <param name="Pause">Set while execution is stopped.</param>
/// <param name="Result">Set once the session is over.</param>
/// <param name="Units">The routines of the session; only where the UI cannot know them yet.</param>
/// <param name="Skipped">Routines the debugged one runs that are not among the units, and why; with the units and nowhere else.</param>
public sealed record SessionSnapshot(
    string SessionId, long Seq, string Status, IReadOnlyList<BreakpointInfo> Breakpoints,
    PauseInfo? Pause, ResultInfo? Result, IReadOnlyList<UnitInfo>? Units, IReadOnlyList<SkippedInfo>? Skipped = null,
    bool PauseOnCaughtError = true, ProgressInfo? Progress = null, IReadOnlyList<StatementTimingInfo>? Timings = null,
    IReadOnlyList<TableInfo>? LiveResults = null, bool IsAttach = false,
    IReadOnlyList<TraceLogInfo>? TraceLogs = null, IReadOnlyList<string>? Watchpoints = null)
{
    /// <summary>Most characters shown of one variable or output value; longer ones are cut and flagged.</summary>
    private const int MaxValueChars = 16 * 1024;

    /// <summary>Most characters shown of one result cell.</summary>
    private const int MaxCellChars = 2048;

    /// <summary>
    /// Most characters of results in one snapshot, all result sets together. It keeps the
    /// answer within what the protocol carries, however much the routine selects.
    /// </summary>
    private const long MaxResultChars = 2_000_000;

    /// <summary>What the UI shows for a routine of a session.</summary>
    public static UnitInfo Describe(Unit unit) => new(
        unit.Id, unit.ObjectType, unit.Schema, unit.Name,
        unit.Parameters.Select(parameter => new ParameterSpec(
            parameter.Name, parameter.TypeName,
            parameter.IsOutput ? (parameter.IsInputOutput ? "inout" : "out") : "in")).ToArray(),
        unit.Statements,
        unit.OriginalStatement,
        unit.IsDirectScript);

    public static SessionSnapshot Of(DebugSession session, bool includeUnits = false)
    {
        // The number is read first: a change that falls in between makes the snapshot
        // newer than its number, never older, which is the harmless way round.
        var seq = session.Seq;
        var result = session.Result;
        var paused = session.IsPaused;
        var pause = result is null && paused ? session.Pause : null;
        var status = result is not null ? SessionStatus.Ended
            : pause is not null ? SessionStatus.Paused
            : session.Status;

        var units = session.Units.ToDictionary(unit => unit.Id);
        // Lines of a statement the routine no longer has are left out rather than guessed.
        StatementMap? Statement(int unit, int statement) =>
            units.GetValueOrDefault(unit)?.Statements.FirstOrDefault(candidate => candidate.Id == statement);

        static IReadOnlyList<VariableInfo> ToVariableInfos(IReadOnlyList<VariableValue> values) =>
            values.Select(variable =>
            {
                var value = Cut(MySqlText.Of(variable.Value), MaxValueChars, out var truncated);
                return new VariableInfo(variable.Name, variable.TypeName, value, truncated);
            }).ToArray();

        return new SessionSnapshot(
            session.Id,
            seq,
            Name(status),
            session.Breakpoints.Select(breakpoint => new BreakpointInfo(
                breakpoint.Unit, breakpoint.Statement, Statement(breakpoint.Unit, breakpoint.Statement)?.Line,
                breakpoint.Enabled, breakpoint.Condition, breakpoint.HitCount,
                session.GetBreakpointHits(breakpoint.Unit, breakpoint.Statement),
                breakpoint.LogMessage)).ToArray(),
            pause is null ? null : new PauseInfo(
                pause.Stack.Select(frame => new FrameInfo(
                    frame.Depth, frame.Unit.Id, frame.Unit.ObjectType, frame.Unit.Schema, frame.Unit.Name,
                    frame.StatementId,
                    Statement(frame.Unit.Id, frame.StatementId)?.Line,
                    Statement(frame.Unit.Id, frame.StatementId)?.EndLine,
                    frame.IsError, frame.ErrorCode, frame.SqlState, frame.Message,
                    frame.Variables is null ? null : ToVariableInfos(frame.Variables))).ToArray(),
                ToVariableInfos(pause.Variables),
                pause.StepElapsedMs,
                pause.WatchpointHit is { } wpHit ? new WatchpointHitInfo(wpHit.Name, wpHit.OldValue, wpHit.NewValue) : null),
            result is null ? null : new ResultInfo(
                Name(result.Outcome), result.Reason, result.ErrorKind, result.ErrorCode, result.SqlState, result.Message,
                result.Outputs.Select(output => new NameValue(output.Name, Cut(MySqlText.Of(output.Value), MaxValueChars, out _))).ToArray(),
                Tables(result.Results), result.RolledBack, result.ElapsedMs),
            includeUnits ? session.Units.Select(Describe).ToArray() : null,
            includeUnits ? session.Skipped.Select(routine => new SkippedInfo(
                routine.Type, routine.Schema, routine.Name, routine.Message, routine.Reason)).ToArray() : null,
            session.PauseOnCaughtError,
            session.Progress is { } progress ? new ProgressInfo(progress.Phase, progress.Current, progress.Total, progress.Detail) : null,
            session.Timings is { Count: > 0 } timings
                ? timings.Select(t => new StatementTimingInfo(t.Unit, t.StatementId, Statement(t.Unit, t.StatementId)?.Line, t.TotalMs, t.LastMs, t.Hits)).ToArray()
                : null,
            result is null && session.LiveResults is { Count: > 0 } liveResults ? Tables(liveResults) : null,
            session.IsAttachMode,
            session.TraceLogs is { Count: > 0 } logs
                ? logs.Select(l => new TraceLogInfo(l.Seq, l.Timestamp, l.Unit, l.Routine, l.Line, l.Kind, l.Message)).ToArray()
                : null,
            session.Watchpoints is { Count: > 0 } wps ? wps : null);
    }

    private static string Name<T>(T value) where T : struct, Enum
    {
        var text = value.ToString();
        return char.ToLowerInvariant(text[0]) + text[1..];
    }

    private static IReadOnlyList<TableInfo> Tables(IReadOnlyList<ResultTable> tables)
    {
        var budget = MaxResultChars;
        return tables.Select(table =>
        {
            var rows = new List<IReadOnlyList<string?>>();
            var truncated = table.Truncated;
            foreach (var row in table.Rows)
            {
                if (budget <= 0)
                {
                    truncated = true;
                    break;
                }
                var cells = new string?[row.Count];
                for (var index = 0; index < row.Count; index++)
                    cells[index] = Cut(MySqlText.Of(row[index]), MaxCellChars, ref budget, ref truncated);
                rows.Add(cells);
            }
            return new TableInfo(table.Columns, rows, truncated);
        }).ToArray();
    }

    /// <summary>Cuts a text to the shorter of two limits; the caller sees whether that cut it.</summary>
    private static string? Cut(string? text, int limit, out bool truncated)
    {
        truncated = false;
        if (text is null || text.Length <= limit) return text;
        truncated = true;
        return text[..limit];
    }

    /// <summary>
    /// Cuts a cell to its own limit and to what is left of the results in the snapshot,
    /// which the cell's length is taken off.
    /// </summary>
    private static string? Cut(string? text, int limit, ref long budget, ref bool truncated)
    {
        if (text is null) return null;
        var length = (int)Math.Min(Math.Min(text.Length, limit), Math.Max(budget, 0));
        budget -= length;
        if (length == text.Length) return text;
        truncated = true;
        return text[..length];
    }

    public JsonNode ToJson() => JsonSerializer.SerializeToNode(this, SnapshotJson.Default.SessionSnapshot)!;

    public static JsonNode ToJson(UnitInfo unit) => JsonSerializer.SerializeToNode(unit, SnapshotJson.Default.UnitInfo)!;
}

/// <summary>
/// The JSON of snapshots, generated at build time rather than through reflection: the
/// sidecar is published trimmed, which leaves no reflection the serializer could use.
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SessionSnapshot))]
[JsonSerializable(typeof(UnitInfo))]
internal sealed partial class SnapshotJson : JsonSerializerContext
{
}
