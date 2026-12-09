using System.Text;
using DbxMySqlDebugger.MySql;

namespace DbxMySqlDebugger.Sql;

/// <summary>Where one instrumented statement starts in the routine's original source.</summary>
public sealed record StatementMap(int Id, int Line, int EndLine);

/// <summary>The instrumented text of a routine body and the map back to the original lines.</summary>
public sealed class InstrumentedRoutine
{
    public required string Text { get; init; }
    public required IReadOnlyList<StatementMap> Statements { get; init; }
    /// <summary>Ordered variable names emitted to <c>@__dbx_dbg_fv_0..N</c> at each statement in lockless mode.</summary>
    public IReadOnlyDictionary<int, IReadOnlyList<string>> LocklessVarNames { get; init; } =
        new Dictionary<int, IReadOnlyList<string>>();
}

/// <summary>
/// The names the instrumented code uses. They all share a reserved prefix; a routine that
/// declares a variable with that prefix is refused, so nothing the user wrote can ever
/// collide with them.
/// </summary>
public static class Instrumenter
{
    /// <summary>Prefix of every identifier and user variable the instrumentation introduces.</summary>
    public const string ReservedPrefix = "__dbx_dbg_";

    /// <summary>Variables handed to the engine per batch call; unlimited batches are emitted.</summary>
    public const int BatchSize = 16;

    /// <summary>Local variable of the instrumented routine that holds its frame depth.</summary>
    public const string DepthVariable = ReservedPrefix + "depth";

    /// <summary>User variable through which dbg_check says whether to stop.</summary>
    public const string WantVariable = "@" + ReservedPrefix + "w";

    private const string StopVariable = "@" + ReservedPrefix + "stop";
    private const string OverrideCountVariable = "@" + ReservedPrefix + "ov";
    private const string OverrideNameVariable = "@" + ReservedPrefix + "on";
    private const string OverrideValueVariable = "@" + ReservedPrefix + "ovv";

    private const string StmtVariable = ReservedPrefix + "stmt";
    private const string ErrFlagVariable = ReservedPrefix + "err";
    private const string ErrorState = ReservedPrefix + "es";
    private const string ErrorNumber = ReservedPrefix + "en";
    private const string ErrorMessage = ReservedPrefix + "em";
    private const string Depth = "`" + DepthVariable + "`";
    private const string Stmt = "`" + StmtVariable + "`";
    private const string ErrFlag = "`" + ErrFlagVariable + "`";

    private sealed record TextEdit(int Start, int End, string Replacement, int Order = 0);

    /// <summary>
    /// Rewrites a routine body so that every simple statement and control-flow condition
    /// (IF / ELSEIF / WHILE / REPEAT UNTIL / CASE) reports itself to the engine
    /// in <paramref name="engineSchema"/>. The body is wrapped in a new block that records
    /// the frame on entry and restores the caller's ROW_COUNT() on exit; the user's own
    /// declarations are left untouched.
    /// </summary>
    public static InstrumentedRoutine Build(
        RoutineAnalysis analysis, int unit, string engineSchema,
        string? attachSessionId = null, int attachParkSecs = 3600)
    {
        var engine = SqlIdent.Quote(engineSchema);
        var body = analysis.Body;
        var source = body.Source;
        var output = new StringBuilder(source.Length + 1024 + analysis.Statements.Count * 512);

        // Generated text is written line by line, so every line of a block gets the same indentation.
        static void EmitTo(StringBuilder target, string text, string indentation)
        {
            foreach (var line in text.Split('\n')) target.Append(indentation).Append(line).Append('\n');
        }

        EmitTo(output, "BEGIN", "");
        EmitTo(output, $"  DECLARE {Depth} INT DEFAULT 0;", "");
        EmitTo(output, $"  DECLARE {Stmt} INT DEFAULT 0;", "");
        EmitTo(output, $"  DECLARE {ErrFlag} TINYINT DEFAULT 0;", "");
        EmitTo(output, $"  DECLARE `{ErrorState}` VARCHAR(5) DEFAULT '00000';", "");
        EmitTo(output, $"  DECLARE `{ErrorNumber}` INT DEFAULT 0;", "");
        EmitTo(output, $"  DECLARE `{ErrorMessage}` VARCHAR(128) DEFAULT '';", "");
        // An error that no handler of the routine catches leaves the routine without
        // reaching the exit hook below. Pop the frame and give up the lock here, then let
        // the error go on unchanged.
        EmitTo(output, "  DECLARE EXIT HANDLER FOR SQLEXCEPTION", "");
        EmitTo(output, "  BEGIN", "");
        EmitTo(output, Guard($"CALL {engine}.dbg_leave({Depth});"), "    ");
        EmitTo(output, "    RESIGNAL;", "");
        EmitTo(output, "  END;", "");
        // First statement of the routine: keep what the caller's last statement left in
        // ROW_COUNT() and FOUND_ROWS(), before any hook statement replaces it.
        EmitTo(output, $"  SET @{ReservedPrefix}rc := ROW_COUNT(), @{ReservedPrefix}fr := FOUND_ROWS();", "");
        if (!string.IsNullOrEmpty(attachSessionId))
        {
            var sidLit = SqlLiteral.String(attachSessionId);
            var claimLock = SqlLiteral.String($"dbxdbg.{attachSessionId}.claim");
            var aliveLock = SqlLiteral.String($"dbxdbg.{attachSessionId}.alive");
            var lockA = SqlLiteral.String($"dbxdbg.{attachSessionId}.a");
            var claimBlock =
                $"IF @{ReservedPrefix}sid IS NULL AND IS_USED_LOCK({aliveLock}) IS NOT NULL AND GET_LOCK({claimLock}, 0) = 1 THEN\n" +
                $"  IF GET_LOCK({lockA}, 0) = 1 THEN\n" +
                $"    SET @{ReservedPrefix}sid := {sidLit}, @{ReservedPrefix}lock := 'a', @{ReservedPrefix}d := 0, @{ReservedPrefix}w := 0, @{ReservedPrefix}ov_seq := 0, @{ReservedPrefix}fn_ov_seq := 0, @{ReservedPrefix}ev_seq := 0, @{ReservedPrefix}ld := 0, @{ReservedPrefix}fn_stack := '', @{ReservedPrefix}park := {attachParkSecs}, @{ReservedPrefix}fn_state := 1, @{ReservedPrefix}fn_err := NULL;\n" +
                $"    REPLACE INTO {engine}.dbg_target_state (sid, state, target_conn_id) VALUES ({sidLit}, 1, CONNECTION_ID());\n" +
                $"  ELSE\n" +
                $"    DO RELEASE_LOCK({claimLock});\n" +
                $"  END IF;\n" +
                $"END IF;";
            EmitTo(output, Guard(claimBlock), "  ");
        }
        EmitTo(output, Guard($"SET {Depth} := {engine}.dbg_depth();\nCALL {engine}.dbg_enter({Depth}, {unit});"), "  ");

        var edits = new List<TextEdit>(analysis.Statements.Count * 2 + analysis.ErrorBlocks.Count * 2);

        static (int EditStart, string Indent) LeadingOf(string src, int offset)
        {
            var lineStart = offset == 0 ? 0 : src.LastIndexOf('\n', offset - 1) + 1;
            var leading = src[lineStart..offset];
            var onOwnLine = leading.Length > 0 && leading.All(character => character is ' ' or '\t');
            return onOwnLine ? (lineStart, leading) : (offset, string.Empty);
        }

        static int StatementCloseOffset(RoutineBody routineBody, Node node)
        {
            var tokens = routineBody.Tokens;
            var end = node.End;
            var idx = 0;
            while (idx < tokens.Count && tokens[idx].Start < end) idx++;
            if (idx < tokens.Count && tokens[idx].IsSymbol(";"))
            {
                end = tokens[idx].End;
                if (end < routineBody.Source.Length && routineBody.Source[end] == '\r') end++;
                if (end < routineBody.Source.Length && routineBody.Source[end] == '\n') end++;
            }
            return end;
        }

        void EmitCheckHook(StringBuilder buf, int id, IReadOnlyList<CaptureTarget> targets, string indent, bool snapshotCaller = false)
        {
            var inner = new StringBuilder(256);
            inner.Append($"SET {Stmt} := {id}, {ErrFlag} := 0;\n");
            inner.Append($"CALL {engine}.dbg_check({Depth}, {unit}, {id});\n");
            inner.Append($"IF {WantVariable} THEN\n");
            foreach (var line in PauseBlock(engine, unit, id.ToString(), null, 0, targets, allowOverrides: true).Split('\n'))
                inner.Append("  ").Append(line).Append('\n');
            inner.Append("END IF;");
            if (snapshotCaller && targets.Count > 0)
            {
                inner.Append($"\nIF @{ReservedPrefix}sid IS NOT NULL THEN\n");
                foreach (var line in CallerSnapshotBlock(engine, targets).Split('\n'))
                    inner.Append("  ").Append(line).Append('\n');
                inner.Append("END IF;");
            }
            EmitTo(buf, Guard(inner.ToString()), indent);
        }

        // Emit shared block-level EXIT HANDLER FOR SQLEXCEPTION wrappers for blocks without
        // active user CONTINUE error handlers, eliminating per-statement handler duplication.
        foreach (var errorBlock in analysis.ErrorBlocks)
        {
            var firstStmt = errorBlock.Block.Statements[0];
            var lastStmt = errorBlock.Block.Statements[^1];
            var (openPos, indent) = LeadingOf(source, firstStmt.Start);
            var closePos = StatementCloseOffset(body, lastStmt);
            var targets = CaptureTargets(errorBlock.Variables, analysis.UserVariables);
            var catchable = errorBlock.IsSqlExceptionCaught ? 1 : 0;

            var openBuf = new StringBuilder(512);
            EmitTo(openBuf, "BEGIN", indent);
            EmitTo(openBuf, "  DECLARE EXIT HANDLER FOR SQLEXCEPTION", indent);
            EmitTo(openBuf, "  BEGIN", indent);
            EmitTo(openBuf, $"    GET DIAGNOSTICS CONDITION 1 `{ErrorState}` = RETURNED_SQLSTATE, `{ErrorNumber}` = MYSQL_ERRNO, `{ErrorMessage}` = MESSAGE_TEXT;", indent);
            EmitTo(openBuf, $"    IF {ErrFlag} = 0 THEN", indent);
            EmitTo(openBuf, $"      SET {ErrFlag} := 1;", indent);
            EmitTo(openBuf, Guard(PauseBlock(engine, unit, Stmt, $"`{ErrorNumber}`, `{ErrorState}`, `{ErrorMessage}`", catchable, targets, allowOverrides: false)), indent + "      ");
            EmitTo(openBuf, "    END IF;", indent);
            EmitTo(openBuf, "    RESIGNAL;", indent);
            EmitTo(openBuf, "  END;", indent);

            var closePrefix = closePos > 0 && source[closePos - 1] != '\n' ? "\n" : string.Empty;
            edits.Add(new TextEdit(openPos, openPos, openBuf.ToString(), -1000 + errorBlock.Depth));
            edits.Add(new TextEdit(closePos, closePos, closePrefix + indent + "END;\n", 1000 - errorBlock.Depth));
        }

        // Wrap non-block compound handler bodies (e.g. DECLARE EXIT HANDLER FOR SQLEXCEPTION IF ... END IF;)
        // in BEGIN ... END so MySQL accepts the instrumented multi-statement code inside the handler.
        foreach (var handlerBody in analysis.CompoundHandlerBodies)
        {
            var (hStart, hIndent) = LeadingOf(source, handlerBody.Start);
            edits.Add(new TextEdit(hStart, hStart, $"{hIndent}BEGIN\n", -2000));
            edits.Add(new TextEdit(handlerBody.End, handlerBody.End, $";\n{hIndent}END", 2000));
        }

        foreach (var statement in analysis.Statements)
        {
            var id = statement.Id;
            var targets = CaptureTargets(statement.Variables, analysis.UserVariables);

            switch (statement.Kind)
            {
                case StatementKind.Simple:
                {
                    var simple = (SimpleStatement)statement.Node;
                    var (editStart, indent) = LeadingOf(source, statement.Start);
                    var buf = new StringBuilder(512);
                    var isCall = body.Tokens[simple.FirstToken].Is("CALL");

                    // A handler with a single statement as its body must keep exactly one statement there.
                    if (statement.IsHandlerBody) EmitTo(buf, "BEGIN", indent);
                    EmitCheckHook(buf, id, targets, indent, snapshotCaller: isCall);

                    var rewritten = RewriteCounters(body, simple.FirstToken, simple.LastToken, simple.Start, simple.End);
                    if (statement.UseBlockErrorHandler)
                    {
                        EmitTo(buf, $"{rewritten};", indent);
                    }
                    else
                    {
                        // Statement sits under an active user CONTINUE error handler, is a single-statement
                        // handler body, or is a bare single-statement routine: wrap it individually so a
                        // user CONTINUE handler still resumes on the next statement.
                        EmitTo(buf, "BEGIN", indent);
                        EmitTo(buf, "  DECLARE CONTINUE HANDLER FOR SQLEXCEPTION", indent);
                        EmitTo(buf, "  BEGIN", indent);
                        EmitTo(buf, $"    GET DIAGNOSTICS CONDITION 1 `{ErrorState}` = RETURNED_SQLSTATE, `{ErrorNumber}` = MYSQL_ERRNO, `{ErrorMessage}` = MESSAGE_TEXT;", indent);
                        EmitTo(buf, $"    IF {ErrFlag} = 0 THEN", indent);
                        EmitTo(buf, $"      SET {ErrFlag} := 1;", indent);
                        EmitTo(buf, Guard(PauseBlock(engine, unit, id.ToString(), $"`{ErrorNumber}`, `{ErrorState}`, `{ErrorMessage}`", Catchable(statement), targets, allowOverrides: false)), indent + "      ");
                        EmitTo(buf, "    END IF;", indent);
                        EmitTo(buf, "    RESIGNAL;", indent);
                        EmitTo(buf, "  END;", indent);
                        EmitTo(buf, $"  {rewritten};", indent);
                        EmitTo(buf, "END;", indent);
                    }
                    // Snapshot what the statement left in ROW_COUNT() and FOUND_ROWS(): the hook
                    // call before the statement replaced them, and the next statement may read them.
                    // A plain SET cannot fail and needs no privilege, unlike a call into the engine.
                    EmitTo(buf, $"SET @{ReservedPrefix}rc := ROW_COUNT(), @{ReservedPrefix}fr := FOUND_ROWS();", indent);
                    if (statement.IsHandlerBody) EmitTo(buf, "END", indent);

                    // The wrapper ends the statement with its own semicolon and newline; the handler
                    // form keeps the original one, which terminates the DECLARE ... HANDLER.
                    var editEnd = statement.End;
                    if (!statement.IsHandlerBody && body.Tokens[simple.LastToken + 1].IsSymbol(";"))
                    {
                        editEnd = body.Tokens[simple.LastToken + 1].End;
                        if (editEnd < source.Length && source[editEnd] == '\r') editEnd++;
                        if (editEnd < source.Length && source[editEnd] == '\n') editEnd++;
                    }
                    edits.Add(new TextEdit(editStart, editEnd, buf.ToString()));
                    break;
                }

                case StatementKind.IfBranch:
                {
                    var ifNode = (IfNode)statement.Node;
                    var branch = ifNode.Branches[statement.BranchIndex];
                    var condSql = RewriteCounters(body, branch.Condition!);
                    var (editStart, indent) = LeadingOf(source, branch.Keyword.Start);
                    var buf = new StringBuilder(512);
                    if (statement.BranchIndex == 0)
                    {
                        EmitCheckHook(buf, id, targets, indent);
                        buf.Append(indent).Append("IF ").Append(condSql).Append(" THEN");
                        if (ifNode.Branches.Count > 1)
                        {
                            // Each ELSEIF becomes ELSE ... IF ... THEN, so close every nested IF at END IF.
                            var closers = string.Join("; ", Enumerable.Repeat("END IF", ifNode.Branches.Count));
                            edits.Add(new TextEdit(ifNode.EndStart, ifNode.End, closers));
                        }
                    }
                    else
                    {
                        EmitTo(buf, "ELSE", indent);
                        EmitCheckHook(buf, id, targets, indent + "  ");
                        buf.Append(indent).Append("  IF ").Append(condSql).Append(" THEN");
                    }
                    edits.Add(new TextEdit(editStart, branch.ThenToken.End, buf.ToString()));
                    break;
                }

                case StatementKind.WhileCondition:
                {
                    var whileNode = (WhileNode)statement.Node;
                    var condSql = RewriteCounters(body, whileNode.Condition);
                    var (editStart, indent) = LeadingOf(source, whileNode.Start);
                    var label = whileNode.Label is not null
                        ? SqlIdent.Quote(whileNode.Label)
                        : SqlIdent.Quote($"{ReservedPrefix}w{id}");

                    // Rewrite WHILE cond DO body END WHILE as:
                    //   label: LOOP <hook> IF (cond) THEN body ELSE LEAVE label; END IF; END LOOP label
                    // Preserves exact 3-valued NULL semantics, LEAVE/ITERATE labels, and allows
                    // modifying variables on the WHILE line before every iteration's condition test.
                    var header = new StringBuilder(512);
                    EmitTo(header, $"{label}: LOOP", indent);
                    EmitCheckHook(header, id, targets, indent + "  ");
                    header.Append(indent).Append("  IF (").Append(condSql).Append(") THEN");
                    edits.Add(new TextEdit(editStart, whileNode.DoToken.End, header.ToString()));
                    edits.Add(new TextEdit(whileNode.EndStart, whileNode.End, $"ELSE LEAVE {label}; END IF; END LOOP {label}"));
                    break;
                }

                case StatementKind.RepeatCondition:
                {
                    var repeatNode = (RepeatNode)statement.Node;
                    var condSql = RewriteCounters(body, repeatNode.Condition);
                    var (editStart, indent) = LeadingOf(source, repeatNode.UntilToken.Start);
                    var buf = new StringBuilder(512);
                    EmitCheckHook(buf, id, targets, indent);
                    buf.Append(indent).Append("UNTIL ").Append(condSql);
                    edits.Add(new TextEdit(editStart, repeatNode.Condition.End, buf.ToString()));
                    break;
                }

                case StatementKind.CaseHeader:
                {
                    var caseNode = (CaseNode)statement.Node;
                    var (editStart, indent) = LeadingOf(source, caseNode.Start);
                    var headerEnd = caseNode.Selector?.End ?? caseNode.CaseToken.End;
                    var buf = new StringBuilder(512);
                    EmitCheckHook(buf, id, targets, indent);
                    if (caseNode.Selector is not null)
                        buf.Append(indent).Append("CASE ").Append(RewriteCounters(body, caseNode.Selector));
                    else
                        buf.Append(indent).Append("CASE");
                    edits.Add(new TextEdit(editStart, headerEnd, buf.ToString()));

                    foreach (var when in caseNode.Whens)
                    {
                        if (when.Condition is null) continue;
                        var rewritten = RewriteCounters(body, when.Condition);
                        if (!string.Equals(rewritten, body.Slice(when.Condition.Start, when.Condition.End), StringComparison.Ordinal))
                            edits.Add(new TextEdit(when.Condition.Start, when.Condition.End, rewritten));
                    }
                    break;
                }

                case StatementKind.ForHeader:
                {
                    var forNode = (ForNode)statement.Node;
                    var (editStart, indent) = LeadingOf(source, forNode.Start);
                    var buf = new StringBuilder(512);
                    EmitCheckHook(buf, id, targets, indent);
                    edits.Add(new TextEdit(editStart, editStart, buf.ToString(), -100));
                    break;
                }

                case StatementKind.RoutineExit:
                {
                    var (editStart, indent) = LeadingOf(source, statement.Start);
                    var buf = new StringBuilder(512);
                    EmitCheckHook(buf, id, targets, indent);
                    edits.Add(new TextEdit(editStart, editStart, buf.ToString(), 1500));
                    break;
                }
            }
        }

        edits.Sort((a, b) =>
        {
            var cmp = a.Start.CompareTo(b.Start);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });
        var cursor = 0;
        foreach (var edit in edits)
        {
            output.Append(source, cursor, edit.Start - cursor);
            output.Append(edit.Replacement);
            cursor = edit.End;
        }

        output.Append(source, cursor, source.Length - cursor);
        // The user's END has no semicolon of its own; as a statement inside the new block it needs one.
        output.Append(";\n");
        EmitTo(output, Guard($"CALL {engine}.dbg_leave({Depth});"), "  ");
        output.Append("END");
        return new InstrumentedRoutine
        {
            Text = output.ToString(),
            Statements = analysis.Statements.Select(statement => new StatementMap(statement.Id, statement.Line, statement.EndLine)).ToArray(),
        };
    }

    /// <summary>
    /// Zero-table-lock instrumentation for Stored Functions and Triggers.
    /// Control handoff uses named locks (<c>GET_LOCK</c>/<c>RELEASE_LOCK</c>/<c>IS_USED_LOCK</c>)
    /// with per-depth step locks (<c>.fn.d.&lt;depth&gt;</c>) and call-stack tracking (<c>@__dbx_dbg_fn_stack</c>).
    /// Variable snapshots are published via <c>@__dbx_dbg_fv_0..N</c> user variables read through
    /// <c>performance_schema.user_variables_by_thread</c>, and runtime variable edits are read on
    /// demand from the always-InnoDB <c>dbg_lockless_override</c> table using <c>LOCK IN SHARE MODE</c>.
    /// </summary>
    public static InstrumentedRoutine BuildLockless(
        RoutineAnalysis analysis, int unit, string engineSchema,
        bool includeTriggerRowRefs = false,
        bool allowNewRowOverride = false,
        string? attachSessionId = null,
        int attachParkSecs = 3600)
    {
        var engine = SqlIdent.Quote(engineSchema);
        var body = analysis.Body;
        var source = body.Source;
        var output = new StringBuilder(source.Length + 2048 + analysis.Statements.Count * 768);
        var triggerRefs = includeTriggerRowRefs ? ExtractTriggerRowRefs(body) : [];
        var varNamesByStmt = new Dictionary<int, IReadOnlyList<string>>(analysis.Statements.Count);

        static void EmitTo(StringBuilder target, string text, string indentation)
        {
            foreach (var line in text.Split('\n')) target.Append(indentation).Append(line).Append('\n');
        }

        const string GotVar = "`" + ReservedPrefix + "got`";
        const string LocklessDepthVar = "`" + ReservedPrefix + "ld`";
        const string PrevStackVar = "`" + ReservedPrefix + "pstack`";
        const string OvDoneVar = "`" + ReservedPrefix + "ov_done`";
        const string OvSeqVar = "`" + ReservedPrefix + "ov_seq`";
        const string OvNameVar = "`" + ReservedPrefix + "on`";
        const string OvNullVar = "`" + ReservedPrefix + "onull`";
        const string OvValVar = "`" + ReservedPrefix + "ovv`";

        EmitTo(output, "BEGIN", "");
        EmitTo(output, $"  DECLARE {GotVar} INT DEFAULT 0;", "");
        EmitTo(output, $"  DECLARE {LocklessDepthVar} INT DEFAULT 0;", "");
        EmitTo(output, $"  DECLARE {PrevStackVar} VARCHAR(1024) DEFAULT '';", "");
        EmitTo(output, $"  DECLARE {Stmt} INT DEFAULT 0;", "");
        EmitTo(output, $"  DECLARE {ErrFlag} TINYINT DEFAULT 0;", "");
        EmitTo(output, $"  DECLARE `{ErrorState}` VARCHAR(5) DEFAULT '00000';", "");
        EmitTo(output, $"  DECLARE `{ErrorNumber}` INT DEFAULT 0;", "");
        EmitTo(output, $"  DECLARE `{ErrorMessage}` VARCHAR(128) DEFAULT '';", "");
        EmitTo(output, $"  DECLARE {OvDoneVar} TINYINT DEFAULT 0;", "");
        EmitTo(output, $"  DECLARE {OvSeqVar} INT DEFAULT NULL;", "");
        EmitTo(output, $"  DECLARE {OvNameVar} VARCHAR(64) CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT NULL;", "");
        EmitTo(output, $"  DECLARE {OvNullVar} TINYINT DEFAULT 0;", "");
        EmitTo(output, $"  DECLARE {OvValVar} LONGTEXT CHARACTER SET utf8mb4 COLLATE utf8mb4_general_ci DEFAULT NULL;", "");
        var locklessDetachSnippet = !string.IsNullOrEmpty(attachSessionId)
            ? $"IF {LocklessDepthVar} = 1 AND @{ReservedPrefix}sid IS NOT NULL AND IS_USED_LOCK(CONCAT('dbxdbg.', @{ReservedPrefix}sid, '.claim')) = CONNECTION_ID() THEN SET @{ReservedPrefix}fn_state := 3; DO RELEASE_LOCK(CONCAT('dbxdbg.', @{ReservedPrefix}sid, '.', @{ReservedPrefix}lock)); DO RELEASE_LOCK(CONCAT('dbxdbg.', @{ReservedPrefix}sid, '.claim')); SET @{ReservedPrefix}sid := NULL; END IF;"
            : null;

        EmitTo(output, "  DECLARE EXIT HANDLER FOR SQLEXCEPTION", "");
        EmitTo(output, "  BEGIN", "");
        EmitTo(output, $"    SET @{ReservedPrefix}ld := GREATEST(0, {LocklessDepthVar} - 1), @{ReservedPrefix}fn_stack := {PrevStackVar};", "");
        if (locklessDetachSnippet is not null)
            EmitTo(output, $"    {locklessDetachSnippet}", "");
        EmitTo(output, "    RESIGNAL;", "");
        EmitTo(output, "  END;", "");
        EmitTo(output, $"  SET @{ReservedPrefix}rc := ROW_COUNT(), @{ReservedPrefix}fr := FOUND_ROWS();", "");
        if (!string.IsNullOrEmpty(attachSessionId))
        {
            var sidLit = SqlLiteral.String(attachSessionId);
            var claimLock = SqlLiteral.String($"dbxdbg.{attachSessionId}.claim");
            var aliveLock = SqlLiteral.String($"dbxdbg.{attachSessionId}.alive");
            var lockA = SqlLiteral.String($"dbxdbg.{attachSessionId}.a");
            EmitTo(output, $"  IF @{ReservedPrefix}sid IS NULL AND IS_USED_LOCK({aliveLock}) IS NOT NULL AND GET_LOCK({claimLock}, 0) = 1 THEN", "");
            EmitTo(output, $"    IF GET_LOCK({lockA}, 0) = 1 THEN", "");
            EmitTo(output, $"      SET @{ReservedPrefix}sid := {sidLit}, @{ReservedPrefix}lock := 'a', @{ReservedPrefix}d := 0, @{ReservedPrefix}ov_seq := 0, @{ReservedPrefix}fn_ov_seq := 0, @{ReservedPrefix}ev_seq := 0, @{ReservedPrefix}ld := 0, @{ReservedPrefix}fn_stack := '', @{ReservedPrefix}park := {attachParkSecs}, @{ReservedPrefix}fn_state := 1, @{ReservedPrefix}fn_err := NULL;", "");
            EmitTo(output, "    ELSE", "");
            EmitTo(output, $"      DO RELEASE_LOCK({claimLock});", "");
            EmitTo(output, "    END IF;", "");
            EmitTo(output, "  END IF;", "");
        }
        EmitTo(output, $"  SET {PrevStackVar} := IFNULL(@{ReservedPrefix}fn_stack, ''), @{ReservedPrefix}ld := IFNULL(@{ReservedPrefix}ld, 0) + 1, {LocklessDepthVar} := @{ReservedPrefix}ld;", "");

        var edits = new List<TextEdit>(analysis.Statements.Count * 2 + analysis.ErrorBlocks.Count * 2 + analysis.CompoundHandlerBodies.Count * 2);

        static (int EditStart, string Indent) LeadingOf(string src, int offset)
        {
            var lineStart = offset == 0 ? 0 : src.LastIndexOf('\n', offset - 1) + 1;
            var leading = src[lineStart..offset];
            var onOwnLine = leading.Length > 0 && leading.All(character => character is ' ' or '\t');
            return onOwnLine ? (lineStart, leading) : (offset, string.Empty);
        }

        static int StatementCloseOffset(RoutineBody routineBody, Node node)
        {
            var tokens = routineBody.Tokens;
            var end = node.End;
            var idx = 0;
            while (idx < tokens.Count && tokens[idx].Start < end) idx++;
            if (idx < tokens.Count && tokens[idx].IsSymbol(";"))
            {
                end = tokens[idx].End;
                if (end < routineBody.Source.Length && routineBody.Source[end] == '\r') end++;
                if (end < routineBody.Source.Length && routineBody.Source[end] == '\n') end++;
            }
            return end;
        }

        void EmitLocklessCheckHook(
            StringBuilder buf, int id, IReadOnlyList<CaptureTarget> targets, IReadOnlyList<CaptureTarget> mutableTargets, string indent)
        {
            var names = new List<string>(targets.Count);
            var setParts = new List<string>(targets.Count + 4)
            {
                $"@{ReservedPrefix}fn_pos := '{unit}:{id}'",
                $"@{ReservedPrefix}fn_state := 2",
                $"@{ReservedPrefix}fn_err := NULL",
                $"@{ReservedPrefix}lid := LAST_INSERT_ID()",
            };
            for (var i = 0; i < targets.Count; i++)
            {
                names.Add(targets[i].Name);
                setParts.Add($"@{ReservedPrefix}fv_{i} := {targets[i].SqlExpression}");
            }
            varNamesByStmt[id] = names;

            EmitTo(buf, $"SET {Stmt} := {id}, {ErrFlag} := 0, @{ReservedPrefix}ld := {LocklessDepthVar}, @{ReservedPrefix}fn_stack := IF({PrevStackVar} = '', CONCAT({LocklessDepthVar}, ':{unit}:{id}'), CONCAT({PrevStackVar}, ',', {LocklessDepthVar}, ':{unit}:{id}'));", indent);
            EmitTo(buf, $"IF @{ReservedPrefix}sid IS NOT NULL AND (", indent);
            EmitTo(buf, $"  IS_USED_LOCK(CONCAT('dbxdbg.', @{ReservedPrefix}sid, '.fn.step')) IS NOT NULL", indent);
            EmitTo(buf, $"  OR IS_USED_LOCK(CONCAT('dbxdbg.', @{ReservedPrefix}sid, '.fn.d.', {LocklessDepthVar})) IS NOT NULL", indent);
            EmitTo(buf, $"  OR IS_USED_LOCK(CONCAT('dbxdbg.', @{ReservedPrefix}sid, '.bp.{unit}.{id}')) IS NOT NULL", indent);
            EmitTo(buf, ") THEN", indent);
            EmitTo(buf, $"  SET {string.Join(", ", setParts)};", indent);
            EmitTo(buf, $"  DO RELEASE_LOCK(CONCAT('dbxdbg.', @{ReservedPrefix}sid, '.', @{ReservedPrefix}lock));", indent);
            EmitTo(buf, $"  SET {GotVar} := GET_LOCK(CONCAT('dbxdbg.', @{ReservedPrefix}sid, '.', IF(@{ReservedPrefix}lock = 'a', 'b', 'a')), IFNULL(@{ReservedPrefix}park, 3600));", indent);
            EmitTo(buf, $"  IF {GotVar} = 1 THEN", indent);
            EmitTo(buf, $"    SET @{ReservedPrefix}lock := IF(@{ReservedPrefix}lock = 'a', 'b', 'a'), @{ReservedPrefix}fn_state := 1;", indent);
            EmitTo(buf, $"    IF IS_USED_LOCK(CONCAT('dbxdbg.', @{ReservedPrefix}sid, '.alive')) IS NULL THEN", indent);
            EmitTo(buf, $"      SET @{ReservedPrefix}sid := NULL;", indent);
            EmitTo(buf, "    END IF;", indent);
            if (mutableTargets.Count > 0)
            {
                EmitTo(buf, $"    IF @{ReservedPrefix}sid IS NOT NULL AND IS_USED_LOCK(CONCAT('dbxdbg.', @{ReservedPrefix}sid, '.fn.ov')) IS NOT NULL THEN", indent);
                EmitTo(buf, "      BEGIN", indent);
                EmitTo(buf, "        DECLARE CONTINUE HANDLER FOR SQLEXCEPTION BEGIN END;", indent);
                EmitTo(buf, $"        DECLARE CONTINUE HANDLER FOR NOT FOUND SET {OvDoneVar} := 1;", indent);
                EmitTo(buf, $"        SET {OvDoneVar} := 0;", indent);
                EmitTo(buf, $"        WHILE {OvDoneVar} = 0 DO", indent);
                EmitTo(buf, $"          SET {OvSeqVar} := NULL, {OvNameVar} := NULL, {OvNullVar} := 0, {OvValVar} := NULL;", indent);
                EmitTo(buf, $"          SELECT seq, name, is_null, value INTO {OvSeqVar}, {OvNameVar}, {OvNullVar}, {OvValVar}", indent);
                EmitTo(buf, $"            FROM {engine}.dbg_lockless_override", indent);
                EmitTo(buf, $"           WHERE sid = CONVERT(@{ReservedPrefix}sid USING utf8mb4) COLLATE utf8mb4_bin", indent);
                EmitTo(buf, $"             AND depth = {LocklessDepthVar} AND seq > IFNULL(@{ReservedPrefix}fn_ov_seq, 0)", indent);
                EmitTo(buf, "           ORDER BY seq LIMIT 1 LOCK IN SHARE MODE;", indent);
                EmitTo(buf, $"          IF {OvSeqVar} IS NULL THEN", indent);
                EmitTo(buf, $"            SET {OvDoneVar} := 1;", indent);
                EmitTo(buf, "          ELSE", indent);
                EmitTo(buf, $"            SET @{ReservedPrefix}fn_ov_seq := {OvSeqVar};", indent);
                EmitTo(buf, $"            IF {OvNullVar} = 1 THEN SET {OvValVar} := NULL; END IF;", indent);
                EmitTo(buf, $"            CASE CONVERT(LOWER({OvNameVar}) USING utf8mb4) COLLATE utf8mb4_general_ci", indent);
                foreach (var target in mutableTargets)
                    EmitTo(buf, $"              WHEN _utf8mb4{SqlLiteral.String(target.Name.ToLowerInvariant())} COLLATE utf8mb4_general_ci THEN SET {target.SqlExpression} := {OvValVar};", indent);
                EmitTo(buf, "              ELSE BEGIN END;", indent);
                EmitTo(buf, "            END CASE;", indent);
                EmitTo(buf, "          END IF;", indent);
                EmitTo(buf, "        END WHILE;", indent);
                EmitTo(buf, "      END;", indent);
                EmitTo(buf, "    END IF;", indent);
            }
            EmitTo(buf, "  ELSE", indent);
            EmitTo(buf, $"    SET @{ReservedPrefix}fn_state := 3, @{ReservedPrefix}sid := NULL;", indent);
            EmitTo(buf, "  END IF;", indent);
            EmitTo(buf, "END IF;", indent);
        }

        void EmitLocklessErrorBody(StringBuilder buf, string stmtExpr, int catchable, IReadOnlyList<CaptureTarget> targets, string indent)
        {
            var setParts = new List<string>(targets.Count + 4)
            {
                $"@{ReservedPrefix}fn_pos := CONCAT('{unit}:', {stmtExpr})",
                $"@{ReservedPrefix}fn_state := 2",
                $"@{ReservedPrefix}fn_err := CONCAT(`{ErrorNumber}`, '|', `{ErrorState}`, '|', `{ErrorMessage}`)",
                $"@{ReservedPrefix}lid := LAST_INSERT_ID()",
            };
            for (var i = 0; i < targets.Count; i++)
                setParts.Add($"@{ReservedPrefix}fv_{i} := {targets[i].SqlExpression}");

            var peGuard = catchable == 1
                ? $" AND IS_USED_LOCK(CONCAT('dbxdbg.', @{ReservedPrefix}sid, '.fn.pe')) IS NOT NULL"
                : string.Empty;

            EmitTo(buf, $"GET DIAGNOSTICS CONDITION 1 `{ErrorState}` = RETURNED_SQLSTATE, `{ErrorNumber}` = MYSQL_ERRNO, `{ErrorMessage}` = MESSAGE_TEXT;", indent);
            EmitTo(buf, $"IF {ErrFlag} = 0 AND @{ReservedPrefix}sid IS NOT NULL{peGuard} THEN", indent);
            EmitTo(buf, $"  SET {ErrFlag} := 1;", indent);
            EmitTo(buf, $"  SET {string.Join(", ", setParts)};", indent);
            EmitTo(buf, $"  DO RELEASE_LOCK(CONCAT('dbxdbg.', @{ReservedPrefix}sid, '.', @{ReservedPrefix}lock));", indent);
            EmitTo(buf, $"  SET {GotVar} := GET_LOCK(CONCAT('dbxdbg.', @{ReservedPrefix}sid, '.', IF(@{ReservedPrefix}lock = 'a', 'b', 'a')), IFNULL(@{ReservedPrefix}park, 3600));", indent);
            EmitTo(buf, $"  IF {GotVar} = 1 THEN", indent);
            EmitTo(buf, $"    SET @{ReservedPrefix}lock := IF(@{ReservedPrefix}lock = 'a', 'b', 'a'), @{ReservedPrefix}fn_state := 1, @{ReservedPrefix}fn_err := NULL;", indent);
            EmitTo(buf, $"    IF IS_USED_LOCK(CONCAT('dbxdbg.', @{ReservedPrefix}sid, '.alive')) IS NULL THEN", indent);
            EmitTo(buf, $"      SET @{ReservedPrefix}sid := NULL;", indent);
            EmitTo(buf, "    END IF;", indent);
            EmitTo(buf, "  ELSE", indent);
            EmitTo(buf, $"    SET @{ReservedPrefix}fn_state := 3, @{ReservedPrefix}fn_err := NULL, @{ReservedPrefix}sid := NULL;", indent);
            EmitTo(buf, "  END IF;", indent);
            EmitTo(buf, "END IF;", indent);
            EmitTo(buf, "RESIGNAL;", indent);
        }

        foreach (var errorBlock in analysis.ErrorBlocks)
        {
            var firstStmt = errorBlock.Block.Statements[0];
            var lastStmt = errorBlock.Block.Statements[^1];
            var (openPos, indent) = LeadingOf(source, firstStmt.Start);
            var closePos = StatementCloseOffset(body, lastStmt);
            var targets = CaptureTargets(errorBlock.Variables, analysis.UserVariables);
            if (triggerRefs.Count > 0) targets.AddRange(triggerRefs);
            var catchable = errorBlock.IsSqlExceptionCaught ? 1 : 0;

            var openBuf = new StringBuilder(512);
            EmitTo(openBuf, "BEGIN", indent);
            EmitTo(openBuf, "  DECLARE EXIT HANDLER FOR SQLEXCEPTION", indent);
            EmitTo(openBuf, "  BEGIN", indent);
            EmitLocklessErrorBody(openBuf, Stmt, catchable, targets, indent + "    ");
            EmitTo(openBuf, "  END;", indent);

            var closePrefix = closePos > 0 && source[closePos - 1] != '\n' ? "\n" : string.Empty;
            edits.Add(new TextEdit(openPos, openPos, openBuf.ToString(), -1000 + errorBlock.Depth));
            edits.Add(new TextEdit(closePos, closePos, closePrefix + indent + "END;\n", 1000 - errorBlock.Depth));
        }

        foreach (var handlerBody in analysis.CompoundHandlerBodies)
        {
            var (hStart, hIndent) = LeadingOf(source, handlerBody.Start);
            edits.Add(new TextEdit(hStart, hStart, $"{hIndent}BEGIN\n", -2000));
            edits.Add(new TextEdit(handlerBody.End, handlerBody.End, $";\n{hIndent}END", 2000));
        }

        foreach (var statement in analysis.Statements)
        {
            var id = statement.Id;
            var mutableTargets = CaptureTargets(statement.Variables, analysis.UserVariables);
            if (allowNewRowOverride && triggerRefs.Count > 0)
            {
                foreach (var tr in triggerRefs)
                {
                    if (tr.Name.StartsWith("NEW.", StringComparison.OrdinalIgnoreCase))
                        mutableTargets.Add(tr);
                }
            }
            var targets = new List<CaptureTarget>(mutableTargets.Count + triggerRefs.Count);
            targets.AddRange(CaptureTargets(statement.Variables, analysis.UserVariables));
            if (triggerRefs.Count > 0) targets.AddRange(triggerRefs);

            switch (statement.Kind)
            {
                case StatementKind.Simple:
                {
                    var simple = (SimpleStatement)statement.Node;
                    var (editStart, indent) = LeadingOf(source, statement.Start);
                    var buf = new StringBuilder(512);
                    var isReturn = body.Tokens[simple.FirstToken].Is("RETURN");
                    var hasCallInReturn = isReturn && Enumerable.Range(simple.FirstToken + 1, Math.Max(0, simple.LastToken - simple.FirstToken))
                        .Any(ti => body.Tokens[ti].IsSymbol("("));

                    if (statement.IsHandlerBody) EmitTo(buf, "BEGIN", indent);
                    EmitLocklessCheckHook(buf, id, targets, mutableTargets, indent);
                    if (isReturn && !hasCallInReturn)
                    {
                        EmitTo(buf, $"SET @{ReservedPrefix}ld := GREATEST(0, {LocklessDepthVar} - 1), @{ReservedPrefix}fn_stack := {PrevStackVar};", indent);
                        if (locklessDetachSnippet is not null)
                            EmitTo(buf, locklessDetachSnippet, indent);
                    }
                    var rewritten = RewriteCounters(body, simple.FirstToken, simple.LastToken, simple.Start, simple.End);
                    if (statement.UseBlockErrorHandler)
                    {
                        EmitTo(buf, $"{rewritten};", indent);
                    }
                    else
                    {
                        EmitTo(buf, "BEGIN", indent);
                        EmitTo(buf, "  DECLARE CONTINUE HANDLER FOR SQLEXCEPTION", indent);
                        EmitTo(buf, "  BEGIN", indent);
                        EmitLocklessErrorBody(buf, id.ToString(), Catchable(statement), targets, indent + "    ");
                        EmitTo(buf, "  END;", indent);
                        EmitTo(buf, $"  {rewritten};", indent);
                        EmitTo(buf, "END;", indent);
                    }
                    if (!isReturn)
                        EmitTo(buf, $"SET @{ReservedPrefix}rc := ROW_COUNT(), @{ReservedPrefix}fr := FOUND_ROWS();", indent);
                    if (statement.IsHandlerBody) EmitTo(buf, "END", indent);

                    var editEnd = statement.End;
                    if (!statement.IsHandlerBody && simple.LastToken + 1 < body.Tokens.Count && body.Tokens[simple.LastToken + 1].IsSymbol(";"))
                    {
                        editEnd = body.Tokens[simple.LastToken + 1].End;
                        if (editEnd < source.Length && source[editEnd] == '\r') editEnd++;
                        if (editEnd < source.Length && source[editEnd] == '\n') editEnd++;
                    }
                    edits.Add(new TextEdit(editStart, editEnd, buf.ToString()));
                    break;
                }

                case StatementKind.IfBranch:
                {
                    var ifNode = (IfNode)statement.Node;
                    var branch = ifNode.Branches[statement.BranchIndex];
                    var condSql = RewriteCounters(body, branch.Condition!);
                    var (editStart, indent) = LeadingOf(source, branch.Keyword.Start);
                    var buf = new StringBuilder(512);
                    if (statement.BranchIndex == 0)
                    {
                        EmitLocklessCheckHook(buf, id, targets, mutableTargets, indent);
                        buf.Append(indent).Append("IF ").Append(condSql).Append(" THEN");
                        if (ifNode.Branches.Count > 1)
                        {
                            var closers = string.Join("; ", Enumerable.Repeat("END IF", ifNode.Branches.Count));
                            edits.Add(new TextEdit(ifNode.EndStart, ifNode.End, closers));
                        }
                    }
                    else
                    {
                        EmitTo(buf, "ELSE", indent);
                        EmitLocklessCheckHook(buf, id, targets, mutableTargets, indent + "  ");
                        buf.Append(indent).Append("  IF ").Append(condSql).Append(" THEN");
                    }
                    edits.Add(new TextEdit(editStart, branch.ThenToken.End, buf.ToString()));
                    break;
                }

                case StatementKind.WhileCondition:
                {
                    var whileNode = (WhileNode)statement.Node;
                    var condSql = RewriteCounters(body, whileNode.Condition);
                    var (editStart, indent) = LeadingOf(source, whileNode.Start);
                    var label = whileNode.Label is not null
                        ? SqlIdent.Quote(whileNode.Label)
                        : SqlIdent.Quote($"{ReservedPrefix}w{id}");

                    var header = new StringBuilder(512);
                    EmitTo(header, $"{label}: LOOP", indent);
                    EmitLocklessCheckHook(header, id, targets, mutableTargets, indent + "  ");
                    header.Append(indent).Append("  IF (").Append(condSql).Append(") THEN");
                    edits.Add(new TextEdit(editStart, whileNode.DoToken.End, header.ToString()));
                    edits.Add(new TextEdit(whileNode.EndStart, whileNode.End, $"ELSE LEAVE {label}; END IF; END LOOP {label}"));
                    break;
                }

                case StatementKind.RepeatCondition:
                {
                    var repeatNode = (RepeatNode)statement.Node;
                    var condSql = RewriteCounters(body, repeatNode.Condition);
                    var (editStart, indent) = LeadingOf(source, repeatNode.UntilToken.Start);
                    var buf = new StringBuilder(512);
                    EmitLocklessCheckHook(buf, id, targets, mutableTargets, indent);
                    buf.Append(indent).Append("UNTIL ").Append(condSql);
                    edits.Add(new TextEdit(editStart, repeatNode.Condition.End, buf.ToString()));
                    break;
                }

                case StatementKind.CaseHeader:
                {
                    var caseNode = (CaseNode)statement.Node;
                    var (editStart, indent) = LeadingOf(source, caseNode.Start);
                    var headerEnd = caseNode.Selector?.End ?? caseNode.CaseToken.End;
                    var buf = new StringBuilder(512);
                    EmitLocklessCheckHook(buf, id, targets, mutableTargets, indent);
                    if (caseNode.Selector is not null)
                        buf.Append(indent).Append("CASE ").Append(RewriteCounters(body, caseNode.Selector));
                    else
                        buf.Append(indent).Append("CASE");
                    edits.Add(new TextEdit(editStart, headerEnd, buf.ToString()));

                    foreach (var when in caseNode.Whens)
                    {
                        if (when.Condition is null) continue;
                        var rewritten = RewriteCounters(body, when.Condition);
                        if (!string.Equals(rewritten, body.Slice(when.Condition.Start, when.Condition.End), StringComparison.Ordinal))
                            edits.Add(new TextEdit(when.Condition.Start, when.Condition.End, rewritten));
                    }
                    break;
                }

                case StatementKind.ForHeader:
                {
                    var forNode = (ForNode)statement.Node;
                    var (editStart, indent) = LeadingOf(source, forNode.Start);
                    var buf = new StringBuilder(512);
                    EmitLocklessCheckHook(buf, id, targets, mutableTargets, indent);
                    edits.Add(new TextEdit(editStart, editStart, buf.ToString(), -100));
                    break;
                }

                case StatementKind.RoutineExit:
                {
                    var (editStart, indent) = LeadingOf(source, statement.Start);
                    var buf = new StringBuilder(512);
                    EmitLocklessCheckHook(buf, id, targets, mutableTargets, indent);
                    edits.Add(new TextEdit(editStart, editStart, buf.ToString(), 1500));
                    break;
                }
            }
        }

        edits.Sort((a, b) =>
        {
            var cmp = a.Start.CompareTo(b.Start);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });
        var cursor = 0;
        foreach (var edit in edits)
        {
            output.Append(source, cursor, edit.Start - cursor);
            output.Append(edit.Replacement);
            cursor = edit.End;
        }
        output.Append(source, cursor, source.Length - cursor);
        if (analysis.Body.Root is BlockNode) output.Append(";\n");
        else if (output.Length > 0 && output[^1] != '\n') output.Append('\n');
        EmitTo(output, $"  SET @{ReservedPrefix}ld := GREATEST(0, {LocklessDepthVar} - 1), @{ReservedPrefix}fn_stack := {PrevStackVar};", "");
        if (locklessDetachSnippet is not null)
            EmitTo(output, $"  {locklessDetachSnippet}", "");
        output.Append("END");

        return new InstrumentedRoutine
        {
            Text = output.ToString(),
            Statements = analysis.Statements.Select(statement => new StatementMap(statement.Id, statement.Line, statement.EndLine)).ToArray(),
            LocklessVarNames = varNamesByStmt,
        };
    }

    private static List<CaptureTarget> ExtractTriggerRowRefs(RoutineBody body)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<CaptureTarget>();
        var tokens = body.Tokens;
        for (var i = 0; i + 2 < tokens.Count; i++)
        {
            if (!tokens[i].IsAny("NEW", "OLD")) continue;
            if (!tokens[i + 1].IsSymbol(".") || !tokens[i + 2].IsIdentifier) continue;
            var prefix = tokens[i].Is("NEW") ? "NEW" : "OLD";
            var col = tokens[i + 2].IdentifierText;
            var name = $"{prefix}.{col}";
            if (seen.Add(name))
                list.Add(new CaptureTarget(name, $"{prefix}.{SqlIdent.Quote(col)}"));
        }
        return list;
    }

    /// <summary>
    /// Wraps a hook call or multi-line hook sequence in a block whose handler swallows its errors:
    /// a broken or missing engine must never make the debugged routine fail, nor hide the routine's own error.
    /// </summary>
    public static string Guard(string call) =>
        $"BEGIN\n  DECLARE CONTINUE HANDLER FOR SQLEXCEPTION BEGIN END;\n  {call.Replace("\n", "\n  ")}\nEND;";

    /// <summary>
    /// Whether the routine uses the reserved prefix for anything of its own: a declared
    /// variable or parameter, or a user variable it reads or writes.
    /// </summary>
    public static string? FindReservedName(RoutineAnalysis analysis)
    {
        var variable = analysis.AllVariables.FirstOrDefault(name => name.StartsWith(ReservedPrefix, StringComparison.OrdinalIgnoreCase));
        if (variable is not null) return variable;

        var userVariable = analysis.Body.Tokens.FirstOrDefault(token =>
            token.Kind == TokenKind.UserVariable && token.Text.Length > 1
            && token.Text[1..].StartsWith(ReservedPrefix, StringComparison.OrdinalIgnoreCase));
        return userVariable?.Text;
    }

    private sealed record CaptureTarget(string Name, string SqlExpression);

    private static List<CaptureTarget> CaptureTargets(IReadOnlyList<VisibleVariable> variables, IReadOnlyList<UserVariableRef> userVariables)
    {
        var targets = new List<CaptureTarget>(variables.Count + userVariables.Count);
        foreach (var variable in variables)
            targets.Add(new CaptureTarget(variable.Name, SqlIdent.Quote(variable.Name)));
        foreach (var userVar in userVariables)
            targets.Add(new CaptureTarget(userVar.Name, userVar.SqlExpression));
        return targets;
    }

    /// <summary>
    /// Builds the engine 0.2.1 pause sequence: begin frame, upload all variables in 16-item batches,
    /// park until resumed, and optionally apply variable overrides via a compact WHILE + CASE loop.
    /// </summary>
    private static string PauseBlock(
        string engine, int unit, string statementIdExpr, string? errorArgs, int catchable,
        IReadOnlyList<CaptureTarget> targets, bool allowOverrides)
    {
        var lines = new List<string>();
        var err = errorArgs ?? "NULL, NULL, NULL";
        lines.Add($"CALL {engine}.dbg_frame_begin({Depth}, {unit}, {statementIdExpr}, {err}, {catchable});");
        lines.Add($"IF {StopVariable} THEN");
        foreach (var batch in VarBatches(engine, targets))
            lines.Add("  " + batch);
        lines.Add($"  CALL {engine}.dbg_pause_park({Depth});");
        if (allowOverrides && targets.Count > 0)
        {
            lines.Add($"  WHILE {OverrideCountVariable} > 0 DO");
            lines.Add($"    CALL {engine}.dbg_pop_override({Depth}, {OverrideNameVariable}, {OverrideValueVariable});");
            lines.Add($"    CASE CONVERT(LOWER({OverrideNameVariable}) USING utf8mb4) COLLATE utf8mb4_general_ci");
            foreach (var target in targets)
                lines.Add($"      WHEN _utf8mb4{SqlLiteral.String(target.Name.ToLowerInvariant())} COLLATE utf8mb4_general_ci THEN SET {target.SqlExpression} := {OverrideValueVariable};");
            lines.Add("      ELSE BEGIN END;");
            lines.Add("    END CASE;");
            lines.Add("  END WHILE;");
        }
        lines.Add("END IF;");
        return string.Join('\n', lines);
    }

    private static string CallerSnapshotBlock(string engine, IReadOnlyList<CaptureTarget> targets)
    {
        var lines = new List<string> { $"CALL {engine}.dbg_frame_vars_clear({Depth});" };
        lines.AddRange(VarBatches(engine, targets));
        return string.Join('\n', lines);
    }

    private static IEnumerable<string> VarBatches(string engine, IReadOnlyList<CaptureTarget> targets)
    {
        for (var offset = 0; offset < targets.Count; offset += BatchSize)
        {
            var pairs = new List<string>(BatchSize);
            var end = Math.Min(offset + BatchSize, targets.Count);
            for (var index = offset; index < end; index++)
                pairs.Add($"{SqlLiteral.String(targets[index].Name)}, {targets[index].SqlExpression}");
            while (pairs.Count < BatchSize) pairs.Add("NULL, NULL");
            yield return $"CALL {engine}.dbg_var_batch({Depth}, {offset}, {string.Join(", ", pairs)});";
        }
    }

    /// <summary>
    /// 1 when an active SQLEXCEPTION handler in an enclosing block would catch an error
    /// raised by the statement: the user may choose not to stop on such errors.
    /// </summary>
    private static int Catchable(StatementInfo statement) => statement.IsSqlExceptionCaught ? 1 : 0;

    private static string RewriteCounters(RoutineBody body, TokenRange range) =>
        RewriteCounters(body, range.FirstIndex, range.LastIndex, range.Start, range.End);

    /// <summary>
    /// The text slice with ROW_COUNT() and FOUND_ROWS() read from user variables that
    /// hold a snapshot instead: the hook call that ran just before would otherwise have
    /// replaced them.
    /// </summary>
    private static string RewriteCounters(RoutineBody body, int firstToken, int lastToken, int startOffset, int endOffset)
    {
        var text = new StringBuilder();
        var tokens = body.Tokens;
        var position = startOffset;
        for (var index = firstToken; index <= lastToken; index++)
        {
            var token = tokens[index];
            string? replacement = null;
            if (token.Kind == TokenKind.Word && index + 2 < tokens.Count
                && tokens[index + 1].IsSymbol("(") && tokens[index + 2].IsSymbol(")"))
            {
                if (token.Is("ROW_COUNT")) replacement = "@" + ReservedPrefix + "rc";
                else if (token.Is("FOUND_ROWS")) replacement = "@" + ReservedPrefix + "fr";
            }
            if (replacement is null) continue;

            text.Append(body.Source, position, token.Start - position);
            text.Append(replacement);
            position = tokens[index + 2].End;
            index += 2;
        }
        text.Append(body.Source, position, endOffset - position);
        return text.ToString();
    }
}

/// <summary>Writers for the two forms of SQL text that cannot be bound as parameters.</summary>
public static class SqlLiteral
{
    /// <summary>A string literal; used for variable names that originate in the user's routine.</summary>
    public static string String(string value) => "'" + value.Replace("\\", "\\\\").Replace("'", "''") + "'";
}
