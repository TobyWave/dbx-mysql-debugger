using DbxMySqlDebugger.Sql;

namespace DbxMySqlDebugger.Engine;

/// <summary>Which statements are stop points after a resume.</summary>
public enum StepMode
{
    /// <summary>Only enabled breakpoints.</summary>
    Continue = 0,

    /// <summary>The next statement executed, in any frame.</summary>
    Into = 1,

    /// <summary>The next statement of this frame or of a frame above it.</summary>
    Over = 2,

    /// <summary>The next statement after the current routine has returned.</summary>
    Out = 3,

    /// <summary>A particular statement of a particular routine.</summary>
    RunTo = 4,

    /// <summary>Moves the execution pointer to a target statement without running intervening lines (direct SQL script mode).</summary>
    SetNext = 5,
}

/// <summary>What to do after execution stopped.</summary>
/// <param name="Mode">Which statements are stop points.</param>
/// <param name="Unit">The target routine of <see cref="StepMode.RunTo"/>.</param>
/// <param name="Statement">The target statement of <see cref="StepMode.RunTo"/>.</param>
public sealed record StepRequest(StepMode Mode, int Unit = 0, int Statement = 0)
{
    public static StepRequest Continue { get; } = new(StepMode.Continue);
    public static StepRequest Into { get; } = new(StepMode.Into);
    public static StepRequest Over { get; } = new(StepMode.Over);
    public static StepRequest Out { get; } = new(StepMode.Out);

    /// <summary>Not a step: end the session instead of resuming.</summary>
    public static StepRequest Stop { get; } = new((StepMode)(-1));

    /// <summary>Whether this request ends the session rather than resuming it.</summary>
    public bool IsStop => (int)Mode < 0;
}

/// <summary>A table targeted by a DML statement (INSERT / UPDATE / DELETE / REPLACE) that may fire triggers.</summary>
public sealed record DmlTableTarget(string? Schema, string Table, string Event);

/// <summary>One top-level executable statement in a client-side (direct) SQL script debug session.</summary>
public sealed record DirectScriptStatement(int Id, int Line, int EndLine, string Sql);

/// <summary>One routine of the debug session.</summary>
public sealed class Unit
{
    public required int Id { get; init; }
    public required string ObjectType { get; init; }
    public required string Schema { get; init; }
    public required string Name { get; init; }

    /// <summary>
    /// Optional server-side temporary procedure name when <see cref="IsTemporary"/> is true
    /// (for example when debugging a MySQL EVENT via a temporary wrapper procedure while keeping
    /// <see cref="Name"/> and <see cref="ObjectType"/> equal to the real event).
    /// </summary>
    public string? ExecutionName { get; init; }

    /// <summary>Actual procedure/object name created and dropped on the server.</summary>
    public string ActualName => ExecutionName ?? Name;

    /// <summary>Actual DDL object type created and dropped on the server.</summary>
    public string ActualObjectType => IsTemporary ? "PROCEDURE" : ObjectType;

    /// <summary>The routine as the server had it before the session, to put back afterwards.</summary>
    public required string OriginalStatement { get; init; }

    /// <summary>The statement that installs the instrumented routine.</summary>
    public required string InstrumentedStatement { get; init; }

    /// <summary>
    /// The session settings the server recorded for the routine when it was created. A
    /// routine that is created again has to be sent under the same ones, or the server
    /// stores others: the collation of string literals inside the routine follows its
    /// recorded collation_connection.
    /// </summary>
    public required string SqlMode { get; init; }
    public required string CharacterSetClient { get; init; }
    public required string CollationConnection { get; init; }

    public required IReadOnlyList<ParameterInfo> Parameters { get; init; }

    /// <summary>Where each statement of the routine starts in its original source.</summary>
    public required IReadOnlyList<StatementMap> Statements { get; init; }

    /// <summary>For each statement, the variables in scope there and their declared types.</summary>
    public required IReadOnlyDictionary<int, IReadOnlyList<VisibleVariable>> Scope { get; init; }

    /// <summary>
    /// The procedures this one calls with CALL. The lines are those of the whole
    /// statement, as it is shown.
    /// </summary>
    public required IReadOnlyList<RoutineReference> References { get; init; }

    /// <summary>
    /// Exact CALL target per statement id, used for on-demand (lazy) callee instrumentation on Step Into.
    /// </summary>
    public IReadOnlyDictionary<int, RoutineReference> CallTargets { get; init; } = new Dictionary<int, RoutineReference>();

    /// <summary>Candidate user-defined stored function calls per statement id (for Step Into function).</summary>
    public IReadOnlyDictionary<int, IReadOnlyList<RoutineReference>> FunctionCalls { get; init; } =
        new Dictionary<int, IReadOnlyList<RoutineReference>>();

    /// <summary>DML target tables per statement id (for Step Into trigger on INSERT/UPDATE/DELETE/REPLACE).</summary>
    public IReadOnlyDictionary<int, IReadOnlyList<DmlTableTarget>> DmlTargets { get; init; } =
        new Dictionary<int, IReadOnlyList<DmlTableTarget>>();

    /// <summary>True for ephemeral wrapper procedures created to debug standalone SQL scripts or events (dropped on restore).</summary>
    public bool IsTemporary { get; init; }

    /// <summary>True for standalone SQL scripts executed statement-by-statement on the client connection (no CREATE PROCEDURE needed).</summary>
    public bool IsDirectScript { get; init; }

    /// <summary>Ordered executable statements for a <see cref="IsDirectScript"/> unit.</summary>
    public IReadOnlyList<DirectScriptStatement> DirectStatements { get; init; } = [];

    /// <summary>All non-reserved @user_variables referenced in a direct script (for live variable capture).</summary>
    public IReadOnlyList<UserVariableRef> DirectUserVariables { get; init; } = [];

    /// <summary>
    /// True for Stored Functions and Triggers instrumented with zero-table lockless hooks
    /// (avoids MySQL table prelocking deadlocks and Error 1336).
    /// </summary>
    public bool IsLockless { get; init; }

    /// <summary>Ordered variable names written to <c>@__dbx_dbg_fv_0..N</c> at each statement of a lockless unit.</summary>
    public IReadOnlyDictionary<int, IReadOnlyList<string>> LocklessVarNames { get; init; } =
        new Dictionary<int, IReadOnlyList<string>>();

    /// <summary>
    /// Static temporary table column hints extracted from <c>CREATE TEMPORARY TABLE</c> statements in this unit,
    /// used to preview target-private temporary tables on the target connection while paused.
    /// Value may contain <c>LIKE:schema.table</c> when defined via <c>CREATE TEMPORARY TABLE t LIKE base</c>.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> TempTables { get; init; } =
        new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>True when this unit is a BEFORE INSERT / BEFORE UPDATE trigger where NEW.* columns are writable.</summary>
    public bool AllowsNewRowOverride { get; init; }

    public string QualifiedName => $"{Schema}.{Name}";
}

/// <summary>Accumulated active execution time for one statement during the session.</summary>
public sealed record StatementTiming(int Unit, int StatementId, long TotalMs, long LastMs, int Hits);

/// <summary>Live progress reported during startup or on-demand callee instrumentation.</summary>
public sealed record SessionProgress(string Phase, int Current, int Total, string? Detail = null);

/// <summary>A deferred breakpoint specification waiting for a lazily-instrumented routine to join the session.</summary>
public sealed record DeferredBreakpointSpec(int Line, bool Enabled = true, string? Condition = null, int? HitCount = null, string? LogMessage = null);

/// <summary>
/// A procedure the debugged routine calls that the session could not instrument, or
/// read. Stepping into the call runs it to its end, as stepping over would.
/// <paramref name="Reason"/> is one of <see cref="SkipReasons"/>: it says whose doing it
/// is, which the UI says in its own language; <paramref name="Message"/> says it in words.
/// </summary>
public sealed record SkippedRoutine(string Type, string Schema, string Name, string Message, string Reason);

/// <summary>
/// Why a procedure the debugged routine calls is not among the routines of the session.
/// Only <see cref="Unsupported"/> is the debugger's doing; the others would be wrong
/// outside the debugger as well, or are not the routine's to answer for.
/// </summary>
public static class SkipReasons
{
    /// <summary>There is no such procedure on the server. The call fails when it is made, with or without the debugger.</summary>
    public const string Missing = "missing";

    /// <summary>The account may list the routine but the server does not show what it is.</summary>
    public const string Hidden = "hidden";

    /// <summary>
    /// The routine uses a syntax the debugger cannot instrument, or a name it keeps for
    /// itself; or the session already has as many routines as it debugs at once.
    /// </summary>
    public const string Unsupported = "unsupported";

    /// <summary>
    /// On-demand instrumentation timed out waiting for a metadata lock (for example, when
    /// an active transaction already called this procedure earlier in the same session).
    /// </summary>
    public const string Locked = "locked";
}

/// <summary>Options controlling a debug session's behavior.</summary>
public sealed record SessionOptions(
    bool PauseOnCaughtError = true,
    bool RollbackOnFinish = false,
    string InstrumentScope = "all",
    string? PreambleSql = null,
    string? TriggerSql = null,
    bool PauseOnExit = false,
    string ScriptMode = "auto",
    bool AttachMode = false,
    int MaxResultRows = 500)
{
    public static SessionOptions Default { get; } = new();
}

/// <summary>A breakpoint as the session holds it: whether a statement of one of its routines stops execution or emits a logpoint.</summary>
public sealed record SessionBreakpoint(
    int Unit, int Statement, bool Enabled = true, string? Condition = null, int? HitCount = null, string? LogMessage = null);

/// <summary>A single trace log entry emitted by a Logpoint or Watchpoint trigger during a session.</summary>
public sealed record TraceLogEntry(
    long Seq, string Timestamp, int Unit, string Routine, int? Line, string Kind, string Message);

/// <summary>Details when execution paused because a watched variable's value changed.</summary>
public sealed record WatchpointHit(string Name, string? OldValue, string? NewValue);

/// <summary>A frame of the call stack while execution is stopped.</summary>
public sealed record Frame(
    int Depth, Unit Unit, int StatementId, bool IsError, int? ErrorCode, string? SqlState, string? Message,
    IReadOnlyList<VariableValue>? Variables = null);

/// <summary>One variable of a stopped frame. <see cref="Value"/> is the value as MySQL rendered it to bytes.</summary>
public sealed record VariableValue(string Name, string TypeName, byte[]? Value);

/// <summary>Where execution stopped and what is in scope there.</summary>
public sealed record Pause(
    IReadOnlyList<Frame> Stack,
    IReadOnlyList<VariableValue> Variables,
    long? StepElapsedMs = null,
    long? RowCount = null,
    long? FoundRows = null,
    long? LastInsertId = null,
    WatchpointHit? WatchpointHit = null)
{
    /// <summary>The innermost frame, where execution is about to continue.</summary>
    public Frame Top => Stack[0];
}

/// <summary>A result set the debugged routine produced.</summary>
public sealed record ResultTable(IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<object?>> Rows, bool Truncated);

/// <summary>Where a session is in its life.</summary>
public enum SessionStatus
{
    /// <summary>The routine is being started; it does not run yet.</summary>
    Starting,

    /// <summary>Attach mode: routines are instrumented and waiting for an external connection to invoke them.</summary>
    Listening,

    /// <summary>The routine runs, and nothing has stopped it since it was last resumed.</summary>
    Running,

    /// <summary>The routine is stopped at a statement and waits to be resumed.</summary>
    Paused,

    /// <summary>The routine is over and the server is back to how it was.</summary>
    Ended,
}

/// <summary>How a session ended.</summary>
public enum SessionOutcome
{
    /// <summary>The debugged routine ran to its end.</summary>
    Finished,

    /// <summary>The routine raised an error that nothing caught.</summary>
    Failed,

    /// <summary>
    /// The debugger stopped the session before the routine ended. The server rolled back
    /// what the routine had not committed; what it had committed stays.
    /// </summary>
    Stopped,

    /// <summary>The debugger could not get as far as running the routine; nothing of it ran.</summary>
    NotStarted,
}

/// <summary>How a debugged routine ended and what it produced.</summary>
public sealed record SessionResult(
    SessionOutcome Outcome,
    int? ErrorCode,
    string? SqlState,
    string? Message,
    IReadOnlyList<ResultTable> Results,
    IReadOnlyList<(string Name, object? Value)> Outputs)
{
    public static SessionResult Stopped { get; } = new(SessionOutcome.Stopped, null, null, null, [], []);

    /// <summary>
    /// Why it went wrong, as one of the error kinds the sidecar reports (the same word the
    /// UI shows a heading for): set for <see cref="SessionOutcome.NotStarted"/>, and null
    /// when the session did not fail.
    /// </summary>
    public string? ErrorKind { get; init; }

    /// <summary>
    /// When the end was not the routine's own doing and not the user's: one of
    /// <see cref="SessionReasons"/>. The UI says it in its own language; <see cref="Message"/>
    /// says it in words.
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>True when the session ran inside a rollback sandbox transaction and rolled back on finish.</summary>
    public bool RolledBack { get; init; }

    /// <summary>Total wall-clock execution time of the routine call in milliseconds (including pauses).</summary>
    public long ElapsedMs { get; init; }

    public bool Finished => Outcome == SessionOutcome.Finished;
}

/// <summary>
/// The ends a session has that are neither the routine's own course nor a stop the user
/// asked for: a word the UI shows in its own language, with the same in words for the message.
/// </summary>
public static class SessionReasons
{
    /// <summary>The host closed the connection the session ran on.</summary>
    public const string ConnectionClosed = "connectionClosed";

    /// <summary>The workbench stopped asking about the session: it was closed, or lost its host.</summary>
    public const string WorkbenchGone = "workbenchGone";

    /// <summary>The host shut the sidecar down.</summary>
    public const string DebuggerShutdown = "debuggerShutdown";

    /// <summary>The routine waited at its stop for the debugger longer than the pause allows, and ran on by itself.</summary>
    public const string PauseTimeout = "pauseTimeout";

    /// <summary>What a stop costs, said the same way each time it is not the user who asked for it.</summary>
    private const string StopCosts = "What the routine had not committed was rolled back; what it had committed stays.";

    /// <param name="pauseSeconds">How long a routine waits at a stop; only the pause timeout says it.</param>
    public static string Describe(string reason, int? pauseSeconds = null) => reason switch
    {
        ConnectionClosed => $"The connection was closed, so debugging was stopped. {StopCosts}",
        WorkbenchGone => $"The workbench stopped asking about the session, as when it was closed, so debugging was stopped. {StopCosts}",
        DebuggerShutdown => $"The debugger was shut down, so debugging was stopped. {StopCosts}",
        PauseTimeout => $"The routine waited at its stop for the debugger for {pauseSeconds} seconds and then ran on to its end by itself: nothing was debugged from there on.",
        _ => string.Empty
    };
}
