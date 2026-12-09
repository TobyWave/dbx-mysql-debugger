using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DbxMySqlDebugger.Connections;
using DbxMySqlDebugger.Logging;
using DbxMySqlDebugger.Metadata;
using DbxMySqlDebugger.MySql;
using DbxMySqlDebugger.Protocol;
using DbxMySqlDebugger.Sql;
using MySqlConnector;

namespace DbxMySqlDebugger.Engine;

/// <summary>
/// A debug session. It owns three connections: the <em>target</em>, which runs the
/// instrumented routine; the <em>control</em>, which reads where execution stopped and
/// says how to continue; and an <em>admin</em> connection for the few writes that have to
/// happen while the control connection is busy waiting. Target and control hand control
/// to each other with a pair of named locks: the connection that may run holds one of
/// them and gives up control by swapping to the other, which the other connection holds
/// meanwhile.
/// </summary>
public sealed class DebugSession : IAsyncDisposable
{
    /// <summary>How long the control connection waits for the target before it looks again.</summary>
    private const int WaitSeconds = 5;

    /// <summary>Default rows kept per result set of the debugged routine.</summary>
    private const int DefaultMaxResultRows = 500;
    private int EffectiveMaxResultRows => Math.Clamp(_options.MaxResultRows, 50, 5000);

    /// <summary>Maximum routines a single session will instrument (including on-demand callees).</summary>
    private const int MaxUnits = 64;

    /// <summary>Identifies the session on the server; also part of the lock names.</summary>
    public string Id { get; }

    /// <summary>Live intermediate result sets streamed while the session is still running or paused.</summary>
    public IReadOnlyList<ResultTable> LiveResults
    {
        get
        {
            lock (_gate) return _liveTables.ToArray();
        }
    }

    /// <summary>True when this session listens for an external MySQL client call instead of invoking the routine itself.</summary>
    public bool IsAttachMode => _options.AttachMode;

    public IReadOnlyList<Unit> Units
    {
        get
        {
            lock (_gate) return _units.ToArray();
        }
    }

    /// <summary>
    /// Routines the debugged one runs that the session could not instrument. Stepping into
    /// them runs them to their end; the UI is told of them with the session.
    /// </summary>
    public IReadOnlyList<SkippedRoutine> Skipped
    {
        get
        {
            lock (_gate) return _skipped.ToArray();
        }
    }

    /// <summary>Live progress while starting or dynamically loading a callee, or null when idle.</summary>
    public SessionProgress? Progress
    {
        get => Volatile.Read(ref _progress);
        private set => Volatile.Write(ref _progress, value);
    }

    /// <summary>Sequence number at which <see cref="Units"/> or <see cref="Skipped"/> last changed dynamically.</summary>
    public long LastUnitsSeq => Volatile.Read(ref _lastUnitsSeq);

    /// <summary>How the routine ended; set once the session is over.</summary>
    public SessionResult? Result
    {
        get => Volatile.Read(ref _result);
        private set => Volatile.Write(ref _result, value);
    }

    /// <summary>Whether execution is stopped and waiting to be resumed.</summary>
    public bool IsPaused => Volatile.Read(ref _resume) is { } resume && !resume.Task.IsCompleted;

    /// <summary>Where the session is in its life.</summary>
    public SessionStatus Status => Result is not null ? SessionStatus.Ended
        : IsPaused ? SessionStatus.Paused
        : Volatile.Read(ref _listening) ? SessionStatus.Listening
        : Volatile.Read(ref _loop) is null ? SessionStatus.Starting
        : SessionStatus.Running;

    /// <summary>Where execution is stopped and what is in scope there; null unless <see cref="IsPaused"/>.</summary>
    public Pause? Pause => IsPaused ? Volatile.Read(ref _pause) : null;

    /// <summary>Completes once the session has ended and the server is back to how it was.</summary>
    public Task Completion => _completion.Task;

    /// <summary>
    /// Counts the changes of the session: every stop, resume and end. Whoever has seen
    /// number n has missed nothing up to n; <see cref="WaitForChangeAsync"/> tells what
    /// came after.
    /// </summary>
    public long Seq => Volatile.Read(ref _seq);

    /// <summary>The breakpoints as they are set, with the line each one is shown on.</summary>
    public IReadOnlyList<SessionBreakpoint> Breakpoints
    {
        get
        {
            lock (_gate)
            {
                return _breakpoints.Values.ToArray();
            }
        }
    }

    /// <summary>Returns how many times a breakpoint has been hit (after condition matching) in this session.</summary>
    public int GetBreakpointHits(int unit, int statement)
    {
        lock (_gate) return _breakpointHits.GetValueOrDefault(Key(unit, statement));
    }

    /// <summary>Accumulated active execution time per statement observed during this session.</summary>
    public IReadOnlyList<StatementTiming> Timings
    {
        get
        {
            lock (_gate)
            {
                return _timings.Values
                    .Select(entry => new StatementTiming(entry.Unit, entry.StatementId, entry.TotalMs, entry.LastMs, entry.Hits))
                    .ToArray();
            }
        }
    }

    /// <summary>Currently active data-breakpoint (watchpoint) variable names.</summary>
    public IReadOnlyList<string> Watchpoints
    {
        get
        {
            lock (_gate) return _watchpoints.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    /// <summary>True when at least one watchpoint is active.</summary>
    public bool HasWatchpoints
    {
        get
        {
            lock (_gate) return _watchpoints.Count > 0;
        }
    }

    /// <summary>Trace log entries emitted by Logpoints and Watchpoints during this session.</summary>
    public IReadOnlyList<TraceLogEntry> TraceLogs
    {
        get
        {
            lock (_gate) return _traceLogs.ToArray();
        }
    }

    /// <summary>Whether caught SQLEXCEPTION errors pause execution.</summary>
    public bool PauseOnCaughtError
    {
        get => Volatile.Read(ref _pauseOnCaughtError);
        private set => Volatile.Write(ref _pauseOnCaughtError, value);
    }

    private readonly DbxConnectionEndpoint _endpoint;
    private readonly Log _log;
    private readonly SessionOptions _options;
    private readonly List<Unit> _units = [];
    private readonly List<SkippedRoutine> _skipped = [];
    private readonly Dictionary<RoutineIdentity, IReadOnlyList<DeferredBreakpointSpec>> _deferredBreakpoints = [];
    private readonly SortedDictionary<long, SessionBreakpoint> _breakpoints = [];
    private readonly Dictionary<long, int> _breakpointHits = [];
    private readonly Dictionary<long, (int Unit, int StatementId, long TotalMs, long LastMs, int Hits)> _timings = [];
    private readonly HashSet<string> _adminLocks = new(StringComparer.Ordinal);
    private readonly List<Unit> _replaced = [];
    private readonly List<ResultTable> _liveTables = [];
    private readonly Dictionary<(int Depth, int UnitId), IReadOnlyList<VariableValue>> _locklessFrameVars = [];
    private readonly HashSet<string> _watchpoints = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(int Depth, int UnitId, string Name), string?> _watchpointValues = [];
    private readonly List<TraceLogEntry> _traceLogs = [];
    private long _traceLogSeq;
    private readonly Dictionary<string, object?> _parameters = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    /// <summary>Serializes what goes over the admin connection: the breakpoints, and ending the target connection.</summary>
    private readonly SemaphoreSlim _adminGate = new(1, 1);
    /// <summary>Serializes control-connection operations between target-side eval and resume handoff.</summary>
    private readonly SemaphoreSlim _controlGate = new(1, 1);
    /// <summary>Serializes dynamic on-demand instrumentation between Step Into and mid-session breakpoint edits.</summary>
    private readonly SemaphoreSlim _onDemandGate = new(1, 1);
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private MySqlConnection? _control;
    private MySqlConnection? _admin;
    private MySqlConnection? _target;
    private MySqlConnection? _eval;
    private readonly SemaphoreSlim _evalGate = new(1, 1);
    /// <summary>The target connection as the server knows it, to end it there; see KillTargetAsync.</summary>
    private int? _targetId;
    private CancellationTokenSource? _stopping;
    private Task? _loop;
    private TaskCompletionSource<Pause?> _next = NewTcs<Pause?>();
    private TaskCompletionSource<StepRequest>? _resume;
    /// <summary>Completed and replaced whenever the session changes; see <see cref="Signal"/>.</summary>
    private TaskCompletionSource _changed = NewTcs();
    private SessionResult? _result;
    private Pause? _pause;
    private SessionProgress? _progress;
    private long _seq;
    private long _lastUnitsSeq;
    private bool _started;
    private bool _steering;
    private bool _listening;
    private bool _stopRequested;
    private int _pauseRequested;
    private int _overrideSeq;
    private int _targetEvalSeq;
    private string _currentTargetLock = string.Empty;
    private long _runSegmentStartTicks;
    private long _currentPauseStartTicks;
    private long _pausedTotalTicks;
    private bool _pauseOnCaughtError;
    private bool _usesInnoDbEngine;
    private bool? _canReadPerfSchema;
    /// <summary>One of <see cref="SessionReasons"/> when the session was stopped from outside the UI that follows it.</summary>
    private string? _stopReason;

    /// <summary>Set by <see cref="StopAsync"/>; read by whoever has to notice it without waiting to be told.</summary>
    private bool StopRequested
    {
        get => Volatile.Read(ref _stopRequested);
        set => Volatile.Write(ref _stopRequested, value);
    }

    private DebugSession(
        DbxConnectionEndpoint endpoint, Log log, IReadOnlyList<SkippedRoutine> skipped, SessionOptions options, string? sessionId = null)
    {
        Id = string.IsNullOrEmpty(sessionId) ? Convert.ToHexString(RandomNumberGenerator.GetBytes(8)) : sessionId;
        _endpoint = endpoint;
        _log = log;
        _skipped.AddRange(skipped);
        _options = options;
        _pauseOnCaughtError = options.PauseOnCaughtError;
    }

    /// <summary>Creates a session. Nothing on the server changes before <see cref="StartAsync"/>.</summary>
    /// <param name="skipped">Routines the debugged one runs that could not be instrumented; see <see cref="Skipped"/>.</param>
    /// <param name="options">Session execution options (error pause, rollback sandbox, preamble SQL).</param>
    /// <param name="sessionId">Optional pre-allocated session id (used by Attach mode so instrumented units embed the same id).</param>
    public static DebugSession Open(
        DbxConnectionEndpoint endpoint, Log log, IReadOnlyList<SkippedRoutine>? skipped = null, SessionOptions? options = null, string? sessionId = null) =>
        new(endpoint, log, skipped ?? [], options ?? SessionOptions.Default, sessionId);

    /// <summary>Allocates a fresh 16-char uppercase hex session id.</summary>
    public static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(8));

    private static TaskCompletionSource<T> NewTcs<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static TaskCompletionSource NewTcs() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private string Engine => SqlIdent.Quote(_endpoint.EngineSchema);
    private string LockA => $"dbxdbg.{Id}.a";
    private string LockB => $"dbxdbg.{Id}.b";
    private string Alive => $"dbxdbg.{Id}.alive";
    private string ClaimLock => $"dbxdbg.{Id}.claim";
    private string LocklessStepLock => $"dbxdbg.{Id}.fn.step";
    private string LocklessDepthLock(int depth) => $"dbxdbg.{Id}.fn.d.{depth}";
    private string LocklessOverrideLock => $"dbxdbg.{Id}.fn.ov";
    private string LocklessPauseErrorLock => $"dbxdbg.{Id}.fn.pe";
    private string LocklessBpLock(int unit, int stmt) => $"dbxdbg.{Id}.bp.{unit}.{stmt}";
    private int _currentLocklessDepth;
    private bool _hasLocklessOverride;
    private bool _isDirectScriptSession;
    private readonly SemaphoreSlim _directTargetGate = new(1, 1);
    private bool IsEntryLockless
    {
        get
        {
            lock (_gate) return _units.FirstOrDefault(u => u.Id == 1)?.IsLockless == true;
        }
    }
    private bool HasLocklessUnits
    {
        get
        {
            lock (_gate) return _units.Any(u => u.IsLockless);
        }
    }

    // ------------------------------------------------------------ setup

    public void AddUnit(Unit unit)
    {
        lock (_gate) _units.Add(unit);
    }

    /// <summary>
    /// Registers breakpoints for a routine that is not yet instrumented in this session.
    /// If the routine is dynamically instrumented later (on Step Into), these breakpoints
    /// are attached automatically.
    /// </summary>
    public void SetDeferredBreakpoints(RoutineIdentity identity, IReadOnlyList<DeferredBreakpointSpec> breakpoints)
    {
        lock (_gate)
        {
            if (breakpoints.Count == 0) _deferredBreakpoints.Remove(identity);
            else _deferredBreakpoints[identity] = breakpoints;
        }
    }

    /// <summary>
    /// Updates breakpoints for a routine identified by schema/name/type, dynamically instrumenting it
    /// when the session supports on-demand loading and execution is paused.
    /// </summary>
    public async Task SetBreakpointsForRoutineAsync(
        string schema, string name, string type, IReadOnlyList<DeferredBreakpointSpec> specs, CancellationToken token)
    {
        var identity = new RoutineIdentity(type, schema, name);
        Unit? unit;
        lock (_gate)
        {
            unit = _units.FirstOrDefault(u =>
                u.ObjectType.Equals(type, StringComparison.OrdinalIgnoreCase)
                && u.Schema.Equals(schema, StringComparison.OrdinalIgnoreCase)
                && u.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        }

        if (unit is null)
        {
            SetDeferredBreakpoints(identity, specs);
            var hasEnabled = specs.Any(bp => bp.Enabled);
            var isLocklessType = type.Equals("FUNCTION", StringComparison.OrdinalIgnoreCase)
                || type.Equals("TRIGGER", StringComparison.OrdinalIgnoreCase);
            var canLazy = _options.InstrumentScope is "lazy" or "breakpoints"
                || (isLocklessType && _options.InstrumentScope == "all");
            if (hasEnabled && canLazy && (type.Equals("PROCEDURE", StringComparison.OrdinalIgnoreCase) || isLocklessType)
                && IsPaused && _admin is { } admin)
            {
                await _adminGate.WaitAsync(token);
                try
                {
                    unit = await EnsureRoutineInstrumentedAsync(type.ToUpperInvariant(), schema, name, admin, token);
                }
                finally
                {
                    _adminGate.Release();
                }
            }
            if (unit is null) return;
        }

        var mapped = MapDeferredBreakpoints(unit, specs);
        await SetBreakpointsAsync(unit.Id, mapped, token);
    }

    private static List<SessionBreakpoint> MapDeferredBreakpoints(Unit unit, IReadOnlyList<DeferredBreakpointSpec> specs)
    {
        var byStmt = new Dictionary<int, SessionBreakpoint>();
        foreach (var bp in specs)
        {
            var stmt = unit.Statements.FirstOrDefault(s => s.Line <= bp.Line && bp.Line <= s.EndLine);
            if (stmt is not null && !byStmt.ContainsKey(stmt.Id))
                byStmt[stmt.Id] = new SessionBreakpoint(unit.Id, stmt.Id, bp.Enabled, bp.Condition, bp.HitCount, bp.LogMessage);
        }
        return byStmt.Values.ToList();
    }

    /// <summary>Marks a statement as a stop point or logpoint, optionally disabled or conditional.</summary>
    public void SetBreakpoint(int unit, int statement, bool enabled = true, string? condition = null, int? hitCount = null, string? logMessage = null)
    {
        var cleanCondition = string.IsNullOrWhiteSpace(condition) ? null : condition.Trim();
        var cleanHits = hitCount is > 0 ? hitCount : null;
        var cleanLog = string.IsNullOrWhiteSpace(logMessage) ? null : logMessage.Trim();
        lock (_gate) _breakpoints[Key(unit, statement)] = new SessionBreakpoint(unit, statement, enabled, cleanCondition, cleanHits, cleanLog);
    }

    /// <summary>Replaces the active data-breakpoint (watchpoint) variable names and seeds baselines from the current pause.</summary>
    public void SetWatchpoints(IEnumerable<string> names)
    {
        lock (_gate)
        {
            _watchpoints.Clear();
            foreach (var raw in names)
            {
                var clean = raw?.Trim();
                if (!string.IsNullOrEmpty(clean))
                    _watchpoints.Add(clean);
            }
            if (_watchpoints.Count == 0)
            {
                _watchpointValues.Clear();
            }
            else if (Pause is { } currentPause)
            {
                SeedWatchpointBaselinesLocked(currentPause);
            }
        }
        Signal();
    }

    private void SeedWatchpointBaselinesLocked(Pause pause)
    {
        var vars = pause.Top.Variables ?? pause.Variables;
        foreach (var v in vars)
        {
            if (_watchpoints.Contains(v.Name))
                _watchpointValues[(pause.Top.Depth, pause.Top.Unit.Id, v.Name.ToLowerInvariant())] = MySqlText.Of(v.Value);
        }
    }

    private void AppendTraceLog(int unitId, string routineName, int? line, string kind, string message)
    {
        var seq = Interlocked.Increment(ref _traceLogSeq);
        var entry = new TraceLogEntry(seq, DateTimeOffset.UtcNow.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture), unitId, routineName, line, kind, message);
        lock (_gate)
        {
            _traceLogs.Add(entry);
            if (_traceLogs.Count > 500)
                _traceLogs.RemoveRange(0, _traceLogs.Count - 500);
        }
    }

    public void RemoveBreakpoint(int unit, int statement)
    {
        lock (_gate) _breakpoints.Remove(Key(unit, statement));
    }

    /// <summary>Enables or disables every breakpoint.</summary>
    public void EnableBreakpoints(bool enabled)
    {
        lock (_gate)
        {
            foreach (var key in _breakpoints.Keys.ToList())
                _breakpoints[key] = _breakpoints[key] with { Enabled = enabled };
        }
    }

    /// <summary>
    /// Replaces the breakpoints of one routine by the statements given, and writes them to
    /// the server when the session is far enough for that; before then they are written
    /// when it starts.
    /// </summary>
    public Task SetBreakpointsAsync(int unit, IReadOnlyCollection<int> statements, CancellationToken token) =>
        SetBreakpointsAsync(unit, statements.Select(statement => new SessionBreakpoint(unit, statement, true)).ToArray(), token);

    /// <summary>Replaces the breakpoints of one routine with full per-breakpoint specs (enabled, condition, hitCount).</summary>
    public async Task SetBreakpointsAsync(int unit, IReadOnlyCollection<SessionBreakpoint> breakpoints, CancellationToken token)
    {
        lock (_gate)
        {
            var nextKeys = new HashSet<long>();
            foreach (var key in _breakpoints.Keys.Where(key => (int)(key / 1_000_000) == unit).ToList())
                _breakpoints.Remove(key);
            foreach (var bp in breakpoints)
            {
                var cleanCondition = string.IsNullOrWhiteSpace(bp.Condition) ? null : bp.Condition.Trim();
                var cleanHits = bp.HitCount is > 0 ? bp.HitCount : null;
                var cleanLog = string.IsNullOrWhiteSpace(bp.LogMessage) ? null : bp.LogMessage.Trim();
                var key = Key(unit, bp.Statement);
                nextKeys.Add(key);
                _breakpoints[key] = new SessionBreakpoint(unit, bp.Statement, bp.Enabled, cleanCondition, cleanHits, cleanLog);
            }
            foreach (var hitKey in _breakpointHits.Keys.Where(key => (int)(key / 1_000_000) == unit && !nextKeys.Contains(key)).ToList())
                _breakpointHits.Remove(hitKey);
        }
        await WriteBreakpointsToAdminAsync(token);
        Signal();
    }

    /// <summary>Updates whether caught SQLEXCEPTION errors pause execution, immediately on a live session.</summary>
    public async Task SetPauseOnCaughtErrorAsync(bool enabled, CancellationToken token)
    {
        PauseOnCaughtError = enabled;
        var admin = _admin;
        if (admin is not null)
        {
            await _adminGate.WaitAsync(token);
            try
            {
                await ExecuteAsync(admin, "UPDATE {E}.dbg_session SET pause_error = ?pe WHERE sid = ?sid", token, ("pe", enabled ? 1 : 0));
                if (HasLocklessUnits)
                {
                    if (enabled) await AcquireAdminLockLockedAsync(admin, LocklessPauseErrorLock, token);
                    else await ReleaseAdminLockLockedAsync(admin, LocklessPauseErrorLock, token);
                }
            }
            finally
            {
                _adminGate.Release();
            }
        }
        Signal();
    }

    /// <summary>Evaluates a read-only SQL expression against the captured variables of <paramref name="depth"/>.</summary>
    public async Task<EvalResult> EvaluateAsync(int depth, string expression, CancellationToken token)
    {
        var pause = Pause ?? throw NotPaused();
        var frame = depth > 0
            ? pause.Stack.FirstOrDefault(candidate => candidate.Depth == depth) ?? pause.Top
            : pause.Top;
        var vars = frame.Variables ?? pause.Variables;
        var useCounters = frame.Depth == pause.Top.Depth;

        // When paused directly between statements of a client-side SQL script, evaluate on _target
        // directly so TEMPORARY TABLEs, @@session.* variables, and all @user_vars are natively visible!
        if (_isDirectScriptSession && frame.Unit.IsDirectScript && _target is { State: ConnectionState.Open } target)
        {
            await _directTargetGate.WaitAsync(token);
            try
            {
                return await ExpressionEvaluator.EvaluateAsync(
                    target,
                    frame.Unit.Schema,
                    vars,
                    expression,
                    token,
                    useCounters ? pause.RowCount : null,
                    useCounters ? pause.FoundRows : null,
                    useCounters ? pause.LastInsertId : null);
            }
            finally
            {
                _directTargetGate.Release();
            }
        }

        var canUseTargetBridge = !_isDirectScriptSession && !frame.Unit.IsLockless
            && _control is { State: ConnectionState.Open } && !string.IsNullOrEmpty(_currentTargetLock);

        // Session system variables (@@sql_mode, @@autocommit, @@group_concat_max_len, etc.) must be
        // evaluated on the target connection itself so they reflect the debugged session's live state.
        if (canUseTargetBridge && ExpressionEvaluator.ReferencesSessionSystemVariable(expression))
        {
            return await EvaluateViaTargetBridgeAsync(
                frame.Unit.Schema,
                vars, expression, token,
                useCounters ? pause.RowCount : null,
                useCounters ? pause.FoundRows : null,
                useCounters ? pause.LastInsertId : null);
        }

        var result = await EvaluateVariablesAsync(
            frame.Unit.Schema,
            vars,
            expression,
            token,
            useCounters ? pause.RowCount : null,
            useCounters ? pause.FoundRows : null,
            useCounters ? pause.LastInsertId : null);

        // Transparently fall back to the target connection when _eval hits Error 1146 (TEMPORARY TABLE).
        if (canUseTargetBridge && result.Error is { Length: > 0 } err
            && (err.Contains("doesn't exist", StringComparison.OrdinalIgnoreCase) || err.Contains("1146", StringComparison.Ordinal)))
        {
            var onTarget = await EvaluateViaTargetBridgeAsync(
                frame.Unit.Schema,
                vars, expression, token,
                useCounters ? pause.RowCount : null,
                useCounters ? pause.FoundRows : null,
                useCounters ? pause.LastInsertId : null);
            if (onTarget.Error is null) return onTarget;
        }
        return result;
    }

    private async Task<EvalResult> EvaluateViaTargetBridgeAsync(
        string schema,
        IReadOnlyList<VariableValue> vars,
        string expression,
        CancellationToken token,
        long? rowCount,
        long? foundRows,
        long? lastInsertId)
    {
        var (sql, buildErr) = ExpressionEvaluator.BuildTargetEvalSql(schema, vars, expression, rowCount, foundRows, lastInsertId);
        if (buildErr is not null || sql is null)
            return new EvalResult(null, true, "", buildErr ?? "Expression cannot be evaluated on target connection.");

        var (ok, isNull, text, error) = await ExecuteOnTargetEvalAsync(sql, token);
        if (!ok) return new EvalResult(null, true, "", error ?? "Target evaluation failed.");
        return new EvalResult(isNull ? null : text, isNull, isNull ? "NULL" : "TARGET");
    }

    /// <summary>
    /// Executes a zero-result-set SQL statement (<c>SELECT ... INTO @__dbx_dbg_ev_val</c>) directly on
    /// the paused target connection inside <c>dbg_park()</c> using <c>mode = 9</c> lock handoff.
    /// </summary>
    private async Task<(bool Ok, bool IsNull, string? Text, string? Error)> ExecuteOnTargetEvalAsync(string evalSql, CancellationToken token)
    {
        if (!IsPaused || _control is not { State: ConnectionState.Open })
            return (false, true, null, "Target connection is not paused.");

        await _controlGate.WaitAsync(token);
        try
        {
            if (!IsPaused || _control is not { State: ConnectionState.Open } || string.IsNullOrEmpty(_currentTargetLock))
                return (false, true, null, "Target connection is not paused.");

            var seq = Interlocked.Increment(ref _targetEvalSeq);
            await ControlAsync(
                "INSERT INTO {E}.dbg_eval_req (sid, seq, sql_text) VALUES (?sid, ?seq, ?sql)",
                token, ("seq", seq), ("sql", evalSql));
            await ControlAsync(
                "UPDATE {E}.dbg_session SET mode = 9 WHERE sid = ?sid",
                token);

            var prevLock = _currentTargetLock;
            var nextLock = prevLock == LockA ? LockB : LockA;
            await ControlAsync($"DO RELEASE_LOCK('{nextLock}')", token);

            var got = Convert.ToInt32(
                await ControlScalarAsync($"SELECT GET_LOCK('{nextLock}', 10)", token),
                CultureInfo.InvariantCulture) == 1;
            if (!got)
                return (false, true, null, "Timed out waiting for target connection to evaluate expression.");

            _currentTargetLock = nextLock;

            await using var read = Command(_control);
            read.CommandText = $"SELECT status, is_null, result_text, error_msg FROM {Engine}.dbg_eval_res WHERE sid = ?sid AND seq = ?seq";
            read.Parameters.AddWithValue("sid", Id);
            read.Parameters.AddWithValue("seq", seq);
            await using var reader = await read.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token))
                return (false, true, null, "Target connection did not return an evaluation result.");

            var status = reader.GetInt32(0);
            var isNull = reader.GetInt32(1) != 0 || reader.IsDBNull(2);
            var text = reader.IsDBNull(2) ? null : reader.GetString(2);
            var errMsg = reader.IsDBNull(3) ? null : reader.GetString(3);
            return status == 1
                ? (true, isNull, text, null)
                : (false, true, null, errMsg ?? "Target evaluation failed.");
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            return (false, true, null, error.Message);
        }
        finally
        {
            _controlGate.Release();
        }
    }

    /// <summary>
    /// Previews rows from a table or view while paused (using READ UNCOMMITTED on <c>_eval</c>, or
    /// directly on <c>_target</c> in direct script mode so even TEMPORARY TABLEs can be inspected).
    /// </summary>
    public async Task<ResultTable> PreviewTableAsync(string schema, string tableName, int limit, CancellationToken token)
    {
        var safeLimit = Math.Clamp(limit, 1, 500);
        var qualified = string.IsNullOrEmpty(schema)
            ? SqlIdent.Quote(tableName)
            : SqlIdent.QuoteQualified(schema, tableName);
        var sql = $"SELECT * FROM {qualified} LIMIT {safeLimit}";

        if (_isDirectScriptSession && IsPaused && Pause?.Top.Unit.IsDirectScript == true && _target is { State: ConnectionState.Open } target)
        {
            await _directTargetGate.WaitAsync(token);
            try
            {
                await using var cmd = new MySqlCommand(sql, target) { CommandTimeout = 10 };
                await using var reader = await cmd.ExecuteReaderAsync(token);
                return await ReadTableAsync(reader, token);
            }
            finally
            {
                _directTargetGate.Release();
            }
        }

        await _evalGate.WaitAsync(token);
        try
        {
            if (_eval is null || _eval.State != ConnectionState.Open)
            {
                await DisposeAsync(_eval);
                _eval = MySqlFactory.Open(_endpoint, schema);
                await _eval.OpenAsync(token);
                await using var iso = Command(_eval);
                iso.CommandText = "SET SESSION TRANSACTION ISOLATION LEVEL READ UNCOMMITTED";
                await iso.ExecuteNonQueryAsync(token);
            }
            try
            {
                await using var cmd = new MySqlCommand(sql, _eval) { CommandTimeout = 10 };
                await using var reader = await cmd.ExecuteReaderAsync(token);
                return await ReadTableAsync(reader, token, safeLimit);
            }
            catch (MySqlException err) when (err.Number == 1146 && IsPaused && !_isDirectScriptSession && Pause?.Top.Unit.IsLockless == false)
            {
                // Table does not exist on _eval: try previewing a session-private TEMPORARY TABLE on _target!
                var tempResult = await TryPreviewTempTableOnTargetAsync(schema, tableName, safeLimit, _eval, token);
                if (tempResult is not null) return tempResult;
                throw;
            }
        }
        finally
        {
            _evalGate.Release();
        }
    }

    private async Task<ResultTable?> TryPreviewTempTableOnTargetAsync(
        string schema, string tableName, int limit, MySqlConnection metaConn, CancellationToken token)
    {
        IReadOnlyList<string>? cols = null;
        foreach (var unit in Units)
        {
            if (unit.TempTables.TryGetValue(tableName, out var found) && found.Count > 0)
            {
                cols = found;
                break;
            }
        }

        if (cols is { Count: 1 } && cols[0].StartsWith("LIKE:", StringComparison.Ordinal))
        {
            var baseRef = cols[0][5..];
            var dot = baseRef.IndexOf('.');
            var baseSchema = dot > 0 ? baseRef[..dot] : schema;
            var baseTable = dot > 0 ? baseRef[(dot + 1)..] : baseRef;
            var resolved = await RoutineCatalog.GetTableColumnsAsync(metaConn, baseSchema, [baseTable], token);
            cols = resolved.TryGetValue(baseTable, out var baseCols) && baseCols.Count > 0 ? baseCols : null;
        }

        var quotedTable = string.IsNullOrEmpty(schema)
            ? SqlIdent.Quote(tableName)
            : SqlIdent.QuoteQualified(schema, tableName);
        if (cols is { Count: > 0 })
        {
            var quotedCols = string.Join(", ", cols.Select(SqlIdent.Quote));
            var jsonCols = string.Join(", ", cols.Select(c => $"CAST({SqlIdent.Quote(c)} AS CHAR)"));
            var probeSql =
                $"SELECT CONCAT('[', IFNULL(GROUP_CONCAT(JSON_ARRAY({jsonCols}) SEPARATOR ','), ''), ']') " +
                $"INTO @__dbx_dbg_ev_val FROM (SELECT {quotedCols} FROM {quotedTable} LIMIT {limit + 1}) `_dbx_tp`";
            var (ok, _, text, _) = await ExecuteOnTargetEvalAsync(probeSql, token);
            if (!ok) return null;

            var rows = new List<IReadOnlyList<object?>>();
            var truncated = false;
            if (!string.IsNullOrWhiteSpace(text))
            {
                try
                {
                    using var doc = JsonDocument.Parse(text);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var rowEl in doc.RootElement.EnumerateArray())
                        {
                            if (rows.Count >= limit)
                            {
                                truncated = true;
                                break;
                            }
                            if (rowEl.ValueKind != JsonValueKind.Array) continue;
                            var cells = new object?[cols.Count];
                            var ci = 0;
                            foreach (var cell in rowEl.EnumerateArray())
                            {
                                if (ci >= cols.Count) break;
                                cells[ci++] = cell.ValueKind == JsonValueKind.Null
                                    ? null
                                    : cell.ValueKind == JsonValueKind.String
                                        ? cell.GetString()
                                        : cell.GetRawText();
                            }
                            rows.Add(cells);
                        }
                    }
                }
                catch (JsonException)
                {
                    return null;
                }
            }
            return new ResultTable(cols, rows, truncated);
        }

        // Unknown column list: verify the temporary table exists by counting its rows on _target.
        var (cntOk, _, cntText, _) = await ExecuteOnTargetEvalAsync(
            $"SELECT CAST(COUNT(*) AS CHAR) INTO @__dbx_dbg_ev_val FROM {quotedTable}", token);
        if (!cntOk) return null;
        return new ResultTable(
            ["temporary_table", "row_count", "hint"],
            [[tableName, cntText ?? "0", $"Columns not declared inline; use Watch: SELECT col FROM {quotedTable} LIMIT 1"]],
            false);
    }

    private async Task<EvalResult> EvaluateVariablesAsync(
        string schema,
        IReadOnlyList<VariableValue> vars,
        string expression,
        CancellationToken token,
        long? rowCount = null,
        long? foundRows = null,
        long? lastInsertId = null)
    {
        await _evalGate.WaitAsync(token);
        try
        {
            if (_eval is null || _eval.State != ConnectionState.Open)
            {
                await DisposeAsync(_eval);
                _eval = MySqlFactory.Open(_endpoint, schema);
                await _eval.OpenAsync(token);
                // READ UNCOMMITTED lets watches and conditional breakpoints see uncommitted rows
                // written inside the debugged routine's transaction or rollback sandbox.
                await using var iso = Command(_eval);
                iso.CommandText = "SET SESSION TRANSACTION ISOLATION LEVEL READ UNCOMMITTED";
                await iso.ExecuteNonQueryAsync(token);
            }
            return await ExpressionEvaluator.EvaluateAsync(_eval, schema, vars, expression, token, rowCount, foundRows, lastInsertId);
        }
        finally
        {
            _evalGate.Release();
        }
    }

    /// <summary>
    /// Modifies a variable in the paused frame. Works in Stored Procedures, SQL Scripts (both direct
    /// and procedure modes), Events, Stored Functions, and Triggers (via always-InnoDB
    /// <c>dbg_lockless_override</c>). Updates the live pause snapshot immediately.
    /// </summary>
    public async Task SetVariableAsync(int depth, string name, string? value, bool isNull, CancellationToken token)
    {
        var pause = Pause ?? throw NotPaused();
        var frame = depth > 0
            ? pause.Stack.FirstOrDefault(candidate => candidate.Depth == depth) ?? pause.Top
            : pause.Top;
        if (frame.Depth != pause.Top.Depth)
            throw RpcError.Plugin(ErrorKinds.InvalidInput, "Only variables in the active (innermost) frame can be modified.");

        var vars = frame.Variables ?? pause.Variables;
        var target = vars.FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw RpcError.Plugin(ErrorKinds.InvalidInput, $"Variable '{name}' is not in scope at the current statement.");

        if (frame.Unit.IsLockless
            && (target.Name.StartsWith("OLD.", StringComparison.OrdinalIgnoreCase)
                || (target.Name.StartsWith("NEW.", StringComparison.OrdinalIgnoreCase) && !frame.Unit.AllowsNewRowOverride)))
        {
            throw RpcError.Plugin(ErrorKinds.InvalidInput, "Trigger OLD.* columns and AFTER-trigger NEW.* columns are read-only in MySQL.");
        }

        if (!isNull && value is not null && !string.IsNullOrEmpty(target.TypeName) && !target.TypeName.StartsWith('@'))
            ValidateVariableText(target.Name, target.TypeName, value);

        if (_isDirectScriptSession && frame.Unit.IsDirectScript && _target is { State: ConnectionState.Open } targetConn)
        {
            // Direct script mode: assign @user_var right on the target connection immediately!
            var varExpr = target.Name.StartsWith('@') ? target.Name : "@" + target.Name;
            var rawIdent = varExpr[1..];
            var quotedUserVar = "@" + SqlIdent.Quote(rawIdent);
            await _directTargetGate.WaitAsync(token);
            try
            {
                await using var cmd = new MySqlCommand($"SET {quotedUserVar} := ?val", targetConn);
                cmd.Parameters.AddWithValue("val", isNull ? (object)DBNull.Value : (value ?? string.Empty));
                await cmd.ExecuteNonQueryAsync(token);
            }
            finally
            {
                _directTargetGate.Release();
            }
        }
        else if (frame.Unit.IsLockless)
        {
            var admin = _admin ?? throw NotPaused();
            var seq = Interlocked.Increment(ref _overrideSeq);
            var locklessDepth = Math.Max(1, Volatile.Read(ref _currentLocklessDepth));
            await _adminGate.WaitAsync(token);
            try
            {
                await ExecuteAsync(admin,
                    "INSERT INTO {E}.dbg_lockless_override (sid, seq, depth, name, is_null, value) VALUES (?sid, ?seq, ?depth, ?name, ?isNull, ?val)",
                    token,
                    ("seq", seq),
                    ("depth", locklessDepth),
                    ("name", target.Name),
                    ("isNull", isNull ? 1 : 0),
                    ("val", isNull ? (object)DBNull.Value : (value ?? string.Empty)));
                _hasLocklessOverride = true;
                await AcquireAdminLockLockedAsync(admin, LocklessOverrideLock, token);
            }
            finally
            {
                _adminGate.Release();
            }
        }
        else
        {
            var admin = _admin ?? throw NotPaused();
            var seq = Interlocked.Increment(ref _overrideSeq);
            await _adminGate.WaitAsync(token);
            try
            {
                await ExecuteAsync(admin,
                    "INSERT INTO {E}.dbg_override (sid, seq, depth, name, is_null, value) VALUES (?sid, ?seq, ?depth, ?name, ?isNull, ?val)",
                    token,
                    ("seq", seq),
                    ("depth", frame.Depth),
                    ("name", target.Name),
                    ("isNull", isNull ? 1 : 0),
                    ("val", isNull ? (object)DBNull.Value : (value ?? string.Empty)));
            }
            finally
            {
                _adminGate.Release();
            }
        }

        // Reflect the updated value in the live pause snapshot immediately.
        var newBytes = isNull ? null : Encoding.UTF8.GetBytes(value ?? string.Empty);
        lock (_gate)
        {
            if (_watchpoints.Contains(target.Name))
                _watchpointValues[(frame.Depth, frame.Unit.Id, target.Name.ToLowerInvariant())] = isNull ? null : (value ?? string.Empty);
        }
        var updatedVars = vars
            .Select(v => string.Equals(v.Name, target.Name, StringComparison.OrdinalIgnoreCase) ? v with { Value = newBytes } : v)
            .ToArray();
        var updatedStack = pause.Stack
            .Select(f => f.Depth == frame.Depth ? f with { Variables = updatedVars } : f)
            .ToArray();
        Volatile.Write(ref _pause, pause with { Stack = updatedStack, Variables = updatedVars });
        Signal();
    }

    private static void ValidateVariableText(string name, string typeName, string text)
    {
        try
        {
            switch (MySqlTypes.Of(typeName))
            {
                case MySqlDbType.Int64:
                    _ = long.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    break;
                case MySqlDbType.UInt64:
                    _ = ulong.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    break;
                case MySqlDbType.Int16:
                    _ = short.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    break;
                case MySqlDbType.Bit:
                    _ = ulong.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);
                    break;
                case MySqlDbType.Decimal:
                    _ = decimal.Parse(text, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture);
                    break;
                case MySqlDbType.Double:
                    _ = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
                    break;
                case MySqlDbType.Date:
                case MySqlDbType.DateTime:
                    _ = DateTime.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces);
                    break;
                case MySqlDbType.Time:
                    _ = TimeSpan.Parse(text, CultureInfo.InvariantCulture);
                    break;
            }
        }
        catch (Exception error) when (error is FormatException or OverflowException)
        {
            throw RpcError.Plugin(ErrorKinds.InvalidInput, $"'{text}' is not a valid {typeName} value for {name}.");
        }
    }

    /// <summary>Sets a parameter of the debugged routine; parameters left unset are NULL.</summary>
    public void SetParameter(string name, object? value)
    {
        lock (_gate) _parameters[name] = value;
    }

    private static long Key(int unit, int statement) => (long)unit * 1_000_000 + statement;

    // ------------------------------------------------------------ run

    /// <summary>
    /// Starts the debugged routine on the target connection. Returns at the first stop,
    /// or with null once the routine has ended.
    /// </summary>
    /// <param name="entry">The routine to run.</param>
    /// <param name="initial">Which statements are stop points from the start.</param>
    public async Task<Pause?> StartAsync(Unit entry, StepRequest initial, CancellationToken cancellation)
    {
        if (_started) throw RpcError.Plugin(ErrorKinds.InvalidInput, "The debug session has already been started.");
        _started = true;
        _stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var token = _stopping.Token;

        if (entry.IsDirectScript)
            return await StartDirectScriptAsync(entry, initial, token);

        try
        {
            // The alive lock is taken before anything is replaced, and held by the control
            // connection for the whole session. Only what a session that is not alive left
            // behind counts as abandoned, so another session never restores this one's
            // routines while it is starting; and when this connection goes away the lock
            // goes with it, which is how an abandoned session is told apart later on.
            _control = MySqlFactory.Open(_endpoint);
            await _control.OpenAsync(token);
            // READ UNCOMMITTED allows _control to see dbg_session / dbg_frame / dbg_variable
            // rows written inside an active InnoDB transaction when running in GTID / InnoDB mode.
            await ControlAsync("SET SESSION TRANSACTION ISOLATION LEVEL READ UNCOMMITTED", token);
            if (!await TakeLockAsync(_control, Alive, token))
                throw RpcError.Plugin(ErrorKinds.SessionActive, "Another debug session is still starting on this server. Try again in a moment.");

            // The hooks and tables the session is written down with have to be there.
            // They are installed here, and brought up to date, because nothing can be
            // debugged without them; the account has to be allowed to create them.
            await EnsureEngineAsync(token);
            _usesInnoDbEngine = await EngineInstaller.IsInnoDbRuntimeAsync(_control, _endpoint.EngineSchema, token);

            // Routines an interrupted session left replaced come first: two sessions never
            // replace the same routine. Reuse the already-open control connection.
            await RoutineReplacer.RecoverPendingAsync(_endpoint, _log, _control, token);

            var initialUnits = Units;
            if (initialUnits.Count > 1)
                ReportProgress("replacing", 0, initialUnits.Count, initialUnits[0].QualifiedName);

            await RoutineReplacer.ReplaceBatchAsync(
                _endpoint,
                initialUnits,
                Id,
                _control,
                onReplaced: unit => { lock (_gate) _replaced.Add(unit); },
                onProgress: initialUnits.Count > 1
                    ? (done, total, unit) => ReportProgress("replacing", done, total, unit.QualifiedName)
                    : null,
                token);

            // Stopped while it was starting. A replacement must not be cut short, so this
            // is the first point at which the request is granted: nothing runs.
            if (StopRequested)
            {
                Progress = null;
                await EndBeforeRunAsync();
                return null;
            }
            if (_options.AttachMode)
                return await RunAttachAsync(entry, initial, token);
            return await RunAsync(entry, initial, token);
        }
        catch (Exception error)
        {
            // Whoever watches the session learns that nothing will run; the caller still
            // gets the cause. Once the loop steers the routine it puts everything back
            // itself, and the two must not restore the same routine at once.
            bool steering;
            lock (_gate) steering = _steering;
            if (!steering)
            {
                await RestoreAsync();
                await CleanupAsync();
                End(NotStarted(error));
            }
            await _completion.Task;
            throw;
        }
    }

    /// <summary>
    /// Installs the engine when the server has none, and replaces an older one by the one
    /// this sidecar brings. An engine that is newer than this sidecar knows is left alone,
    /// and so is an older one while another debug session runs on the server: replacing
    /// the hooks under a routine that calls them could cost that session a stop.
    /// </summary>
    private async Task EnsureEngineAsync(CancellationToken token)
    {
        var status = await EngineInstaller.ReadStatusAsync(_control!, _endpoint.EngineSchema, token);
        var needsInnoDbMigration = status.Installed
            && await EngineInstaller.ShouldUseInnoDbRuntimeAsync(_control!, token)
            && !await EngineInstaller.IsInnoDbRuntimeAsync(_control!, _endpoint.EngineSchema, token);
        if (status.Installed && !IsOlder(status.Version) && !needsInnoDbMigration) return;
        if (status.Installed && await LiveSessionsAsync(token) > 0)
        {
            _log.Warn($"Debug engine {status.Version} in {_endpoint.EngineSchema} is older than {EngineInfo.LatestVersion}, "
                + "but it is left as it is while another debug session runs on this server");
            return;
        }
        // A connection of its own: installing changes the current database of the connection it runs on.
        await using var setup = MySqlFactory.Open(_endpoint);
        await setup.OpenAsync(token);
        try
        {
            await EngineInstaller.InstallAsync(setup, _endpoint.EngineSchema, _log, token);
        }
        catch (MySqlException error)
        {
            // The server's own words, with what they are about: an account that may not
            // create the engine is the usual reason, and it reads as nothing of the kind.
            throw RpcError.Plugin(ErrorKinds.EngineMissing,
                $"The debug engine is not installed in `{_endpoint.EngineSchema}` and could not be installed: {error.Message} "
                + $"The debugging account has to be allowed to create `{_endpoint.EngineSchema}` and its objects.");
        }
    }

    /// <summary>Whether an installed engine version is older than the one this sidecar brings.</summary>
    private static bool IsOlder(string? version) =>
        !Version.TryParse(version, out var installed) || installed < Version.Parse(EngineInfo.LatestVersion);

    /// <summary>
    /// How many debug sessions are alive on the server, this one not counted: its row is
    /// written later than this is asked. A session is alive while its control connection
    /// holds its lock, which ends with that connection, crashed or not.
    /// </summary>
    private async Task<long> LiveSessionsAsync(CancellationToken token) =>
        Convert.ToInt64(await ControlScalarAsync(
            "SELECT COUNT(*) FROM {E}.dbg_session s WHERE IS_USED_LOCK(CONCAT('dbxdbg.', s.sid, '.alive')) IS NOT NULL", token),
            CultureInfo.InvariantCulture);

    /// <summary>
    /// The session as it ends when starting failed. MySQL's own refusals (a missing
    /// privilege, a broken engine) keep their number and sql state; a debugger error keeps
    /// its kind.
    /// </summary>
    private static SessionResult NotStarted(Exception error) => error switch
    {
        RpcError rpc => new SessionResult(SessionOutcome.NotStarted, null, null, rpc.Detail, [], []) { ErrorKind = rpc.Kind },
        MySqlException mysql => new SessionResult(SessionOutcome.NotStarted, mysql.Number, mysql.SqlState, mysql.Message, [], [])
        {
            ErrorKind = ErrorKinds.Mysql
        },
        _ => new SessionResult(SessionOutcome.NotStarted, null, null, error.Message, [], []) { ErrorKind = ErrorKinds.Internal },
    };

    /// <summary>
    /// Ends a session that was stopped before the loop took over. Nothing ran; what was
    /// replaced is put back right here.
    /// </summary>
    private async Task EndBeforeRunAsync()
    {
        _log.Info($"Session {Id}: stopped while starting");
        try
        {
            await RestoreAsync();
            await CleanupAsync();
        }
        catch (Exception error)
        {
            _log.Error($"Session {Id}: could not tidy up on the server", error);
        }
        End(SessionResult.Stopped);
    }

    /// <summary>
    /// Waits until the session changed after sequence number <paramref name="after"/>.
    /// Returns at once when it already has or when the session has ended; otherwise
    /// returns false once <paramref name="timeout"/> passed without a change.
    /// </summary>
    public async Task<bool> WaitForChangeAsync(long after, TimeSpan timeout, CancellationToken token)
    {
        // The signal is taken before the number is compared: a change that falls between
        // the two completes this very signal, so it cannot be missed.
        var changed = Volatile.Read(ref _changed);
        if (Seq > after || Result is not null) return true;
        try
        {
            await changed.Task.WaitAsync(timeout, token);
        }
        catch (TimeoutException)
        {
            return false;
        }
        return true;
    }

    /// <summary>Puts every routine of the session back as it was. Safe to call more than once.</summary>
    private async Task RestoreAsync()
    {
        List<Unit> pending;
        lock (_gate) pending = _replaced.ToList();
        if (pending.Count == 0) return;

        var restored = await RoutineReplacer.RestoreBatchAsync(_endpoint, pending, Id, _control, _log, CancellationToken.None);
        if (restored.Count > 0)
        {
            var ids = restored.Select(u => u.Id).ToHashSet();
            lock (_gate) _replaced.RemoveAll(u => ids.Contains(u.Id));
        }
    }

    private async Task<Pause?> RunAsync(Unit entry, StepRequest initial, CancellationToken token)
    {
        // The control connection already holds the alive lock (see StartAsync); the second
        // lock is the one the target waits for whenever it stops.
        var control = _control!;
        if (!await TakeLockAsync(control, LockB, token))
            throw RpcError.Plugin(ErrorKinds.Internal, "Could not acquire the session locks.");

        // Open admin and target connections in parallel while control writes session rows.
        _admin = MySqlFactory.Open(_endpoint);
        _target = MySqlFactory.Open(_endpoint);
        var openAux = Task.WhenAll(_admin.OpenAsync(token), _target.OpenAsync(token));

        var initialMode = HasWatchpoints ? StepMode.Into : initial.Mode;
        await ControlAsync(
            $"REPLACE INTO {Engine}.dbg_session (sid, state, mode, anchor, unit, stmt, pause_error, park_secs) VALUES (?sid, 1, ?mode, 1, 0, 0, ?pe, ?park)",
            token, ("sid", Id), ("mode", (int)initialMode), ("pe", PauseOnCaughtError ? 1 : 0), ("park", _endpoint.ParkTimeoutSecs));
        await WriteUnitsBatchAsync(control, Units, token);

        await openAux;

        // Written once the admin connection exists: every breakpoint set from now on is
        // written at once, so nothing that was set while the session was starting is lost.
        await _adminGate.WaitAsync(token);
        try
        {
            await WriteBreakpointsAsync(control, token);
            if (HasLocklessUnits)
            {
                var locklessInitial = HasWatchpoints
                    ? StepRequest.Into
                    : (entry.IsLockless ? initial : StepRequest.Continue);
                await SyncLocklessLocksLockedAsync(_admin, locklessInitial, token);
            }
        }
        finally
        {
            _adminGate.Release();
        }

        await using (var identity = Command(_target))
        {
            identity.CommandText = "SET @__dbx_dbg_sid = ?sid, @__dbx_dbg_lock = 'a', @__dbx_dbg_d = 0, @__dbx_dbg_w = 0, @__dbx_dbg_ov_seq = 0, @__dbx_dbg_fn_ov_seq = 0, @__dbx_dbg_ev_seq = 0, @__dbx_dbg_ld = 0, @__dbx_dbg_fn_stack = '', @__dbx_dbg_park = ?park, @__dbx_dbg_fn_state = 1, @__dbx_dbg_fn_err = NULL; SELECT CONNECTION_ID(), GET_LOCK(?lockA, 0);";
            identity.Parameters.AddWithValue("sid", Id);
            identity.Parameters.AddWithValue("park", _endpoint.ParkTimeoutSecs);
            identity.Parameters.AddWithValue("lockA", LockA);
            await using var reader = await identity.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token))
                throw RpcError.Plugin(ErrorKinds.Internal, "Could not initialize the target session connection.");
            _targetId = Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture);
            var gotLock = !reader.IsDBNull(1) && Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture) == 1;
            if (!gotLock)
                throw RpcError.Plugin(ErrorKinds.Internal, "Could not acquire the session locks on the target connection.");
        }

        var stopped = false;
        lock (_gate)
        {
            if (StopRequested) stopped = true;
            else
            {
                // From here on the loop owns the ending: a stop either cuts the routine off
                // or wakes it with a stop request, and the loop puts everything back.
                _steering = true;
                Progress = null;
                Volatile.Write(ref _loop, Task.Run(() => LoopAsync(entry, initial, token), CancellationToken.None));
            }
        }
        if (stopped)
        {
            Progress = null;
            await EndBeforeRunAsync();
            return null;
        }
        Signal();
        return await Volatile.Read(ref _next).Task.WaitAsync(token);
    }

    /// <summary>Resumes execution and returns at once; the next stop is told by <see cref="WaitForChangeAsync"/>.</summary>
    /// <returns>False when execution is not stopped, in which case nothing happens.</returns>
    public bool Resume(StepRequest request)
    {
        var resume = Volatile.Read(ref _resume);
        if (resume is null || !resume.TrySetResult(request)) return false;
        // The request is in; the loop gives control back to the routine from here.
        Signal();
        return true;
    }

    /// <summary>Resumes execution and returns at the next stop, or with null once the routine has ended.</summary>
    public async Task<Pause?> ContinueAsync(StepRequest request, CancellationToken cancellation)
    {
        var resume = Volatile.Read(ref _resume) ?? throw NotPaused();
        // Read before resuming: it is the answer to the stop that comes next.
        var next = Volatile.Read(ref _next);
        if (!resume.TrySetResult(request)) throw NotPaused();
        return await next.Task.WaitAsync(cancellation);
    }

    /// <summary>
    /// Requests a running session to pause at the next instrumented statement by setting
    /// <c>dbg_session.mode = 1</c> over the admin connection. Returns false when the session
    /// is already paused, still starting, or ended.
    /// </summary>
    public async Task<bool> PauseAsync(CancellationToken token)
    {
        if (Result is not null || IsPaused || !_started) return false;
        Interlocked.Exchange(ref _pauseRequested, 1);
        if (_isDirectScriptSession && _admin is null) return true;
        var admin = _admin;
        if (admin is null) return false;
        await _adminGate.WaitAsync(token);
        try
        {
            if (Result is not null || IsPaused)
            {
                Interlocked.Exchange(ref _pauseRequested, 0);
                return false;
            }
            if (HasLocklessUnits)
                await AcquireAdminLockLockedAsync(admin, LocklessStepLock, token);
            if (!IsEntryLockless && !_isDirectScriptSession)
                await ExecuteAsync(admin, "UPDATE {E}.dbg_session SET mode = 1 WHERE sid = ?sid", token);
        }
        finally
        {
            _adminGate.Release();
        }
        return true;
    }

    private static RpcError NotPaused() => RpcError.Plugin(ErrorKinds.NotPaused, "Execution is not stopped.");

    /// <summary>
    /// Ends the session: the target connection is ended on the server, which ends the
    /// routine wherever it is and rolls back what it had not committed. What it had
    /// committed stays: under autocommit, the server's default, every statement of the
    /// routine commits on its own. Returns once the routines are put back. A session that
    /// is still starting is not cut short, because a replacement must not be interrupted;
    /// it ends by itself at the next point where nothing is half done.
    /// </summary>
    /// <param name="reason">One of <see cref="SessionReasons"/>: why it was stopped, for whoever is told how the session ended.</param>
    public async Task<SessionResult> StopAsync(string? reason = null)
    {
        bool steering;
        lock (_gate)
        {
            StopRequested = true;
            _stopReason ??= reason;
            steering = _steering;
        }
        if (!_started) return SessionResult.Stopped;

        if (steering)
        {
            if (_options.AttachMode)
            {
                // Gentle detach: never KILL an external application's MySQL connection!
                // Clear breakpoints, release .alive lock, and wake any parked external routine so it
                // completes its transaction normally, then restore the instrumented objects.
                Volatile.Write(ref _listening, false);
                try
                {
                    if (_admin is { State: ConnectionState.Open })
                    {
                        await _adminGate.WaitAsync(CancellationToken.None);
                        try
                        {
                            await ExecuteAsync(_admin, "UPDATE {E}.dbg_session SET mode = 0 WHERE sid = ?sid", CancellationToken.None);
                            await ExecuteAsync(_admin, "DELETE FROM {E}.dbg_breakpoint WHERE sid = ?sid", CancellationToken.None);
                            if (HasLocklessUnits)
                                await ApplyAdminLocksLockedAsync(_admin, [], CancellationToken.None);
                        }
                        finally
                        {
                            _adminGate.Release();
                        }
                    }
                }
                catch { }
                var attachResume = Volatile.Read(ref _resume);
                attachResume?.TrySetResult(StepRequest.Stop);
            }
            else
            {
                await KillTargetAsync();
                // A paused routine is woken with a stop request, which lets the loop end tidily;
                // the side of the connection here is dropped whatever the state.
                var resume = Volatile.Read(ref _resume);
                if (resume is null || !resume.TrySetResult(StepRequest.Stop)) await DropTargetAsync();
            }
        }
        await _completion.Task;
        return Result ?? SessionResult.Stopped;
    }

    /// <summary>
    /// Ends the target connection on the server. Closing it here would not do: the server
    /// does not notice that while a routine waits or runs, and once the locks are given
    /// up the routine goes on to its end, and commits, with nobody debugging it. A killed
    /// connection ends at once, whatever handlers the routine has: none of them is asked.
    /// The thread is the debugger's own, which the account may kill without a privilege
    /// of its own.
    /// </summary>
    private async Task KillTargetAsync()
    {
        var id = _targetId;
        if (id is null) return;
        var admin = _admin;
        var ownsAdmin = false;
        try
        {
            if (admin is null || admin.State != ConnectionState.Open)
            {
                admin = MySqlFactory.Open(_endpoint);
                await admin.OpenAsync(CancellationToken.None);
                ownsAdmin = true;
            }
            await _adminGate.WaitAsync(CancellationToken.None);
            try
            {
                await using var kill = Command(admin);
                // The number is the server's own; KILL takes no placeholders.
                kill.CommandText = $"KILL CONNECTION {id.Value.ToString(CultureInfo.InvariantCulture)}";
                await kill.ExecuteNonQueryAsync(CancellationToken.None);
            }
            finally
            {
                _adminGate.Release();
            }
        }
        catch (MySqlException error) when (error.Number == 1094)
        {
            // No such thread: the routine had ended by itself.
        }
        catch (Exception error)
        {
            // The connection of this side is dropped instead; the routine may run on.
            _log.Warn($"Session {Id}: could not end the target connection on the server: {error.Message}");
        }
        finally
        {
            if (ownsAdmin) await DisposeAsync(admin);
        }
    }

    private async Task<Pause?> RunAttachAsync(Unit entry, StepRequest initial, CancellationToken token)
    {
        var control = _control!;
        if (!await TakeLockAsync(control, LockB, token))
            throw RpcError.Plugin(ErrorKinds.Internal, "Could not acquire the session locks.");

        _admin = MySqlFactory.Open(_endpoint);
        await _admin.OpenAsync(token);

        var attachInitialMode = HasWatchpoints ? StepMode.Into : initial.Mode;
        await ControlAsync(
            $"REPLACE INTO {Engine}.dbg_session (sid, state, mode, anchor, unit, stmt, pause_error, park_secs) VALUES (?sid, 1, ?mode, 1, 0, 0, ?pe, ?park)",
            token, ("sid", Id), ("mode", (int)attachInitialMode), ("pe", PauseOnCaughtError ? 1 : 0), ("park", _endpoint.ParkTimeoutSecs));
        await WriteUnitsBatchAsync(control, Units, token);

        await _adminGate.WaitAsync(token);
        try
        {
            await WriteBreakpointsAsync(control, token);
            if (HasLocklessUnits)
            {
                var locklessInitial = HasWatchpoints
                    ? StepRequest.Into
                    : (entry.IsLockless ? initial : StepRequest.Continue);
                await SyncLocklessLocksLockedAsync(_admin, locklessInitial, token);
            }
        }
        finally
        {
            _adminGate.Release();
        }

        var stopped = false;
        lock (_gate)
        {
            if (StopRequested) stopped = true;
            else
            {
                _steering = true;
                Volatile.Write(ref _listening, true);
                Progress = null;
                Volatile.Write(ref _loop, Task.Run(() => AttachLoopAsync(entry, initial, token), CancellationToken.None));
            }
        }
        if (stopped)
        {
            Progress = null;
            await EndBeforeRunAsync();
            return null;
        }
        Signal();
        return null;
    }

    private async Task AttachLoopAsync(Unit entry, StepRequest initial, CancellationToken token)
    {
        var callStartTicks = Stopwatch.GetTimestamp();
        Volatile.Write(ref _runSegmentStartTicks, callStartTicks);
        _currentTargetLock = LockA;
        var lastRequest = initial;
        var lastAnchor = 1;
        (int Unit, int StatementId)? activeStmt = null;
        var result = SessionResult.Stopped;
        var claimed = false;

        try
        {
            // Phase 1: wait for any external MySQL connection to invoke the instrumented routine and acquire ClaimLock.
            while (!StopRequested && !token.IsCancellationRequested)
            {
                object? holder;
                await using (var cmd = Command(_control!))
                {
                    cmd.CommandText = "SELECT IS_USED_LOCK(?claim)";
                    cmd.Parameters.AddWithValue("claim", ClaimLock);
                    holder = await cmd.ExecuteScalarAsync(token);
                }
                if (holder is not null && holder is not DBNull)
                {
                    _targetId = Convert.ToInt32(holder, CultureInfo.InvariantCulture);
                    claimed = true;
                    Volatile.Write(ref _listening, false);
                    callStartTicks = Stopwatch.GetTimestamp();
                    Volatile.Write(ref _runSegmentStartTicks, callStartTicks);
                    Signal();
                    _log.Info($"Session {Id}: external connection {_targetId} attached to {entry.QualifiedName}");
                    break;
                }
                await Task.Delay(200, token);
            }

            // Phase 2: standard lock-handoff debugging loop against the attached external connection.
            while (claimed && !StopRequested && !token.IsCancellationRequested)
            {
                var got = Convert.ToInt32(
                    await ControlScalarAsync($"SELECT GET_LOCK('{_currentTargetLock}', 1)", token), CultureInfo.InvariantCulture) == 1;
                if (StopRequested) break;
                if (!got)
                {
                    // Check whether the external connection has already finished and released ClaimLock.
                    object? stillClaimed;
                    await using (var chk = Command(_control!))
                    {
                        chk.CommandText = "SELECT IS_USED_LOCK(?claim)";
                        chk.Parameters.AddWithValue("claim", ClaimLock);
                        stillClaimed = await chk.ExecuteScalarAsync(token);
                    }
                    if (stillClaimed is null || stillClaimed is DBNull)
                    {
                        result = new SessionResult(SessionOutcome.Finished, null, null, null, [], [])
                        {
                            ElapsedMs = ComputeActiveElapsedMs(callStartTicks),
                        };
                        break;
                    }
                    continue;
                }

                Pause? pause = null;
                if (HasLocklessUnits)
                {
                    var (fnState, fnPause) = await ReadLocklessStateAndPauseAsync(includeParentStack: !entry.IsLockless, token);
                    if (fnState == 2 && fnPause is not null)
                    {
                        pause = fnPause;
                    }
                    else if (entry.IsLockless)
                    {
                        result = new SessionResult(SessionOutcome.Finished, null, null, null, [], [])
                        {
                            ElapsedMs = ComputeActiveElapsedMs(callStartTicks),
                        };
                        break;
                    }
                }
                if (pause is null)
                {
                    var state = await ControlScalarAsync("SELECT state FROM {E}.dbg_target_state WHERE sid = ?sid", token);
                    if (state is null || Convert.ToInt32(state, CultureInfo.InvariantCulture) != 2)
                    {
                        result = new SessionResult(SessionOutcome.Finished, null, null, null, [], [])
                        {
                            ElapsedMs = ComputeActiveElapsedMs(callStartTicks),
                        };
                        break;
                    }
                    pause = await ReadPauseAsync(token);
                }

                var pauseStartTicks = Stopwatch.GetTimestamp();
                var segStart = Volatile.Read(ref _runSegmentStartTicks);
                var stepElapsedMs = segStart > 0
                    ? Math.Max(0L, (long)Math.Round(Stopwatch.GetElapsedTime(segStart, pauseStartTicks).TotalMilliseconds))
                    : 0L;

                var wasManualPause = Interlocked.Exchange(ref _pauseRequested, 0) != 0;
                var wpHit = !pause.Top.IsError ? CheckWatchpoints(pause) : null;
                if (!pause.Top.IsError && !wasManualPause && wpHit is null)
                {
                    var stepMatched = StepMatches(lastRequest, lastAnchor, pause.Top);
                    var shouldStop = await EvaluateStopAndLogpointAsync(pause, stepMatched, directTarget: null, directSchema: null, token);
                    if (!shouldStop)
                    {
                        var evalEndTicks = Stopwatch.GetTimestamp();
                        Interlocked.Add(ref _pausedTotalTicks, Math.Max(0, evalEndTicks - pauseStartTicks));
                        await _controlGate.WaitAsync(token);
                        try
                        {
                            await ApplyResumeStateAsync(entry, pause, lastRequest, lastAnchor, token);
                            var skipOtherLock = _currentTargetLock == LockA ? LockB : LockA;
                            await ControlAsync($"DO RELEASE_LOCK('{skipOtherLock}')", token);
                            _currentTargetLock = skipOtherLock;
                        }
                        finally
                        {
                            _controlGate.Release();
                        }
                        continue;
                    }
                }
                else if (wpHit is not null)
                {
                    await EmitLogpointIfPresentAsync(pause, directTarget: null, directSchema: null, token);
                }

                if (activeStmt is { } finishedStmt)
                    RecordTiming(finishedStmt.Unit, finishedStmt.StatementId, stepElapsedMs);

                pause = pause with { StepElapsedMs = stepElapsedMs, WatchpointHit = wpHit };
                Volatile.Write(ref _currentPauseStartTicks, pauseStartTicks);
                Volatile.Write(ref _pause, pause);
                var resume = _resume = NewTcs<StepRequest>();
                using var cancel = token.Register(() => resume.TrySetCanceled(token));
                Interlocked.Exchange(ref _next, NewTcs<Pause?>()).TrySetResult(pause);
                Signal();

                var request = await resume.Task;
                var resumeTicks = Stopwatch.GetTimestamp();
                var activePauseStart = Interlocked.Exchange(ref _currentPauseStartTicks, 0);
                if (activePauseStart > 0)
                    Interlocked.Add(ref _pausedTotalTicks, Math.Max(0, resumeTicks - activePauseStart));
                Volatile.Write(ref _resume, null);

                if (StopRequested || request.IsStop)
                {
                    // Gentle detach: release .alive and hand back the lock so the external connection resumes cleanly.
                    try
                    {
                        await _controlGate.WaitAsync(CancellationToken.None);
                        try
                        {
                            await ControlAsync($"DO RELEASE_LOCK('{Alive}')", CancellationToken.None);
                            var detachLock = _currentTargetLock == LockA ? LockB : LockA;
                            await ControlAsync($"DO RELEASE_LOCK('{detachLock}')", CancellationToken.None);
                        }
                        finally
                        {
                            _controlGate.Release();
                        }
                    }
                    catch { }
                    result = SessionResult.Stopped;
                    break;
                }

                if (request.Mode == StepMode.Into && !pause.Top.IsError)
                {
                    if (!pause.Top.Unit.IsLockless
                        && _options.InstrumentScope is "lazy" or "breakpoints"
                        && pause.Top.Unit.CallTargets.TryGetValue(pause.Top.StatementId, out var callTarget))
                    {
                        var targetSchema = callTarget.Schema ?? pause.Top.Unit.Schema;
                        await TryInstrumentCalleeOnDemandAsync("PROCEDURE", targetSchema, callTarget.Name, token);
                    }
                    if (_options.InstrumentScope is "lazy" or "breakpoints" or "all")
                        await TryInstrumentFunctionsAndTriggersOnDemandAsync(pause.Top, token);
                }

                lastRequest = request;
                lastAnchor = request.Mode == StepMode.Into ? pause.Top.Depth + 1 : pause.Top.Depth;
                activeStmt = (pause.Top.Unit.Id, pause.Top.StatementId);
                Interlocked.Exchange(ref _pauseRequested, 0);
                await _controlGate.WaitAsync(token);
                try
                {
                    await ApplyResumeStateAsync(entry, pause, request, lastAnchor, token);
                    var otherLock = _currentTargetLock == LockA ? LockB : LockA;
                    Volatile.Write(ref _runSegmentStartTicks, Stopwatch.GetTimestamp());
                    await ControlAsync($"DO RELEASE_LOCK('{otherLock}')", token);
                    _currentTargetLock = otherLock;
                }
                finally
                {
                    _controlGate.Release();
                }
            }

            if (!StopRequested && claimed && activeStmt is { } finalStmt)
            {
                var segStart = Volatile.Read(ref _runSegmentStartTicks);
                var finalMs = segStart > 0
                    ? Math.Max(0L, (long)Math.Round(Stopwatch.GetElapsedTime(segStart, Stopwatch.GetTimestamp()).TotalMilliseconds))
                    : 0L;
                RecordTiming(finalStmt.Unit, finalStmt.StatementId, finalMs);
            }
        }
        catch (OperationCanceledException)
        {
            result = SessionResult.Stopped;
        }
        catch (Exception error)
        {
            _log.Debug($"Session {Id} attach loop ended: {error.GetType().Name}: {error.Message}");
            result = StopRequested
                ? SessionResult.Stopped
                : new SessionResult(SessionOutcome.Failed, null, null, error.Message, [], [])
                {
                    ElapsedMs = ComputeActiveElapsedMs(callStartTicks),
                };
        }
        finally
        {
            Volatile.Write(ref _listening, false);
            try
            {
                await RestoreAsync();
                await CleanupAsync();
            }
            catch (Exception error)
            {
                _log.Error($"Session {Id}: could not restore routines after attach session", error);
            }
            finally
            {
                End(result);
            }
        }
    }

    private async Task LoopAsync(Unit entry, StepRequest initial, CancellationToken token)
    {
        Volatile.Write(ref _runSegmentStartTicks, Stopwatch.GetTimestamp());
        var call = CallAsync(entry, token);
        // The lock the target holds while it runs; it alternates every time control changes hands.
        _currentTargetLock = LockA;
        var lastRequest = initial;
        var lastAnchor = 1;
        (int Unit, int StatementId)? activeStmt = null;
        SessionResult result = SessionResult.Stopped;
        // Set when the routine ended while it was stopped, with nobody having answered it.
        var endedWhileStopped = false;
        try
        {
            while (true)
            {
                var got = Convert.ToInt32(
                    await ControlScalarAsync($"SELECT GET_LOCK('{_currentTargetLock}', {WaitSeconds})", token), CultureInfo.InvariantCulture) == 1;
                if (StopRequested) break;
                if (!got)
                {
                    if (call.IsCompleted) break;
                    continue;
                }

                // The control connection now holds both locks: the target gave its lock
                // up, either by stopping or by ending.
                Pause? pause = null;
                if (HasLocklessUnits)
                {
                    if (call.IsCompleted) break;
                    var (fnState, fnPause) = await ReadLocklessStateAndPauseAsync(includeParentStack: !entry.IsLockless, token);
                    if (fnState == 2 && fnPause is not null)
                    {
                        pause = fnPause;
                    }
                    else if (entry.IsLockless || call.IsCompleted)
                    {
                        break;
                    }
                }
                if (pause is null)
                {
                    var state = await ControlScalarAsync("SELECT state FROM {E}.dbg_target_state WHERE sid = ?sid", token);
                    if (call.IsCompleted || state is null || Convert.ToInt32(state, CultureInfo.InvariantCulture) != 2) break;
                    pause = await ReadPauseAsync(token);
                }

                var pauseStartTicks = Stopwatch.GetTimestamp();
                var segStart = Volatile.Read(ref _runSegmentStartTicks);
                var stepElapsedMs = segStart > 0
                    ? Math.Max(0L, (long)Math.Round(Stopwatch.GetElapsedTime(segStart, pauseStartTicks).TotalMilliseconds))
                    : 0L;

                var wasManualPause = Interlocked.Exchange(ref _pauseRequested, 0) != 0;
                var wpHit = !pause.Top.IsError ? CheckWatchpoints(pause) : null;

                // Conditional breakpoints, hit counts, logpoints, and watchpoints:
                if (!pause.Top.IsError && !wasManualPause && wpHit is null)
                {
                    var stepMatched = StepMatches(lastRequest, lastAnchor, pause.Top);
                    var shouldStop = await EvaluateStopAndLogpointAsync(pause, stepMatched, directTarget: null, directSchema: null, token);
                    if (!shouldStop)
                    {
                        var evalEndTicks = Stopwatch.GetTimestamp();
                        Interlocked.Add(ref _pausedTotalTicks, Math.Max(0, evalEndTicks - pauseStartTicks));
                        await _controlGate.WaitAsync(token);
                        try
                        {
                            await ApplyResumeStateAsync(entry, pause, lastRequest, lastAnchor, token);
                            var skipOtherLock = _currentTargetLock == LockA ? LockB : LockA;
                            await ControlAsync($"DO RELEASE_LOCK('{skipOtherLock}')", token);
                            _currentTargetLock = skipOtherLock;
                        }
                        finally
                        {
                            _controlGate.Release();
                        }
                        continue;
                    }
                }
                else if (wpHit is not null)
                {
                    await EmitLogpointIfPresentAsync(pause, directTarget: null, directSchema: null, token);
                }

                if (activeStmt is { } finishedStmt)
                    RecordTiming(finishedStmt.Unit, finishedStmt.StatementId, stepElapsedMs);

                pause = pause with { StepElapsedMs = stepElapsedMs, WatchpointHit = wpHit };
                Volatile.Write(ref _currentPauseStartTicks, pauseStartTicks);
                Volatile.Write(ref _pause, pause);
                var resume = _resume = NewTcs<StepRequest>();
                using var cancel = token.Register(() => resume.TrySetCanceled(token));
                // The answer to the next stop is a new one; the current stop is answered now.
                Interlocked.Exchange(ref _next, NewTcs<Pause?>()).TrySetResult(pause);
                Signal();
                // The routine waits for an answer only so long, and then runs on by itself
                // (see dbg_park). That is watched for, so that the session ends when the
                // routine does and the routine is put back at once, and not when the user
                // happens to ask for the next thing.
                var endedFirst = (await Task.WhenAny(resume.Task, call)) != resume.Task;
                var resumeTicks = Stopwatch.GetTimestamp();
                var activePauseStart = Interlocked.Exchange(ref _currentPauseStartTicks, 0);
                if (activePauseStart > 0)
                    Interlocked.Add(ref _pausedTotalTicks, Math.Max(0, resumeTicks - activePauseStart));

                var request = endedFirst ? StepRequest.Stop : await resume.Task;
                Volatile.Write(ref _resume, null);
                endedWhileStopped = endedFirst && !StopRequested;
                if (StopRequested || request.IsStop) break;

                // On-demand (JIT) callee instrumentation: when stepping into a statement that calls
                // a procedure, invokes a user stored function, or runs DML on a table with triggers,
                // dynamically instrument the target right before resuming.
                if (request.Mode == StepMode.Into && !pause.Top.IsError)
                {
                    if (!pause.Top.Unit.IsLockless
                        && _options.InstrumentScope is "lazy" or "breakpoints"
                        && pause.Top.Unit.CallTargets.TryGetValue(pause.Top.StatementId, out var callTarget))
                    {
                        var targetSchema = callTarget.Schema ?? pause.Top.Unit.Schema;
                        await TryInstrumentCalleeOnDemandAsync("PROCEDURE", targetSchema, callTarget.Name, token);
                    }

                    if (_options.InstrumentScope is "lazy" or "breakpoints" or "all")
                    {
                        await TryInstrumentFunctionsAndTriggersOnDemandAsync(pause.Top, token);
                    }
                }

                lastRequest = request;
                lastAnchor = request.Mode == StepMode.Into ? pause.Top.Depth + 1 : pause.Top.Depth;
                activeStmt = (pause.Top.Unit.Id, pause.Top.StatementId);
                Interlocked.Exchange(ref _pauseRequested, 0);
                await _controlGate.WaitAsync(token);
                try
                {
                    await ApplyResumeStateAsync(entry, pause, request, lastAnchor, token);

                    // Hand control back: the lock the target is waiting for is the other one.
                    var otherLock = _currentTargetLock == LockA ? LockB : LockA;
                    Volatile.Write(ref _runSegmentStartTicks, Stopwatch.GetTimestamp());
                    await ControlAsync($"DO RELEASE_LOCK('{otherLock}')", token);
                    _currentTargetLock = otherLock;
                }
                finally
                {
                    _controlGate.Release();
                }
            }

            if (StopRequested || token.IsCancellationRequested) await DropTargetAsync();
            result = await call;
            if (!StopRequested && activeStmt is { } finalStmt)
            {
                var segStart = Volatile.Read(ref _runSegmentStartTicks);
                var finalMs = segStart > 0
                    ? Math.Max(0L, (long)Math.Round(Stopwatch.GetElapsedTime(segStart, Stopwatch.GetTimestamp()).TotalMilliseconds))
                    : 0L;
                RecordTiming(finalStmt.Unit, finalStmt.StatementId, finalMs);
            }
        }
        catch (Exception error)
        {
            _log.Debug($"Session {Id} ended early: {error.GetType().Name}: {error.Message}");
            await DropTargetAsync();
            result = await call;
        }

        // The routine ended while it was stopped, with nobody answering it, and ran to its end: its pause ran out.
        if (endedWhileStopped && result.Finished) result = await WithPauseTimeout(result);

        // The routines come first, whatever else goes wrong: they must not stay instrumented.
        // Only when the server is back to how it was is the end of the session announced,
        // so that whoever reads the routine afterwards never sees the instrumented form.
        try
        {
            _log.Debug($"Session {Id}: routine ended, restoring {string.Join(", ", _replaced.Select(unit => unit.QualifiedName))}");
            await RestoreAsync();
            await CleanupAsync();
        }
        catch (Exception error)
        {
            _log.Error($"Session {Id}: could not put the routines back", error);
        }
        finally
        {
            End(result);
        }
    }

    /// <summary>
    /// Says that the routine ran on after its pause ran out, when the server's record of the
    /// session says so (state 3, see dbg_park). When the server cannot be asked, the end is
    /// told as it is.
    /// </summary>
    private async Task<SessionResult> WithPauseTimeout(SessionResult result)
    {
        try
        {
            var state = await ControlScalarAsync("SELECT state FROM {E}.dbg_target_state WHERE sid = ?sid", CancellationToken.None);
            if (state is null || Convert.ToInt32(state, CultureInfo.InvariantCulture) != 3) return result;
        }
        catch (Exception error)
        {
            _log.Debug($"Session {Id}: could not read how the routine ended: {error.Message}");
            return result;
        }
        return result with
        {
            Reason = SessionReasons.PauseTimeout,
            Message = SessionReasons.Describe(SessionReasons.PauseTimeout, _endpoint.ParkTimeoutSecs),
        };
    }

    /// <summary>Records how the session ended and tells whoever waits for it. Called exactly once.</summary>
    private void End(SessionResult result)
    {
        if (result.Outcome == SessionOutcome.Stopped && _stopReason is { } reason)
            result = result with { Reason = reason, Message = SessionReasons.Describe(reason) };
        Progress = null;
        Result = result;
        Volatile.Write(ref _resume, null);
        Volatile.Read(ref _next).TrySetResult(null);
        _completion.TrySetResult();
        Signal();
    }

    private void ReportProgress(string phase, int current, int total, string? detail = null)
    {
        Progress = new SessionProgress(phase, current, total, detail);
        Signal();
    }

    /// <summary>
    /// Counts a change and wakes whoever waits for one. The new signal is published before
    /// the old one is completed, so a reader that takes the new signal first and compares
    /// the number afterwards cannot miss the change.
    /// </summary>
    private void Signal(bool unitsChanged = false)
    {
        var nextSeq = Interlocked.Increment(ref _seq);
        if (unitsChanged) Volatile.Write(ref _lastUnitsSeq, nextSeq);
        Interlocked.Exchange(ref _changed, NewTcs()).TrySetResult();
    }

    // ------------------------------------------------------------ on-demand (JIT) callee loading

    private async Task ApplyResumeStateAsync(
        Unit entry, Pause pause, StepRequest request, int anchor, CancellationToken token)
    {
        // When watchpoints (data breakpoints) are active, ask the server to step every statement so
        // the debugger loop can detect variable changes and auto-continue whenever nothing changed.
        var serverReq = HasWatchpoints ? StepRequest.Into : request;
        var inLocklessFrame = pause.Top.Unit.IsLockless;
        var hasLockless = HasLocklessUnits;
        var targetUnit = serverReq.Mode == StepMode.RunTo ? Units.FirstOrDefault(u => u.Id == serverReq.Unit) : null;
        var runToIsLockless = targetUnit?.IsLockless == true;
        var locklessDepth = Math.Max(1, Volatile.Read(ref _currentLocklessDepth));

        if (entry.IsLockless)
        {
            await SyncLocklessLocksAsync(serverReq, locklessDepth, token);
            return;
        }

        if (inLocklessFrame)
        {
            // Currently stopped inside a lockless Function or Trigger called from a Procedure/Script/Event
            // (possibly nested inside another lockless Function or Trigger!).
            var tableParent = pause.Stack.FirstOrDefault(f => !f.Unit.IsLockless);
            var parentDepth = tableParent?.Depth ?? 1;
            StepRequest locklessReq;
            StepRequest tableReq;
            int tableAnchor;

            switch (serverReq.Mode)
            {
                case StepMode.Into:
                    locklessReq = StepRequest.Into;
                    tableReq = HasWatchpoints ? StepRequest.Into : StepRequest.Over;
                    tableAnchor = parentDepth;
                    break;
                case StepMode.Over:
                    locklessReq = StepRequest.Over;
                    tableReq = StepRequest.Over;
                    tableAnchor = parentDepth;
                    break;
                case StepMode.Out:
                    locklessReq = StepRequest.Out;
                    tableReq = StepRequest.Over;
                    tableAnchor = parentDepth;
                    break;
                case StepMode.RunTo when runToIsLockless:
                    locklessReq = serverReq;
                    tableReq = StepRequest.Continue;
                    tableAnchor = parentDepth;
                    break;
                case StepMode.RunTo:
                    locklessReq = StepRequest.Continue;
                    tableReq = serverReq;
                    tableAnchor = parentDepth;
                    break;
                default:
                    locklessReq = StepRequest.Continue;
                    tableReq = StepRequest.Continue;
                    tableAnchor = parentDepth;
                    break;
            }

            await SyncLocklessLocksAsync(locklessReq, locklessDepth, token);
            await ControlAsync(
                "UPDATE {E}.dbg_session SET mode = ?mode, anchor = ?anchor, unit = ?unit, stmt = ?stmt WHERE sid = ?sid",
                token,
                ("sid", Id),
                ("mode", (int)tableReq.Mode),
                ("anchor", tableAnchor),
                ("unit", tableReq.Unit),
                ("stmt", tableReq.Statement));
            return;
        }

        // Currently stopped inside a table-channel Procedure / Script / Event.
        if (hasLockless)
        {
            var locklessReq = serverReq.Mode switch
            {
                StepMode.Into => StepRequest.Into,
                StepMode.RunTo when runToIsLockless => serverReq,
                _ => StepRequest.Continue,
            };
            await SyncLocklessLocksAsync(locklessReq, currentLocklessDepth: 0, token);
        }

        var effectiveTableReq = serverReq.Mode == StepMode.RunTo && runToIsLockless ? StepRequest.Continue : serverReq;
        await ControlAsync(
            "UPDATE {E}.dbg_session SET mode = ?mode, anchor = ?anchor, unit = ?unit, stmt = ?stmt WHERE sid = ?sid",
            token,
            ("sid", Id),
            ("mode", (int)effectiveTableReq.Mode),
            ("anchor", anchor),
            ("unit", effectiveTableReq.Unit),
            ("stmt", effectiveTableReq.Statement));
    }

    private async Task<bool> CanReadPerfSchemaAsync(MySqlConnection connection, CancellationToken token)
    {
        if (_canReadPerfSchema is { } cached) return cached;
        try
        {
            await using var cmd = Command(connection);
            cmd.CommandText =
                "SELECT 1 FROM performance_schema.user_variables_by_thread uv " +
                "JOIN performance_schema.threads t ON t.THREAD_ID = uv.THREAD_ID LIMIT 1";
            _ = await cmd.ExecuteScalarAsync(token);
            _canReadPerfSchema = true;
            return true;
        }
        catch (MySqlException)
        {
            _canReadPerfSchema = false;
            return false;
        }
    }

    private async Task TryInstrumentFunctionsAndTriggersOnDemandAsync(Frame top, CancellationToken token)
    {
        if (_control is not { State: ConnectionState.Open } control) return;

        top.Unit.FunctionCalls.TryGetValue(top.StatementId, out var candidateFns);
        top.Unit.DmlTargets.TryGetValue(top.StatementId, out var dmlTargets);
        if ((candidateFns is null || candidateFns.Count == 0) && (dmlTargets is null || dmlTargets.Count == 0))
            return;

        if (!await CanReadPerfSchemaAsync(control, token))
            return;

        if (candidateFns is { Count: > 0 })
        {
            var matchedFns = await ResolveExistingFunctionsAsync(control, top.Unit.Schema, candidateFns, token);
            var pending = new Queue<(string Schema, string Name)>(matchedFns);
            var visited = new HashSet<(string, string)>();
            while (pending.Count > 0)
            {
                var pair = pending.Dequeue();
                if (!visited.Add((pair.Schema.ToLowerInvariant(), pair.Name.ToLowerInvariant()))) continue;
                var loaded = await EnsureRoutineInstrumentedAsync("FUNCTION", pair.Schema, pair.Name, control, token);
                if (loaded is not null && loaded.FunctionCalls.Count > 0)
                {
                    var nested = await ResolveExistingFunctionsAsync(
                        control, loaded.Schema, loaded.FunctionCalls.Values.SelectMany(x => x).ToArray(), token);
                    foreach (var n in nested) pending.Enqueue(n);
                }
            }
        }

        if (dmlTargets is { Count: > 0 })
        {
            var matchedTriggers = await ResolveMatchingTriggersAsync(control, top.Unit.Schema, dmlTargets, token);
            foreach (var (trgSchema, trgName) in matchedTriggers)
            {
                var loadedTrg = await EnsureRoutineInstrumentedAsync("TRIGGER", trgSchema, trgName, control, token);
                if (loadedTrg is not null && loadedTrg.FunctionCalls.Count > 0)
                {
                    var trgFns = await ResolveExistingFunctionsAsync(
                        control, loadedTrg.Schema, loadedTrg.FunctionCalls.Values.SelectMany(x => x).ToArray(), token);
                    foreach (var (fnSchema, fnName) in trgFns)
                        await EnsureRoutineInstrumentedAsync("FUNCTION", fnSchema, fnName, control, token);
                }
            }
        }
    }

    internal static async Task<List<(string Schema, string Name)>> ResolveExistingFunctionsAsync(
        MySqlConnection connection, string defaultSchema, IReadOnlyList<RoutineReference> candidates, CancellationToken token)
    {
        var result = new List<(string Schema, string Name)>();
        var pairs = candidates
            .Select(c => (Schema: c.Schema ?? defaultSchema, Name: c.Name))
            .Distinct()
            .ToArray();
        if (pairs.Length == 0) return result;

        try
        {
            await using var cmd = Command(connection);
            var filters = new List<string>(pairs.Length);
            for (var i = 0; i < pairs.Length; i++)
            {
                filters.Add($"(ROUTINE_SCHEMA = ?s{i} AND ROUTINE_NAME = ?n{i})");
                cmd.Parameters.AddWithValue($"s{i}", pairs[i].Schema);
                cmd.Parameters.AddWithValue($"n{i}", pairs[i].Name);
            }
            cmd.CommandText =
                "SELECT ROUTINE_SCHEMA, ROUTINE_NAME FROM information_schema.ROUTINES " +
                $"WHERE ROUTINE_TYPE = 'FUNCTION' AND ({string.Join(" OR ", filters)})";
            await using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                result.Add((reader.GetString(0), reader.GetString(1)));
        }
        catch (MySqlException)
        {
        }
        return result;
    }

    private static async Task<List<(string Schema, string Name)>> ResolveMatchingTriggersAsync(
        MySqlConnection connection, string defaultSchema, IReadOnlyList<DmlTableTarget> targets, CancellationToken token)
    {
        var result = new List<(string Schema, string Name)>();
        if (targets.Count == 0) return result;

        try
        {
            await using var cmd = Command(connection);
            var filters = new List<string>(targets.Count);
            for (var i = 0; i < targets.Count; i++)
            {
                filters.Add($"(EVENT_OBJECT_SCHEMA = ?s{i} AND EVENT_OBJECT_TABLE = ?t{i} AND EVENT_MANIPULATION = ?e{i})");
                cmd.Parameters.AddWithValue($"s{i}", targets[i].Schema ?? defaultSchema);
                cmd.Parameters.AddWithValue($"t{i}", targets[i].Table);
                cmd.Parameters.AddWithValue($"e{i}", targets[i].Event);
            }
            cmd.CommandText =
                "SELECT TRIGGER_SCHEMA, TRIGGER_NAME FROM information_schema.TRIGGERS " +
                $"WHERE {string.Join(" OR ", filters)} ORDER BY ACTION_TIMING, ACTION_ORDER";
            await using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
                result.Add((reader.GetString(0), reader.GetString(1)));
        }
        catch (MySqlException)
        {
        }
        return result;
    }

    private async Task TryInstrumentCalleeOnDemandAsync(string type, string schema, string name, CancellationToken token)
    {
        if (_control is not { State: ConnectionState.Open } control) return;
        await EnsureRoutineInstrumentedAsync(type, schema, name, control, token);
    }

    /// <summary>
    /// Fetches, instruments, and replaces a single called procedure, function, or trigger on demand
    /// while the session is paused. Returns the unit if it is (or was already) instrumented, or null if skipped.
    /// </summary>
    private async Task<Unit?> EnsureRoutineInstrumentedAsync(
        string objectType, string schema, string name, MySqlConnection metaConnection, CancellationToken token)
    {
        var type = objectType.ToUpperInvariant();
        await _onDemandGate.WaitAsync(token);
        try
        {
            lock (_gate)
            {
                var existing = _units.FirstOrDefault(u =>
                    u.ObjectType.Equals(type, StringComparison.OrdinalIgnoreCase)
                    && u.Schema.Equals(schema, StringComparison.OrdinalIgnoreCase)
                    && u.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (existing is not null) return existing;

                var alreadySkipped = _skipped.Any(s =>
                    s.Type.Equals(type, StringComparison.OrdinalIgnoreCase)
                    && s.Schema.Equals(schema, StringComparison.OrdinalIgnoreCase)
                    && s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (alreadySkipped) return null;

                if (_units.Count >= MaxUnits)
                {
                    AddSkippedLocked(new SkippedRoutine(type, schema, name,
                        $"The session already has {MaxUnits} instrumented routines; {schema}.{name} will run without stepping.",
                        SkipReasons.Unsupported));
                    return null;
                }
            }

            if (type is "FUNCTION" or "TRIGGER" && !await CanReadPerfSchemaAsync(metaConnection, token))
            {
                RecordSkipped(new SkippedRoutine(type, schema, name,
                    "Stepping inside Stored Functions and Triggers requires SELECT privilege on performance_schema.user_variables_by_thread and performance_schema.threads.",
                    SkipReasons.Unsupported));
                return null;
            }

            ReportProgress("loading_callee", 0, 1, $"{schema}.{name}");
            try
            {
                RoutineSource? source;
                try
                {
                    source = await RoutineCatalog.GetRoutineAsync(metaConnection, schema, name, type, token);
                }
                catch (RpcError error) when (error.Kind == ErrorKinds.RoutineHidden)
                {
                    RecordSkipped(new SkippedRoutine(type, schema, name, error.Detail, SkipReasons.Hidden));
                    return null;
                }

                if (source is null)
                {
                    RecordSkipped(new SkippedRoutine(type, schema, name,
                        $"Routine not found: {type} {schema}.{name}", SkipReasons.Missing));
                    return null;
                }

                // Check journal: refuse if another live session owns it; recover original source if abandoned.
                try
                {
                    await using var journalCmd = Command(metaConnection);
                    journalCmd.CommandText =
                        "SELECT j.create_statement, j.sql_mode, j.character_set_client, j.collation_connection, " +
                        "       IS_USED_LOCK(CONCAT('dbxdbg.', j.sid, '.alive')) IS NOT NULL " +
                        $"FROM {Engine}.dbg_journal j " +
                        "WHERE j.restored_at IS NULL AND j.object_schema = ?schema AND j.object_name = ?name AND j.object_type = ?type " +
                        "ORDER BY j.seq LIMIT 1";
                    journalCmd.Parameters.AddWithValue("schema", schema);
                    journalCmd.Parameters.AddWithValue("name", name);
                    journalCmd.Parameters.AddWithValue("type", type);
                    await using var reader = await journalCmd.ExecuteReaderAsync(token);
                    if (await reader.ReadAsync(token))
                    {
                        if (Convert.ToInt64(reader.GetValue(4), CultureInfo.InvariantCulture) != 0)
                        {
                            RecordSkipped(new SkippedRoutine(type, schema, name,
                                $"The {type.ToLowerInvariant()} {schema}.{name} is being debugged in another session.",
                                SkipReasons.Locked));
                            return null;
                        }
                        source = source with
                        {
                            CreateStatement = reader.GetString(0),
                            SqlMode = reader.GetString(1),
                            CharacterSetClient = reader.GetString(2),
                            CollationConnection = reader.GetString(3),
                        };
                    }
                }
                catch (MySqlException error) when (error.Number is 1146 or 1049 or 1142 or 1044)
                {
                    // No readable journal table; proceed with server definition.
                }

                int nextUnitId;
                lock (_gate) nextUnitId = _units.Count + 1;

                Unit newUnit;
                try
                {
                    newUnit = UnitFactory.Create(
                        nextUnitId, type, schema, name, source.CreateStatement,
                        _endpoint.EngineSchema, source.SqlMode, source.CharacterSetClient, source.CollationConnection,
                        includeExitStop: _options.PauseOnExit);
                }
                catch (SqlParseException failure)
                {
                    RecordSkipped(new SkippedRoutine(type, schema, name, failure.Message, SkipReasons.Unsupported));
                    return null;
                }

                var outcome = await RoutineReplacer.ReplaceSingleOnDemandAsync(
                    _endpoint, newUnit, Id, metaConnection, lockWaitTimeoutSecs: 2, token);
                if (!outcome.Succeeded)
                {
                    var reason = outcome.LockedOut ? SkipReasons.Locked : SkipReasons.Unsupported;
                    RecordSkipped(new SkippedRoutine(type, schema, name, outcome.ErrorMessage ?? "Could not instrument routine on demand.", reason));
                    return null;
                }

                await WriteUnitsBatchAsync(metaConnection, [newUnit], token);

                var identity = new RoutineIdentity(type, schema, name);
                IReadOnlyList<DeferredBreakpointSpec>? deferred = null;
                lock (_gate)
                {
                    _units.Add(newUnit);
                    _replaced.Add(newUnit);
                    if (_deferredBreakpoints.TryGetValue(identity, out var saved))
                    {
                        deferred = saved;
                        _deferredBreakpoints.Remove(identity);
                        foreach (var bp in MapDeferredBreakpoints(newUnit, saved))
                            _breakpoints[Key(newUnit.Id, bp.Statement)] = bp;
                    }
                }

                if (deferred is { Count: > 0 })
                {
                    await WriteBreakpointsAsync(metaConnection, token);
                }
                if (newUnit.IsLockless && _admin is { } adminConn)
                {
                    if (metaConnection == adminConn)
                        await SyncLocklessBreakpointLocksLockedAsync(adminConn, token);
                    else
                    {
                        await _adminGate.WaitAsync(token);
                        try
                        {
                            await SyncLocklessBreakpointLocksLockedAsync(adminConn, token);
                        }
                        finally
                        {
                            _adminGate.Release();
                        }
                    }
                }

                _log.Info($"Session {Id}: dynamically instrumented {type} {schema}.{name} as unit {newUnit.Id}");
                Progress = null;
                Signal(unitsChanged: true);
                return newUnit;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _log.Warn($"Session {Id}: on-demand instrumentation of {type} {schema}.{name} failed: {error.Message}");
                RecordSkipped(new SkippedRoutine(type, schema, name, error.Message, SkipReasons.Unsupported));
                return null;
            }
            finally
            {
                Progress = null;
            }
        }
        finally
        {
            _onDemandGate.Release();
        }
    }

    private void AddSkippedLocked(SkippedRoutine skipped)
    {
        if (!_skipped.Any(s =>
            s.Type.Equals(skipped.Type, StringComparison.OrdinalIgnoreCase)
            && s.Schema.Equals(skipped.Schema, StringComparison.OrdinalIgnoreCase)
            && s.Name.Equals(skipped.Name, StringComparison.OrdinalIgnoreCase)))
        {
            _skipped.Add(skipped);
        }
    }

    private void RecordSkipped(SkippedRoutine skipped)
    {
        lock (_gate) AddSkippedLocked(skipped);
        Progress = null;
        Signal(unitsChanged: true);
    }

    private static bool StepMatches(StepRequest request, int anchor, Frame top) => request.Mode switch
    {
        StepMode.Into => true,
        StepMode.Over => top.Depth <= anchor,
        StepMode.Out => top.Depth < anchor,
        StepMode.RunTo => top.Unit.Id == request.Unit && top.StatementId == request.Statement,
        _ => false,
    };

    private int IncrementBreakpointHits(long key)
    {
        lock (_gate)
        {
            var hits = _breakpointHits.GetValueOrDefault(key) + 1;
            _breakpointHits[key] = hits;
            return hits;
        }
    }

    private void RecordUnconditionalHit(Frame top)
    {
        var key = Key(top.Unit.Id, top.StatementId);
        lock (_gate)
        {
            if (_breakpoints.TryGetValue(key, out var bp) && bp.Enabled && string.IsNullOrWhiteSpace(bp.Condition))
                _breakpointHits[key] = _breakpointHits.GetValueOrDefault(key) + 1;
        }
    }

    private void RecordTiming(int unit, int statementId, long elapsedMs)
    {
        var key = Key(unit, statementId);
        var clamped = Math.Max(0, elapsedMs);
        lock (_gate)
        {
            if (_timings.TryGetValue(key, out var existing))
                _timings[key] = (unit, statementId, existing.TotalMs + clamped, clamped, existing.Hits + 1);
            else
                _timings[key] = (unit, statementId, clamped, clamped, 1);
        }
    }

    /// <summary>Checks whether any watched variable changed since the previous statement in the same frame.</summary>
    private WatchpointHit? CheckWatchpoints(Pause pause)
    {
        lock (_gate)
        {
            if (_watchpoints.Count == 0) return null;
            var vars = pause.Top.Variables ?? pause.Variables;
            WatchpointHit? triggered = null;
            var line = pause.Top.Unit.Statements.FirstOrDefault(s => s.Id == pause.Top.StatementId)?.Line;
            foreach (var v in vars)
            {
                if (!_watchpoints.Contains(v.Name)) continue;
                var key = (pause.Top.Depth, pause.Top.Unit.Id, v.Name.ToLowerInvariant());
                var currentText = MySqlText.Of(v.Value);
                if (!_watchpointValues.TryGetValue(key, out var previousText))
                {
                    _watchpointValues[key] = currentText;
                    continue;
                }
                if (!string.Equals(previousText, currentText, StringComparison.Ordinal))
                {
                    _watchpointValues[key] = currentText;
                    if (triggered is null)
                    {
                        triggered = new WatchpointHit(v.Name, previousText, currentText);
                        var seq = Interlocked.Increment(ref _traceLogSeq);
                        _traceLogs.Add(new TraceLogEntry(
                            seq,
                            DateTimeOffset.UtcNow.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture),
                            pause.Top.Unit.Id,
                            pause.Top.Unit.Name,
                            line,
                            "watchpoint",
                            $"{v.Name}: {(previousText ?? "NULL")} -> {(currentText ?? "NULL")}"));
                        if (_traceLogs.Count > 500)
                            _traceLogs.RemoveRange(0, _traceLogs.Count - 500);
                    }
                }
            }
            return triggered;
        }
    }

    private async Task<bool> EvaluateStopAndLogpointAsync(
        Pause pause, bool stepMatched, MySqlConnection? directTarget, string? directSchema, CancellationToken token)
    {
        var key = Key(pause.Top.Unit.Id, pause.Top.StatementId);
        SessionBreakpoint? bp;
        lock (_gate) _breakpoints.TryGetValue(key, out bp);

        if (bp is not null && bp.Enabled && !string.IsNullOrWhiteSpace(bp.LogMessage))
        {
            var matched = await MatchesConditionAndHitsAsync(bp, key, pause, directTarget, directSchema, token);
            if (matched)
            {
                var rendered = await FormatLogpointAsync(bp.LogMessage, pause, directTarget, directSchema ?? pause.Top.Unit.Schema, token);
                var line = pause.Top.Unit.Statements.FirstOrDefault(s => s.Id == pause.Top.StatementId)?.Line;
                AppendTraceLog(pause.Top.Unit.Id, pause.Top.Unit.Name, line, "logpoint", rendered);
                Signal();
            }
            // A Logpoint never stops execution by itself; only stop if the active step request matched.
            return stepMatched;
        }

        if (stepMatched)
        {
            RecordUnconditionalHit(pause.Top);
            return true;
        }

        if (bp is null || !bp.Enabled) return false;
        return await MatchesConditionAndHitsAsync(bp, key, pause, directTarget, directSchema, token);
    }

    private async Task EmitLogpointIfPresentAsync(
        Pause pause, MySqlConnection? directTarget, string? directSchema, CancellationToken token)
    {
        var key = Key(pause.Top.Unit.Id, pause.Top.StatementId);
        SessionBreakpoint? bp;
        lock (_gate) _breakpoints.TryGetValue(key, out bp);
        if (bp is null || !bp.Enabled || string.IsNullOrWhiteSpace(bp.LogMessage)) return;
        if (!await MatchesConditionAndHitsAsync(bp, key, pause, directTarget, directSchema, token)) return;
        var rendered = await FormatLogpointAsync(bp.LogMessage, pause, directTarget, directSchema ?? pause.Top.Unit.Schema, token);
        var line = pause.Top.Unit.Statements.FirstOrDefault(s => s.Id == pause.Top.StatementId)?.Line;
        AppendTraceLog(pause.Top.Unit.Id, pause.Top.Unit.Name, line, "logpoint", rendered);
    }

    private async Task<bool> MatchesConditionAndHitsAsync(
        SessionBreakpoint bp, long key, Pause pause, MySqlConnection? directTarget, string? directSchema, CancellationToken token)
    {
        if (!string.IsNullOrWhiteSpace(bp.Condition))
        {
            EvalResult eval;
            if (directTarget is not null)
            {
                await _directTargetGate.WaitAsync(token);
                try
                {
                    eval = await ExpressionEvaluator.EvaluateAsync(
                        directTarget, directSchema ?? pause.Top.Unit.Schema, pause.Variables, bp.Condition, token,
                        pause.RowCount, pause.FoundRows, pause.LastInsertId);
                }
                finally
                {
                    _directTargetGate.Release();
                }
            }
            else
            {
                eval = await EvaluateVariablesAsync(
                    pause.Top.Unit.Schema,
                    pause.Top.Variables ?? pause.Variables,
                    bp.Condition,
                    token,
                    pause.RowCount,
                    pause.FoundRows,
                    pause.LastInsertId);
            }
            if (eval.Error is not null)
            {
                _log.Warn($"Session {Id}: breakpoint condition '{bp.Condition}' failed: {eval.Error}; pausing anyway");
                IncrementBreakpointHits(key);
                return true;
            }
            if (!ExpressionEvaluator.IsTruthy(eval)) return false;
        }

        var hits = IncrementBreakpointHits(key);
        if (bp.HitCount is > 0 && hits < bp.HitCount.Value) return false;
        return true;
    }

    /// <summary>Interpolates <c>{expr}</c> placeholders inside a Logpoint template.</summary>
    private async Task<string> FormatLogpointAsync(
        string template, Pause pause, MySqlConnection? directTarget, string schema, CancellationToken token)
    {
        var vars = pause.Top.Variables ?? pause.Variables;
        var byName = new Dictionary<string, VariableValue>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in vars) byName[v.Name] = v;

        var sb = new StringBuilder(template.Length + 32);
        var i = 0;
        while (i < template.Length)
        {
            var ch = template[i];
            if (ch == '{')
            {
                if (i + 1 < template.Length && template[i + 1] == '{')
                {
                    sb.Append('{');
                    i += 2;
                    continue;
                }
                var close = template.IndexOf('}', i + 1);
                if (close > i + 1)
                {
                    var expr = template[(i + 1)..close].Trim();
                    if (byName.TryGetValue(expr, out var directVar))
                    {
                        sb.Append(MySqlText.Of(directVar.Value) ?? "NULL");
                    }
                    else if (!string.IsNullOrEmpty(expr))
                    {
                        EvalResult eval;
                        if (directTarget is not null)
                        {
                            await _directTargetGate.WaitAsync(token);
                            try
                            {
                                eval = await ExpressionEvaluator.EvaluateAsync(
                                    directTarget, schema, vars, expr, token,
                                    pause.RowCount, pause.FoundRows, pause.LastInsertId);
                            }
                            finally
                            {
                                _directTargetGate.Release();
                            }
                        }
                        else
                        {
                            eval = await EvaluateVariablesAsync(
                                schema, vars, expr, token,
                                pause.RowCount, pause.FoundRows, pause.LastInsertId);
                        }
                        sb.Append(eval.Error is not null ? $"<err:{eval.Error}>" : (eval.IsNull ? "NULL" : (eval.Value ?? "")));
                    }
                    i = close + 1;
                    continue;
                }
            }
            else if (ch == '}' && i + 1 < template.Length && template[i + 1] == '}')
            {
                sb.Append('}');
                i += 2;
                continue;
            }
            sb.Append(ch);
            i++;
        }
        return sb.ToString();
    }

    private long ComputeActiveElapsedMs(long callStartTicks)
    {
        var now = Stopwatch.GetTimestamp();
        var total = Math.Max(0, now - callStartTicks);
        var paused = Interlocked.Read(ref _pausedTotalTicks);
        var currentPause = Volatile.Read(ref _currentPauseStartTicks);
        if (currentPause > 0)
            paused += Math.Max(0, now - currentPause);
        var active = Math.Max(0, total - paused);
        return (long)Math.Round(Stopwatch.GetElapsedTime(0, active).TotalMilliseconds);
    }

    /// <summary>
    /// Runs the entry routine on the target connection and collects what it produces.
    /// The call blocks for as long as the routine is parked, so it runs while the loop
    /// steers it. It reports how the routine ended instead of throwing.
    /// </summary>
    private async Task<SessionResult> CallAsync(Unit entry, CancellationToken token)
    {
        var tables = new List<ResultTable>();
        var outputs = new List<(string Name, object? Value)>();
        var callStartTicks = Stopwatch.GetTimestamp();
        var rolledBack = false;
        // Stopped before the call began: the target connection is already gone.
        if (_target is not { } target) return SessionResult.Stopped;
        try
        {
            await target.ChangeDatabaseAsync(entry.Schema, token);

            if (_usesInnoDbEngine)
            {
                // Under InnoDB runtime tables (GTID / non-MyISAM mode), READ COMMITTED ensures
                // dbg_check / dbg_override always see freshly committed debugger updates even
                // while the debugged routine runs inside a transaction.
                await TargetAsync("SET SESSION TRANSACTION ISOLATION LEVEL READ COMMITTED", token);
            }

            if (_options.RollbackOnFinish)
            {
                await TargetAsync("SET autocommit = 0", token);
                await TargetAsync("START TRANSACTION", token);
            }

            if (!string.IsNullOrWhiteSpace(_options.PreambleSql))
            {
                foreach (var statement in ExpressionEvaluator.SplitStatements(_options.PreambleSql))
                {
                    await using var pre = Command(target);
                    pre.CommandText = statement;
                    await pre.ExecuteNonQueryAsync(token);
                }
            }

            callStartTicks = Stopwatch.GetTimestamp();
            Volatile.Write(ref _runSegmentStartTicks, callStartTicks);

            if (entry.ObjectType == "TRIGGER")
            {
                var statements = ExpressionEvaluator.SplitStatements(_options.TriggerSql ?? string.Empty);
                foreach (var statement in statements)
                {
                    await using var trigCmd = Command(target);
                    trigCmd.CommandText = statement;
                    await using var reader = await trigCmd.ExecuteReaderAsync(token);
                    do
                    {
                        if (reader.FieldCount > 0) RecordLiveTable(tables, await ReadTableAsync(reader, token, EffectiveMaxResultRows));
                    } while (await reader.NextResultAsync(token));
                }
            }
            else
            {
                await using var command = Command(target);
                foreach (var parameter in entry.Parameters)
                {
                    var argument = new MySqlParameter(parameter.Name, MySqlTypes.Of(parameter.TypeName))
                    {
                        Direction = parameter.IsOutput ? ParameterDirection.InputOutput : ParameterDirection.Input,
                    };
                    // An OUT parameter has no incoming value; its input is NULL by definition.
                    if (Parameter(parameter.Name) is { } value && value is not DBNull) argument.Value = value;
                    command.Parameters.Add(argument);
                }
                // The schema is the current database: the driver looks the routine and its
                // parameters up by the plain name in CommandText.
                command.CommandText = SqlIdent.Quote(entry.ActualName);
                if (entry.ActualObjectType == "PROCEDURE")
                {
                    // The driver rewrites the call to hand back OUT and INOUT values itself.
                    command.CommandType = CommandType.StoredProcedure;
                }
                else
                {
                    command.CommandType = CommandType.Text;
                    command.CommandText = $"SELECT {command.CommandText}({string.Join(", ", entry.Parameters.Select(_ => "?"))}) AS result";
                }

                await using (var reader = await command.ExecuteReaderAsync(token))
                {
                    do
                    {
                        // A statement that selects nothing still comes back as a result set without columns.
                        if (reader.FieldCount > 0) RecordLiveTable(tables, await ReadTableAsync(reader, token, EffectiveMaxResultRows));
                    } while (await reader.NextResultAsync(token));
                }

                // Output values are available once the statement has been read to its end.
                foreach (var parameter in entry.Parameters.Where(parameter => parameter.IsOutput))
                {
                    var value = command.Parameters[parameter.Name]!.Value;
                    outputs.Add((parameter.Name, value is DBNull ? null : value));
                }
            }

            if (entry.IsLockless && target.State == ConnectionState.Open)
            {
                try { await TargetAsync("DO RELEASE_LOCK(CONCAT('dbxdbg.', @__dbx_dbg_sid, '.', @__dbx_dbg_lock))", CancellationToken.None); } catch { }
            }

            if (_options.RollbackOnFinish && target.State == ConnectionState.Open)
            {
                await TargetAsync("ROLLBACK", CancellationToken.None);
                rolledBack = true;
            }

            return new SessionResult(SessionOutcome.Finished, null, null, null, tables, outputs)
            {
                RolledBack = rolledBack,
                ElapsedMs = ComputeActiveElapsedMs(callStartTicks),
            };
        }
        catch (Exception) when (StopRequested || token.IsCancellationRequested)
        {
            // The debugger ended the session; preserve any intermediate result sets already streamed.
            return new SessionResult(SessionOutcome.Stopped, null, null, null, tables, outputs)
            {
                RolledBack = _options.RollbackOnFinish,
                ElapsedMs = ComputeActiveElapsedMs(callStartTicks),
            };
        }
        catch (MySqlException error)
        {
            if (entry.IsLockless && target.State == ConnectionState.Open)
            {
                try { await TargetAsync("DO RELEASE_LOCK(CONCAT('dbxdbg.', @__dbx_dbg_sid, '.', @__dbx_dbg_lock))", CancellationToken.None); } catch { }
            }
            if (_options.RollbackOnFinish && target.State == ConnectionState.Open)
            {
                try { await TargetAsync("ROLLBACK", CancellationToken.None); rolledBack = true; } catch { }
            }
            return new SessionResult(SessionOutcome.Failed, error.Number, error.SqlState, error.Message, tables, outputs)
            {
                RolledBack = rolledBack,
                ElapsedMs = ComputeActiveElapsedMs(callStartTicks),
            };
        }
        catch (Exception error)
        {
            // Never throw from here: the loop relies on this task for how the routine ended.
            _log.Error($"Session {Id}: the call of the routine failed unexpectedly", error);
            if (entry.IsLockless && target.State == ConnectionState.Open)
            {
                try { await TargetAsync("DO RELEASE_LOCK(CONCAT('dbxdbg.', @__dbx_dbg_sid, '.', @__dbx_dbg_lock))", CancellationToken.None); } catch { }
            }
            if (_options.RollbackOnFinish && target.State == ConnectionState.Open)
            {
                try { await TargetAsync("ROLLBACK", CancellationToken.None); rolledBack = true; } catch { }
            }
            return new SessionResult(SessionOutcome.Failed, null, null, error.Message, tables, outputs)
            {
                RolledBack = rolledBack,
                ElapsedMs = ComputeActiveElapsedMs(callStartTicks),
            };
        }
    }

    private async Task<bool> TakeLockAsync(MySqlConnection connection, string name, CancellationToken token)
    {
        await using var command = Command(connection);
        command.CommandText = "SELECT GET_LOCK(?name, 0)";
        command.Parameters.AddWithValue("name", name);
        return Convert.ToInt32(await command.ExecuteScalarAsync(token), CultureInfo.InvariantCulture) == 1;
    }

    private void RecordLiveTable(List<ResultTable> tables, ResultTable table)
    {
        tables.Add(table);
        lock (_gate) _liveTables.Add(table);
        Signal();
    }

    private static async Task<ResultTable> ReadTableAsync(MySqlDataReader reader, CancellationToken token, int maxRows = DefaultMaxResultRows)
    {
        var columns = new string[reader.FieldCount];
        for (var index = 0; index < columns.Length; index++) columns[index] = reader.GetName(index);

        var rows = new List<IReadOnlyList<object?>>();
        var truncated = false;
        while (await reader.ReadAsync(token))
        {
            if (rows.Count == maxRows)
            {
                truncated = true;
                continue;
            }
            var row = new object?[columns.Length];
            for (var index = 0; index < columns.Length; index++) row[index] = reader.IsDBNull(index) ? null : reader.GetValue(index);
            rows.Add(row);
        }
        return new ResultTable(columns, rows, truncated);
    }

    /// <summary>The stack and the variables of every captured frame, read while the target is stopped.</summary>
    private async Task<Pause> ReadPauseAsync(CancellationToken token)
    {
        var enriched = await ReadTableStackFramesAsync(token);
        if (enriched.Count == 0) throw RpcError.Plugin(ErrorKinds.Internal, "The routine stopped without reporting where.");
        var (rowCount, foundRows, lastInsertId) = await TryReadTargetCountersAsync(token);
        Volatile.Write(ref _currentLocklessDepth, 0);
        return new Pause(enriched, enriched[0].Variables ?? [], RowCount: rowCount, FoundRows: foundRows, LastInsertId: lastInsertId);
    }

    private async Task<List<Frame>> ReadTableStackFramesAsync(CancellationToken token)
    {
        var units = Units.ToDictionary(unit => unit.Id);
        var stack = new List<Frame>();
        await using (var command = Command(_control!))
        {
            // Deepest first: that is where execution is about to continue.
            command.CommandText = $"SELECT depth, unit, stmt, is_error, error_code, sql_state, message FROM {Engine}.dbg_frame WHERE sid = ?sid ORDER BY depth DESC";
            command.Parameters.AddWithValue("sid", Id);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                var unitId = reader.GetInt32(1);
                if (!units.TryGetValue(unitId, out var unit)) continue;
                stack.Add(new Frame(
                    reader.GetInt32(0),
                    unit,
                    reader.GetInt32(2),
                    reader.GetInt32(3) != 0,
                    reader.IsDBNull(4) ? null : reader.GetInt32(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6)));
            }
        }
        if (stack.Count == 0) return [];

        var byDepth = new Dictionary<int, List<(string Name, byte[]? Value)>>();
        await using (var command = Command(_control!))
        {
            command.CommandText = $"SELECT depth, name, value FROM {Engine}.dbg_variable WHERE sid = ?sid ORDER BY depth DESC, seq";
            command.Parameters.AddWithValue("sid", Id);
            await using var reader = await command.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                var depth = reader.GetInt32(0);
                var name = reader.GetString(1);
                var value = reader.IsDBNull(2) ? null : reader.GetValue(2) switch
                {
                    byte[] bytes => bytes,
                    string text => Encoding.UTF8.GetBytes(text),
                    var other => Encoding.UTF8.GetBytes(other.ToString() ?? string.Empty),
                };
                if (!byDepth.TryGetValue(depth, out var list)) byDepth[depth] = list = [];
                list.Add((name, value));
            }
        }

        var enriched = new List<Frame>(stack.Count);
        foreach (var frame in stack)
        {
            var types = frame.Unit.Scope.TryGetValue(frame.StatementId, out var scope)
                ? scope.ToDictionary(variable => variable.Name, variable => variable.TypeName, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var rawVars = byDepth.GetValueOrDefault(frame.Depth) ?? [];
            var frameVars = rawVars
                .Select(entry => new VariableValue(
                    entry.Name,
                    entry.Name.StartsWith('@') ? "@user" : (types.GetValueOrDefault(entry.Name) ?? string.Empty),
                    entry.Value))
                .ToArray();
            enriched.Add(frame with { Variables = frameVars });
        }
        return enriched;
    }

    private async Task<(long? RowCount, long? FoundRows, long? LastInsertId)> TryReadTargetCountersAsync(CancellationToken token)
    {
        if (_targetId is not { } targetId || _canReadPerfSchema == false) return (null, null, null);
        try
        {
            long? rc = null;
            long? fr = null;
            long? lid = null;
            await using var cmd = Command(_control!);
            cmd.CommandText =
                "SELECT uv.VARIABLE_NAME, uv.VARIABLE_VALUE " +
                "FROM performance_schema.user_variables_by_thread uv " +
                "JOIN performance_schema.threads t ON t.THREAD_ID = uv.THREAD_ID " +
                "WHERE t.PROCESSLIST_ID = ?pid AND uv.VARIABLE_NAME IN ('__dbx_dbg_rc', '__dbx_dbg_fr', '__dbx_dbg_lid')";
            cmd.Parameters.AddWithValue("pid", targetId);
            await using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                if (reader.IsDBNull(1)) continue;
                var name = reader.GetString(0);
                var raw = reader.GetValue(1) switch
                {
                    byte[] bytes => Encoding.UTF8.GetString(bytes),
                    var other => other.ToString() ?? string.Empty,
                };
                if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num))
                {
                    if (name.Equals("__dbx_dbg_rc", StringComparison.OrdinalIgnoreCase)) rc = num;
                    else if (name.Equals("__dbx_dbg_fr", StringComparison.OrdinalIgnoreCase)) fr = num;
                    else if (name.Equals("__dbx_dbg_lid", StringComparison.OrdinalIgnoreCase)) lid = num;
                }
            }
            _canReadPerfSchema = true;
            return (rc, fr, lid);
        }
        catch (MySqlException)
        {
            _canReadPerfSchema = false;
            return (null, null, null);
        }
    }

    private async Task WriteUnitsBatchAsync(MySqlConnection connection, IReadOnlyList<Unit> units, CancellationToken token)
    {
        if (units.Count == 0) return;
        var sql = new StringBuilder();
        sql.Append($"REPLACE INTO {Engine}.dbg_unit (sid, unit, object_type, object_schema, object_name) VALUES ");
        await using var cmd = Command(connection);
        cmd.Parameters.AddWithValue("sid", Id);
        for (var i = 0; i < units.Count; i++)
        {
            var u = units[i];
            if (i > 0) sql.Append(',');
            var p = i.ToString(CultureInfo.InvariantCulture);
            sql.Append($"(?sid,?u{p},?t{p},?s{p},?n{p})");
            cmd.Parameters.AddWithValue($"u{p}", u.Id);
            cmd.Parameters.AddWithValue($"t{p}", u.ObjectType);
            cmd.Parameters.AddWithValue($"s{p}", u.Schema);
            cmd.Parameters.AddWithValue($"n{p}", u.Name);
        }
        cmd.CommandText = sql.ToString();
        await cmd.ExecuteNonQueryAsync(token);
    }

    private async Task WriteBreakpointsAsync(MySqlConnection connection, CancellationToken token)
    {
        await ExecuteAsync(connection, "DELETE FROM {E}.dbg_breakpoint WHERE sid = ?sid", token);
        List<SessionBreakpoint> breakpoints;
        lock (_gate) breakpoints = _breakpoints.Values.ToList();
        if (breakpoints.Count == 0) return;

        var sql = new StringBuilder();
        sql.Append($"INSERT IGNORE INTO {Engine}.dbg_breakpoint (sid, unit, stmt, enabled) VALUES ");
        await using var cmd = Command(connection);
        cmd.Parameters.AddWithValue("sid", Id);
        for (var i = 0; i < breakpoints.Count; i++)
        {
            var bp = breakpoints[i];
            if (i > 0) sql.Append(',');
            var p = i.ToString(CultureInfo.InvariantCulture);
            sql.Append($"(?sid,?u{p},?st{p},?en{p})");
            cmd.Parameters.AddWithValue($"u{p}", bp.Unit);
            cmd.Parameters.AddWithValue($"st{p}", bp.Statement);
            cmd.Parameters.AddWithValue($"en{p}", bp.Enabled ? 1 : 0);
        }
        cmd.CommandText = sql.ToString();
        await cmd.ExecuteNonQueryAsync(token);
    }

    /// <summary>Writes the breakpoints to the server. Called after they were changed while the session runs.</summary>
    public Task ApplyBreakpointsAsync(CancellationToken token) => WriteBreakpointsToAdminAsync(token);

    /// <summary>
    /// Writes the breakpoints from the session's admin connection, one write at a time: a
    /// request and the loop may both have one to make. Before the admin connection exists
    /// there is nothing to write with; the breakpoints are written when the session starts.
    /// </summary>
    private async Task WriteBreakpointsToAdminAsync(CancellationToken token)
    {
        var admin = _admin;
        if (admin is null) return;
        await _adminGate.WaitAsync(token);
        try
        {
            await WriteBreakpointsAsync(admin, token);
            if (HasLocklessUnits)
                await SyncLocklessBreakpointLocksLockedAsync(admin, token);
        }
        finally
        {
            _adminGate.Release();
        }
    }

    private async Task SyncLocklessLocksAsync(StepRequest request, int currentLocklessDepth, CancellationToken token)
    {
        var admin = _admin;
        if (admin is null) return;
        await _adminGate.WaitAsync(token);
        try
        {
            await SyncLocklessLocksLockedAsync(admin, request, token, currentLocklessDepth);
        }
        finally
        {
            _adminGate.Release();
        }
    }

    private async Task SyncLocklessLocksLockedAsync(MySqlConnection admin, StepRequest request, CancellationToken token, int currentLocklessDepth = 0)
    {
        var desired = CollectDesiredLocklessBreakpointLocks();
        if (PauseOnCaughtError)
            desired.Add(LocklessPauseErrorLock);
        if (_hasLocklessOverride)
            desired.Add(LocklessOverrideLock);

        switch (request.Mode)
        {
            case StepMode.Into:
                desired.Add(LocklessStepLock);
                break;
            case StepMode.Over:
                if (currentLocklessDepth > 0)
                {
                    for (var d = 1; d <= currentLocklessDepth; d++)
                        desired.Add(LocklessDepthLock(d));
                }
                else
                {
                    desired.Add(LocklessStepLock);
                }
                break;
            case StepMode.Out:
                for (var d = 1; d < currentLocklessDepth; d++)
                    desired.Add(LocklessDepthLock(d));
                break;
            case StepMode.RunTo:
                desired.Add(LocklessBpLock(request.Unit, request.Statement));
                break;
        }

        await ApplyAdminLocksLockedAsync(admin, desired, token);
    }

    private async Task SyncLocklessBreakpointLocksLockedAsync(MySqlConnection admin, CancellationToken token)
    {
        var desired = CollectDesiredLocklessBreakpointLocks();
        if (PauseOnCaughtError)
            desired.Add(LocklessPauseErrorLock);
        if (_hasLocklessOverride)
            desired.Add(LocklessOverrideLock);
        if (_adminLocks.Contains(LocklessStepLock))
            desired.Add(LocklessStepLock);
        foreach (var existing in _adminLocks)
        {
            if (existing.StartsWith($"dbxdbg.{Id}.fn.d.", StringComparison.Ordinal))
                desired.Add(existing);
        }
        await ApplyAdminLocksLockedAsync(admin, desired, token);
    }

    private HashSet<string> CollectDesiredLocklessBreakpointLocks()
    {
        var desired = new HashSet<string>(StringComparer.Ordinal);
        lock (_gate)
        {
            var locklessIds = _units.Where(u => u.IsLockless).Select(u => u.Id).ToHashSet();
            foreach (var bp in _breakpoints.Values)
            {
                if (bp.Enabled && locklessIds.Contains(bp.Unit))
                    desired.Add(LocklessBpLock(bp.Unit, bp.Statement));
            }
        }
        return desired;
    }

    private async Task AcquireAdminLockLockedAsync(MySqlConnection admin, string lockName, CancellationToken token)
    {
        if (!_adminLocks.Add(lockName)) return;
        await using var cmd = Command(admin);
        cmd.CommandText = "SELECT GET_LOCK(?name, 0)";
        cmd.Parameters.AddWithValue("name", lockName);
        _ = await cmd.ExecuteScalarAsync(token);
    }

    private async Task ReleaseAdminLockLockedAsync(MySqlConnection admin, string lockName, CancellationToken token)
    {
        if (!_adminLocks.Remove(lockName)) return;
        await using var rel = Command(admin);
        rel.CommandText = "DO RELEASE_LOCK(?name)";
        rel.Parameters.AddWithValue("name", lockName);
        await rel.ExecuteNonQueryAsync(token);
    }

    private async Task ApplyAdminLocksLockedAsync(MySqlConnection admin, HashSet<string> desired, CancellationToken token)
    {
        foreach (var existing in _adminLocks.ToArray())
        {
            if (desired.Contains(existing)) continue;
            await ReleaseAdminLockLockedAsync(admin, existing, token);
        }
        foreach (var needed in desired)
        {
            await AcquireAdminLockLockedAsync(admin, needed, token);
        }
    }

    /// <summary>
    /// Reads the stopped position, error details, and variable values of a lockless Stored Function
    /// or Trigger from <c>performance_schema.user_variables_by_thread</c>, touching zero locked tables.
    /// In mixed sessions (procedure/script calling a function or firing a trigger), merges the caller's
    /// stack frames underneath so the full call stack and parent frame variables are visible.
    /// </summary>
    private async Task<(int State, Pause? Pause)> ReadLocklessStateAndPauseAsync(bool includeParentStack, CancellationToken token)
    {
        if (_targetId is not { } targetId) return (0, null);
        var userVars = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
        try
        {
            await using var cmd = Command(_control!);
            cmd.CommandText =
                "SELECT uv.VARIABLE_NAME, uv.VARIABLE_VALUE " +
                "FROM performance_schema.user_variables_by_thread uv " +
                "JOIN performance_schema.threads t ON t.THREAD_ID = uv.THREAD_ID " +
                "WHERE t.PROCESSLIST_ID = ?pid AND uv.VARIABLE_NAME LIKE '__dbx_dbg_%'";
            cmd.Parameters.AddWithValue("pid", targetId);
            await using var reader = await cmd.ExecuteReaderAsync(token);
            while (await reader.ReadAsync(token))
            {
                var name = reader.GetString(0);
                byte[]? val = reader.IsDBNull(1) ? null : reader.GetValue(1) switch
                {
                    byte[] bytes => bytes,
                    string text => Encoding.UTF8.GetBytes(text),
                    var other => Encoding.UTF8.GetBytes(other.ToString() ?? string.Empty),
                };
                userVars[name] = val;
            }
            _canReadPerfSchema = true;
        }
        catch (MySqlException error)
        {
            _canReadPerfSchema = false;
            if (!includeParentStack)
            {
                throw RpcError.Plugin(ErrorKinds.Unsupported,
                    $"Stepping inside Stored Functions and Triggers requires SELECT privilege on performance_schema.user_variables_by_thread and performance_schema.threads: {error.Message}");
            }
            return (0, null);
        }

        string? VarText(string key) => userVars.TryGetValue(key, out var bytes) && bytes is not null
            ? Encoding.UTF8.GetString(bytes)
            : null;

        long? VarLong(string key) =>
            long.TryParse(VarText(key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

        var stateText = VarText("__dbx_dbg_fn_state");
        if (!int.TryParse(stateText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var state) || state != 2)
            return (state, null);

        var posText = VarText("__dbx_dbg_fn_pos");
        if (string.IsNullOrEmpty(posText)) return (state, null);
        var parts = posText.Split(':');
        if (parts.Length != 2
            || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var unitId)
            || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var stmtId))
            return (state, null);

        var units = Units.ToDictionary(u => u.Id);
        if (!units.TryGetValue(unitId, out var unit)) return (state, null);

        var isError = false;
        int? errorCode = null;
        string? sqlState = null;
        string? errMessage = null;
        var errText = VarText("__dbx_dbg_fn_err");
        if (!string.IsNullOrEmpty(errText))
        {
            var errParts = errText.Split('|', 3);
            isError = true;
            if (errParts.Length >= 1 && int.TryParse(errParts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var code))
                errorCode = code;
            if (errParts.Length >= 2 && errParts[1].Length > 0)
                sqlState = errParts[1];
            if (errParts.Length >= 3)
                errMessage = errParts[2];
        }

        var types = unit.Scope.TryGetValue(stmtId, out var scope)
            ? scope.ToDictionary(v => v.Name, v => v.TypeName, StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var varNames = unit.LocklessVarNames.TryGetValue(stmtId, out var ordered) ? ordered : [];
        var frameVars = new List<VariableValue>(varNames.Count);
        for (var i = 0; i < varNames.Count; i++)
        {
            var varName = varNames[i];
            userVars.TryGetValue($"__dbx_dbg_fv_{i}", out var rawBytes);
            var typeName = varName.StartsWith('@')
                ? "@user"
                : varName.StartsWith("NEW.", StringComparison.OrdinalIgnoreCase) || varName.StartsWith("OLD.", StringComparison.OrdinalIgnoreCase)
                    ? "row"
                    : (types.GetValueOrDefault(varName) ?? string.Empty);
            frameVars.Add(new VariableValue(varName, typeName, rawBytes));
        }

        // Clear the override flag once we have reached a new pause (previous overrides have been consumed).
        _hasLocklessOverride = false;

        var locklessFrames = new List<(int Ld, Unit Unit, int StmtId)>();
        var stackStr = VarText("__dbx_dbg_fn_stack");
        if (!string.IsNullOrWhiteSpace(stackStr))
        {
            foreach (var entryStr in stackStr.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var p = entryStr.Split(':');
                if (p.Length == 3
                    && int.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var fLd)
                    && int.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var fUnitId)
                    && int.TryParse(p[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var fStmtId)
                    && units.TryGetValue(fUnitId, out var fUnit))
                {
                    locklessFrames.Add((fLd, fUnit, fStmtId));
                }
            }
        }
        if (locklessFrames.Count == 0 || locklessFrames[^1].Unit.Id != unit.Id || locklessFrames[^1].StmtId != stmtId)
        {
            var topLd = (int)Math.Max(1, VarLong("__dbx_dbg_ld") ?? (locklessFrames.Count + 1));
            if (locklessFrames.Count > 0 && locklessFrames[^1].Ld == topLd)
                locklessFrames[^1] = (topLd, unit, stmtId);
            else
                locklessFrames.Add((topLd, unit, stmtId));
        }
        var currentLd = locklessFrames[^1].Ld;
        Volatile.Write(ref _currentLocklessDepth, currentLd);

        var parentFrames = new List<Frame>();
        var baseDepth = 0;
        if (includeParentStack)
        {
            try
            {
                parentFrames = await ReadTableStackFramesAsync(token);
                if (parentFrames.Count > 0)
                {
                    var callerUnit = VarLong("__dbx_dbg_u");
                    var callerStmt = VarLong("__dbx_dbg_s");
                    if (callerUnit is { } cu && callerStmt is { } cs && parentFrames[0].Unit.Id == (int)cu)
                    {
                        parentFrames[0] = parentFrames[0] with { StatementId = (int)cs };
                    }
                    baseDepth = parentFrames[0].Depth;
                }
            }
            catch (MySqlException)
            {
                // Fall back to lockless frames alone if parent stack tables cannot be read right now.
            }
        }

        // Cache live variables for this lockless frame depth so outer lockless frames retain snapshots
        // when stepping into nested Stored Functions / Triggers.
        lock (_gate)
        {
            foreach (var key in _locklessFrameVars.Keys.Where(k => k.Depth > currentLd).ToList())
                _locklessFrameVars.Remove(key);
            _locklessFrameVars[(currentLd, unit.Id)] = frameVars;
        }

        // Build full merged stack: innermost lockless frame first, then outer lockless frames, then table frames.
        var stack = new List<Frame>(locklessFrames.Count + parentFrames.Count);
        for (var i = locklessFrames.Count - 1; i >= 0; i--)
        {
            var lf = locklessFrames[i];
            var isTop = i == locklessFrames.Count - 1;
            IReadOnlyList<VariableValue>? cachedVars = null;
            if (!isTop)
            {
                lock (_gate) _locklessFrameVars.TryGetValue((lf.Ld, lf.Unit.Id), out cachedVars);
            }
            stack.Add(new Frame(
                baseDepth + lf.Ld,
                lf.Unit,
                lf.StmtId,
                isTop && isError,
                isTop ? errorCode : null,
                isTop ? sqlState : null,
                isTop ? errMessage : null,
                isTop ? frameVars : cachedVars));
        }
        stack.AddRange(parentFrames);

        return (state, new Pause(
            stack,
            frameVars,
            RowCount: VarLong("__dbx_dbg_rc"),
            FoundRows: VarLong("__dbx_dbg_fr"),
            LastInsertId: VarLong("__dbx_dbg_lid")));
    }

    // ------------------------------------------------------------ direct client-side SQL script session

    private async Task<Pause?> StartDirectScriptAsync(Unit entry, StepRequest initial, CancellationToken token)
    {
        _isDirectScriptSession = true;
        try
        {
            _target = MySqlFactory.Open(_endpoint, entry.Schema);
            await _target.OpenAsync(token);
            await using (var idCmd = Command(_target))
            {
                idCmd.CommandText = "SELECT CONNECTION_ID()";
                _targetId = Convert.ToInt32(await idCmd.ExecuteScalarAsync(token), CultureInfo.InvariantCulture);
            }

            if (StopRequested)
            {
                await CleanupAsync();
                End(SessionResult.Stopped);
                return null;
            }

            lock (_gate)
            {
                if (StopRequested)
                {
                    // Handled below
                }
                else
                {
                    _steering = true;
                    Progress = null;
                    Volatile.Write(ref _loop, Task.Run(() => DirectScriptLoopAsync(entry, initial, token), CancellationToken.None));
                }
            }
            if (StopRequested)
            {
                await CleanupAsync();
                End(SessionResult.Stopped);
                return null;
            }
            Signal();
            return await Volatile.Read(ref _next).Task.WaitAsync(token);
        }
        catch (Exception error)
        {
            bool steering;
            lock (_gate) steering = _steering;
            if (!steering)
            {
                await RestoreAsync();
                await CleanupAsync();
                End(NotStarted(error));
            }
            await _completion.Task;
            throw;
        }
    }

    private async Task DirectScriptLoopAsync(Unit entry, StepRequest initial, CancellationToken token)
    {
        var tables = new List<ResultTable>();
        var callStartTicks = Stopwatch.GetTimestamp();
        var rolledBack = false;
        SessionResult result = SessionResult.Stopped;
        var currentSchema = entry.Schema;
        long? rowCount = null;
        long? foundRows = null;
        long? lastInsertId = null;

        try
        {
            var target = _target!;
            if (!string.IsNullOrEmpty(currentSchema))
                await target.ChangeDatabaseAsync(currentSchema, token);

            if (_options.RollbackOnFinish)
            {
                await TargetAsync("SET autocommit = 0", token);
                await TargetAsync("START TRANSACTION", token);
            }

            if (!string.IsNullOrWhiteSpace(_options.PreambleSql))
            {
                foreach (var preStmt in ExpressionEvaluator.SplitStatements(_options.PreambleSql))
                {
                    await using var pre = Command(target);
                    pre.CommandText = preStmt;
                    await pre.ExecuteNonQueryAsync(token);
                }
            }

            callStartTicks = Stopwatch.GetTimestamp();
            Volatile.Write(ref _runSegmentStartTicks, callStartTicks);

            var statements = entry.DirectStatements;
            var pc = 0;
            var request = initial;
            long lastStepMs = 0;
            var engineInitialized = false;

            while (pc < statements.Count && !StopRequested && !token.IsCancellationRequested)
            {
                var stmt = statements[pc];
                var manualPause = Interlocked.Exchange(ref _pauseRequested, 0) != 0;
                var shouldPause = manualPause || request.Mode switch
                {
                    StepMode.Into or StepMode.Over => true,
                    StepMode.RunTo => request.Unit == entry.Id && request.Statement == stmt.Id,
                    StepMode.SetNext => true,
                    _ => false,
                };

                var vars = await ReadDirectUserVariablesAsync(target, entry.DirectUserVariables, token);
                var frame = new Frame(1, entry, stmt.Id, false, null, null, null, vars);
                var candidatePause = new Pause([frame], vars, StepElapsedMs: lastStepMs, RowCount: rowCount, FoundRows: foundRows, LastInsertId: lastInsertId);

                var wpHit = CheckWatchpoints(candidatePause);
                if (wpHit is not null)
                {
                    candidatePause = candidatePause with { WatchpointHit = wpHit };
                    shouldPause = true;
                    await EmitLogpointIfPresentAsync(candidatePause, target, currentSchema, token);
                }
                else if (manualPause)
                {
                    await EmitLogpointIfPresentAsync(candidatePause, target, currentSchema, token);
                }
                else
                {
                    shouldPause = await EvaluateStopAndLogpointAsync(candidatePause, shouldPause, target, currentSchema, token);
                }

                if (shouldPause)
                {
                    var pauseStartTicks = Stopwatch.GetTimestamp();
                    Volatile.Write(ref _currentPauseStartTicks, pauseStartTicks);
                    Volatile.Write(ref _pause, candidatePause);
                    var resume = _resume = NewTcs<StepRequest>();
                    using var cancel = token.Register(() => resume.TrySetCanceled(token));
                    Interlocked.Exchange(ref _next, NewTcs<Pause?>()).TrySetResult(candidatePause);
                    Signal();

                    request = await resume.Task;
                    var resumeTicks = Stopwatch.GetTimestamp();
                    var activePauseStart = Interlocked.Exchange(ref _currentPauseStartTicks, 0);
                    if (activePauseStart > 0)
                        Interlocked.Add(ref _pausedTotalTicks, Math.Max(0, resumeTicks - activePauseStart));
                    Volatile.Write(ref _resume, null);

                    if (StopRequested || request.IsStop) break;

                    if (request.Mode == StepMode.SetNext && request.Unit == entry.Id)
                    {
                        var targetIdx = -1;
                        for (var i = 0; i < statements.Count; i++)
                        {
                            if (statements[i].Id == request.Statement) { targetIdx = i; break; }
                        }
                        if (targetIdx >= 0)
                        {
                            pc = targetIdx;
                            lastStepMs = 0;
                            continue;
                        }
                    }
                }

                // If user pressed Step Into on a CALL / function / DML statement, attempt on-demand
                // server-side instrumentation so they can step into the routine seamlessly!
                var steppedIntoServerRoutine = false;
                if (request.Mode == StepMode.Into
                    && (entry.CallTargets.ContainsKey(stmt.Id)
                        || entry.FunctionCalls.ContainsKey(stmt.Id)
                        || entry.DmlTargets.ContainsKey(stmt.Id)))
                {
                    if (!engineInitialized)
                        engineInitialized = await TryInitDirectServerBridgeAsync(target, token);
                    if (engineInitialized)
                    {
                        var beforeCount = Units.Count;
                        if (entry.CallTargets.TryGetValue(stmt.Id, out var callRef))
                            await TryInstrumentCalleeOnDemandAsync("PROCEDURE", callRef.Schema ?? currentSchema, callRef.Name, token);
                        await TryInstrumentFunctionsAndTriggersOnDemandAsync(frame, token);
                        steppedIntoServerRoutine = Units.Count > beforeCount
                            || Units.Any(u => u.Id != entry.Id);
                    }
                }

                var stmtStart = Stopwatch.GetTimestamp();
                try
                {
                    if (steppedIntoServerRoutine && _control is { State: ConnectionState.Open })
                    {
                        var postReq = await RunDirectStatementWithServerSteppingAsync(target, entry, stmt, frame, tables, token);
                        request = postReq.Mode == StepMode.Out ? StepRequest.Over : postReq;
                    }
                    else
                    {
                        await ExecuteDirectStatementAsync(target, stmt.Sql, tables, token);
                    }

                    lastStepMs = Math.Max(0L, (long)Math.Round(Stopwatch.GetElapsedTime(stmtStart, Stopwatch.GetTimestamp()).TotalMilliseconds));
                    RecordTiming(entry.Id, stmt.Id, lastStepMs);

                    // Refresh session counters & current database (in case statement was `USE other_db`).
                    await using (var meta = Command(target))
                    {
                        meta.CommandText = "SELECT ROW_COUNT(), FOUND_ROWS(), LAST_INSERT_ID(), DATABASE()";
                        await using var rdr = await meta.ExecuteReaderAsync(token);
                        if (await rdr.ReadAsync(token))
                        {
                            rowCount = rdr.IsDBNull(0) ? null : Convert.ToInt64(rdr.GetValue(0), CultureInfo.InvariantCulture);
                            foundRows = rdr.IsDBNull(1) ? null : Convert.ToInt64(rdr.GetValue(1), CultureInfo.InvariantCulture);
                            lastInsertId = rdr.IsDBNull(2) ? null : Convert.ToInt64(rdr.GetValue(2), CultureInfo.InvariantCulture);
                            if (!rdr.IsDBNull(3) && rdr.GetString(3) is { Length: > 0 } dbNow)
                                currentSchema = dbNow;
                        }
                    }

                    pc++;
                }
                catch (MySqlException error) when (!StopRequested && !token.IsCancellationRequested)
                {
                    lastStepMs = Math.Max(0L, (long)Math.Round(Stopwatch.GetElapsedTime(stmtStart, Stopwatch.GetTimestamp()).TotalMilliseconds));
                    RecordTiming(entry.Id, stmt.Id, lastStepMs);

                    var errVars = await ReadDirectUserVariablesAsync(target, entry.DirectUserVariables, token);
                    var errFrame = new Frame(1, entry, stmt.Id, true, error.Number, error.SqlState, error.Message, errVars);
                    var errPause = new Pause([errFrame], errVars, StepElapsedMs: lastStepMs, RowCount: rowCount, FoundRows: foundRows, LastInsertId: lastInsertId);

                    var pauseStartTicks = Stopwatch.GetTimestamp();
                    Volatile.Write(ref _currentPauseStartTicks, pauseStartTicks);
                    Volatile.Write(ref _pause, errPause);
                    var resume = _resume = NewTcs<StepRequest>();
                    using var cancel = token.Register(() => resume.TrySetCanceled(token));
                    Interlocked.Exchange(ref _next, NewTcs<Pause?>()).TrySetResult(errPause);
                    Signal();

                    var afterErr = await resume.Task;
                    var resumeTicks = Stopwatch.GetTimestamp();
                    var activePauseStart = Interlocked.Exchange(ref _currentPauseStartTicks, 0);
                    if (activePauseStart > 0)
                        Interlocked.Add(ref _pausedTotalTicks, Math.Max(0, resumeTicks - activePauseStart));
                    Volatile.Write(ref _resume, null);

                    if (StopRequested || afterErr.IsStop) break;
                    if (afterErr.Mode == StepMode.SetNext && afterErr.Unit == entry.Id)
                    {
                        var targetIdx = -1;
                        for (var i = 0; i < statements.Count; i++)
                        {
                            if (statements[i].Id == afterErr.Statement) { targetIdx = i; break; }
                        }
                        if (targetIdx >= 0)
                        {
                            pc = targetIdx;
                            request = StepRequest.Into;
                            continue;
                        }
                    }

                    if (_options.RollbackOnFinish && target.State == ConnectionState.Open)
                    {
                        try { await TargetAsync("ROLLBACK", CancellationToken.None); rolledBack = true; } catch { }
                    }
                    result = new SessionResult(SessionOutcome.Failed, error.Number, error.SqlState, error.Message, tables, [])
                    {
                        RolledBack = rolledBack,
                        ElapsedMs = ComputeActiveElapsedMs(callStartTicks),
                    };
                    goto finishDirect;
                }
            }

            if (StopRequested || token.IsCancellationRequested)
            {
                result = new SessionResult(SessionOutcome.Stopped, null, null, null, tables, [])
                {
                    RolledBack = _options.RollbackOnFinish,
                    ElapsedMs = ComputeActiveElapsedMs(callStartTicks),
                };
            }
            else
            {
                if (_options.RollbackOnFinish && _target is { State: ConnectionState.Open })
                {
                    await TargetAsync("ROLLBACK", CancellationToken.None);
                    rolledBack = true;
                }
                result = new SessionResult(SessionOutcome.Finished, null, null, null, tables, [])
                {
                    RolledBack = rolledBack,
                    ElapsedMs = ComputeActiveElapsedMs(callStartTicks),
                };
            }
        }
        catch (Exception error)
        {
            if (StopRequested || token.IsCancellationRequested)
            {
                result = new SessionResult(SessionOutcome.Stopped, null, null, null, tables, [])
                {
                    RolledBack = _options.RollbackOnFinish,
                    ElapsedMs = ComputeActiveElapsedMs(callStartTicks),
                };
            }
            else
            {
                _log.Error($"Session {Id}: direct SQL script failed unexpectedly", error);
                result = new SessionResult(SessionOutcome.Failed, null, null, error.Message, tables, [])
                {
                    RolledBack = rolledBack,
                    ElapsedMs = ComputeActiveElapsedMs(callStartTicks),
                };
            }
        }

    finishDirect:
        try
        {
            await RestoreAsync();
            await CleanupAsync();
        }
        catch (Exception error)
        {
            _log.Error($"Session {Id}: could not tidy up after direct script", error);
        }
        finally
        {
            End(result);
        }
    }

    private async Task<IReadOnlyList<VariableValue>> ReadDirectUserVariablesAsync(
        MySqlConnection target, IReadOnlyList<UserVariableRef> refs, CancellationToken token)
    {
        if (refs.Count == 0) return [];
        await _directTargetGate.WaitAsync(token);
        try
        {
            var selectExprs = string.Join(", ", refs.Select(r => r.SqlExpression));
            await using var cmd = Command(target);
            cmd.CommandText = $"SELECT {selectExprs}";
            await using var reader = await cmd.ExecuteReaderAsync(token);
            if (!await reader.ReadAsync(token)) return [];
            var result = new List<VariableValue>(refs.Count);
            for (var i = 0; i < refs.Count; i++)
            {
                byte[]? bytes = reader.IsDBNull(i) ? null : reader.GetValue(i) switch
                {
                    byte[] raw => raw,
                    var other => Encoding.UTF8.GetBytes(MySqlText.Of(other) ?? string.Empty),
                };
                result.Add(new VariableValue(refs[i].Name, "@user", bytes));
            }
            return result;
        }
        catch (MySqlException)
        {
            return [];
        }
        finally
        {
            _directTargetGate.Release();
        }
    }

    private async Task ExecuteDirectStatementAsync(
        MySqlConnection target, string sql, List<ResultTable> tables, CancellationToken token)
    {
        await using var cmd = Command(target);
        cmd.CommandText = sql;
        await using var reader = await cmd.ExecuteReaderAsync(token);
        do
        {
            if (reader.FieldCount > 0) RecordLiveTable(tables, await ReadTableAsync(reader, token, EffectiveMaxResultRows));
        } while (await reader.NextResultAsync(token));
    }

    private async Task<bool> TryInitDirectServerBridgeAsync(MySqlConnection target, CancellationToken token)
    {
        try
        {
            _control = MySqlFactory.Open(_endpoint);
            await _control.OpenAsync(token);
            await ControlAsync("SET SESSION TRANSACTION ISOLATION LEVEL READ UNCOMMITTED", token);
            if (!await TakeLockAsync(_control, Alive, token)) return false;
            await EnsureEngineAsync(token);
            _usesInnoDbEngine = await EngineInstaller.IsInnoDbRuntimeAsync(_control, _endpoint.EngineSchema, token);
            await RoutineReplacer.RecoverPendingAsync(_endpoint, _log, _control, token);
            if (!await TakeLockAsync(_control, LockB, token)) return false;

            _admin = MySqlFactory.Open(_endpoint);
            await _admin.OpenAsync(token);

            await ControlAsync(
                $"REPLACE INTO {Engine}.dbg_session (sid, state, mode, anchor, unit, stmt, pause_error, park_secs) VALUES (?sid, 1, 1, 1, 0, 0, ?pe, ?park)",
                token, ("sid", Id), ("pe", PauseOnCaughtError ? 1 : 0), ("park", _endpoint.ParkTimeoutSecs));
            await WriteBreakpointsAsync(_control, token);

            await using var setup = Command(target);
            setup.CommandText = "SET @__dbx_dbg_sid = ?sid, @__dbx_dbg_lock = 'a', @__dbx_dbg_d = 0, @__dbx_dbg_w = 0, @__dbx_dbg_ov_seq = 0, @__dbx_dbg_fn_ov_seq = 0, @__dbx_dbg_ld = 0, @__dbx_dbg_fn_stack = '', @__dbx_dbg_park = ?park, @__dbx_dbg_fn_state = 1, @__dbx_dbg_fn_err = NULL; SELECT GET_LOCK(?lockA, 0);";
            setup.Parameters.AddWithValue("sid", Id);
            setup.Parameters.AddWithValue("park", _endpoint.ParkTimeoutSecs);
            setup.Parameters.AddWithValue("lockA", LockA);
            _ = await setup.ExecuteScalarAsync(token);
            return true;
        }
        catch (Exception error)
        {
            _log.Warn($"Session {Id}: direct script could not initialize server-side callee stepping: {error.Message}");
            return false;
        }
    }

    private async Task<StepRequest> RunDirectStatementWithServerSteppingAsync(
        MySqlConnection target, Unit scriptUnit, DirectScriptStatement stmt, Frame scriptFrame, List<ResultTable> tables, CancellationToken token)
    {
        await ControlAsync(
            "UPDATE {E}.dbg_session SET mode = 1, anchor = 1, unit = 0, stmt = 0 WHERE sid = ?sid",
            token);
        if (HasLocklessUnits)
            await SyncLocklessLocksAsync(StepRequest.Into, currentLocklessDepth: 0, token);

        var targetLock = LockA;
        var lastReq = StepRequest.Into;
        var lastAnchor = 1;
        var execTask = ExecuteDirectStatementAsync(target, stmt.Sql, tables, token);

        while (true)
        {
            if (execTask.IsCompleted) break;
            var got = Convert.ToInt32(
                await ControlScalarAsync($"SELECT GET_LOCK('{targetLock}', 1)", token), CultureInfo.InvariantCulture) == 1;
            if (StopRequested) break;
            if (!got)
            {
                if (execTask.IsCompleted) break;
                continue;
            }
            if (execTask.IsCompleted)
            {
                await ControlAsync($"DO RELEASE_LOCK('{targetLock}')", token);
                break;
            }

            Pause? pause = null;
            if (HasLocklessUnits)
            {
                var (fnState, fnPause) = await ReadLocklessStateAndPauseAsync(includeParentStack: true, token);
                if (fnState == 2 && fnPause is not null) pause = fnPause;
            }
            if (pause is null)
            {
                var state = await ControlScalarAsync("SELECT state FROM {E}.dbg_target_state WHERE sid = ?sid", token);
                if (state is null || Convert.ToInt32(state, CultureInfo.InvariantCulture) != 2)
                {
                    await ControlAsync($"DO RELEASE_LOCK('{targetLock}')", token);
                    break;
                }
                pause = await ReadPauseAsync(token);
            }

            // Append the direct script frame at the bottom of the stack so the caller context is visible.
            var mergedStack = pause.Stack.Select(f => f with { Depth = f.Depth + 1 }).Append(scriptFrame).ToArray();
            pause = pause with { Stack = mergedStack };

            var pauseStartTicks = Stopwatch.GetTimestamp();
            Volatile.Write(ref _currentPauseStartTicks, pauseStartTicks);
            Volatile.Write(ref _pause, pause);
            var resume = _resume = NewTcs<StepRequest>();
            using var cancel = token.Register(() => resume.TrySetCanceled(token));
            Interlocked.Exchange(ref _next, NewTcs<Pause?>()).TrySetResult(pause);
            Signal();

            var endedFirst = (await Task.WhenAny(resume.Task, execTask)) != resume.Task;
            var resumeTicks = Stopwatch.GetTimestamp();
            var activePauseStart = Interlocked.Exchange(ref _currentPauseStartTicks, 0);
            if (activePauseStart > 0)
                Interlocked.Add(ref _pausedTotalTicks, Math.Max(0, resumeTicks - activePauseStart));
            var req = endedFirst ? StepRequest.Stop : await resume.Task;
            Volatile.Write(ref _resume, null);
            if (StopRequested || req.IsStop || endedFirst) break;

            if (req.Mode == StepMode.Into && !pause.Top.IsError)
            {
                if (!pause.Top.Unit.IsLockless
                    && pause.Top.Unit.CallTargets.TryGetValue(pause.Top.StatementId, out var callTarget))
                {
                    await TryInstrumentCalleeOnDemandAsync("PROCEDURE", callTarget.Schema ?? pause.Top.Unit.Schema, callTarget.Name, token);
                }
                await TryInstrumentFunctionsAndTriggersOnDemandAsync(pause.Top, token);
            }

            lastReq = req;
            var topDepth = Math.Max(1, pause.Top.Depth - 1);
            lastAnchor = req.Mode == StepMode.Into ? topDepth + 1 : topDepth;
            await ApplyResumeStateAsync(scriptUnit, pause with { Stack = pause.Stack.Where(f => !f.Unit.IsDirectScript).Select(f => f with { Depth = Math.Max(1, f.Depth - 1) }).ToArray() }, req, lastAnchor, token);

            var otherLock = targetLock == LockA ? LockB : LockA;
            await ControlAsync($"DO RELEASE_LOCK('{otherLock}')", token);
            targetLock = otherLock;
        }

        await execTask;
        // Re-ensure target holds LockA cleanly for any subsequent CALL in the direct script.
        if (targetLock != LockA)
        {
            await ControlAsync($"DO RELEASE_LOCK('{LockA}')", token);
            await using var relock = Command(target);
            relock.CommandText = "DO RELEASE_LOCK(?lockB); SELECT GET_LOCK(?lockA, 5); SET @__dbx_dbg_lock = 'a';";
            relock.Parameters.AddWithValue("lockB", LockB);
            relock.Parameters.AddWithValue("lockA", LockA);
            _ = await relock.ExecuteScalarAsync(token);
            _ = await TakeLockAsync(_control!, LockB, token);
        }
        return lastReq;
    }

    // ------------------------------------------------------------ end of session

    /// <summary>Gives up every lock and removes the session's rows, then closes the connections.</summary>
    private async Task CleanupAsync()
    {
        try
        {
            if (_control is { State: ConnectionState.Open })
            {
                foreach (var table in new[] { "dbg_frame", "dbg_variable", "dbg_override", "dbg_lockless_override", "dbg_eval_req", "dbg_eval_res", "dbg_breakpoint", "dbg_unit", "dbg_target_state", "dbg_session" })
                    await ControlAsync($"DELETE FROM {Engine}.{table} WHERE sid = ?sid", CancellationToken.None);
                foreach (var name in new[] { LockA, LockB, Alive, ClaimLock })
                    await ControlAsync($"DO RELEASE_LOCK('{name}')", CancellationToken.None);
            }
        }
        catch (Exception error)
        {
            _log.Warn($"Session {Id}: could not tidy up on the server: {error.Message}");
        }
        finally
        {
            await DropTargetAsync();
            await DisposeAsync(_eval);
            await DisposeAsync(_admin);
            await DisposeAsync(_control);
            _eval = null;
            _admin = null;
            _control = null;
        }
    }

    private async Task DropTargetAsync()
    {
        var target = _target;
        _target = null;
        await DisposeAsync(target);
    }

    private static async Task DisposeAsync(MySqlConnection? connection)
    {
        if (connection is null) return;
        try
        {
            await connection.DisposeAsync();
        }
        catch (Exception)
        {
            // The connection is being thrown away; nothing can be done with an error here.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_started) await StopAsync();
    }

    // ------------------------------------------------------------ command helpers

    private object? Parameter(string name)
    {
        lock (_gate) return _parameters.GetValueOrDefault(name) ?? DBNull.Value;
    }

    private static MySqlCommand Command(MySqlConnection connection) => new() { Connection = connection, CommandTimeout = 0 };

    private async Task ControlAsync(string sql, CancellationToken token, params (string Name, object Value)[] parameters) =>
        await ExecuteAsync(_control!, sql, token, parameters);

    private async Task TargetAsync(string sql, CancellationToken token, params (string Name, object Value)[] parameters) =>
        await ExecuteAsync(_target!, sql, token, parameters);

    private async Task<object?> ControlScalarAsync(string sql, CancellationToken token) =>
        await ScalarAsync(_control!, sql, token);

    /// <summary>
    /// Runs a statement. <c>?name</c> placeholders are bound to the parameters and every
    /// statement receives the session id as <c>?sid</c>; <c>{E}</c> names the engine schema.
    /// </summary>
    private async Task ExecuteAsync(
        MySqlConnection connection, string sql, CancellationToken token, params (string Name, object Value)[] parameters)
    {
        await using var command = Command(connection);
        command.CommandText = sql.Replace("{E}", Engine);
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        if (!parameters.Any(parameter => parameter.Name == "sid")) command.Parameters.AddWithValue("sid", Id);
        await command.ExecuteNonQueryAsync(token);
    }

    private async Task<object?> ScalarAsync(MySqlConnection connection, string sql, CancellationToken token)
    {
        await using var command = Command(connection);
        command.CommandText = sql.Replace("{E}", Engine);
        command.Parameters.AddWithValue("sid", Id);
        return await command.ExecuteScalarAsync(token);
    }
}
