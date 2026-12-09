using DbxMySqlDebugger.Sql;

namespace DbxMySqlDebugger.Engine;

/// <summary>Builds the units of a debug session from the routines as the server has them.</summary>
public static class UnitFactory
{
    /// <summary>
    /// Prepares a routine for a session: analyzes its body, finds the procedures it calls
    /// and instruments it. Nothing is sent to the server; the session replaces the routine
    /// when it starts.
    /// </summary>
    /// <param name="createStatement">The routine as SHOW CREATE returns it.</param>
    /// <param name="sqlMode">The sql_mode recorded for the routine. Its text is read under it, and the session settings are created under it again when it is replaced and put back.</param>
    /// <param name="characterSetClient">The character set recorded for the routine.</param>
    /// <param name="collationConnection">The collation recorded for the routine.</param>
    /// <exception cref="SqlParseException">The routine body cannot be parsed, or the routine uses the reserved prefix. The line is one of the whole statement, as it is shown.</exception>
    public static Unit Create(
        int id, string objectType, string schema, string name, string createStatement, string engineSchema,
        string sqlMode = "", string characterSetClient = "", string collationConnection = "", bool includeExitStop = false,
        string? attachSessionId = null, int attachParkSecs = 3600)
    {
        RoutineParts? parts = null;
        try
        {
            parts = RoutineInstrumentation.Split(createStatement, sqlMode);
            var isLockless = objectType.Equals("FUNCTION", StringComparison.OrdinalIgnoreCase)
                || objectType.Equals("TRIGGER", StringComparison.OrdinalIgnoreCase);
            var isTrigger = objectType.Equals("TRIGGER", StringComparison.OrdinalIgnoreCase);
            var allowsNewRowOverride = isTrigger && IsBeforeInsertOrUpdateTrigger(parts.Header, parts.NoBackslashEscapes, parts.AnsiQuotes);
            var wantExitStop = includeExitStop && !objectType.Equals("FUNCTION", StringComparison.OrdinalIgnoreCase);
            var analysis = RoutineInstrumentation.Analyze(parts, wantExitStop);
            var instrumented = isLockless
                ? RoutineInstrumentation.InstrumentLockless(
                    parts, analysis, id, engineSchema,
                    includeTriggerRowRefs: isTrigger,
                    allowNewRowOverride: allowsNewRowOverride,
                    attachSessionId: attachSessionId,
                    attachParkSecs: attachParkSecs)
                : RoutineInstrumentation.Instrument(parts, analysis, id, engineSchema, attachSessionId, attachParkSecs);
            var callTargets = isLockless ? new Dictionary<int, RoutineReference>() : BuildCallTargets(analysis, parts.HeaderLines);
            var functionCalls = BuildFunctionCalls(analysis, parts.HeaderLines);
            var dmlTargets = BuildDmlTargets(analysis);
            var tempTables = ExtractTempTables(analysis.Body.Tokens);
            return new Unit
            {
                Id = id,
                ObjectType = objectType,
                Schema = schema,
                Name = name,
                IsLockless = isLockless,
                AllowsNewRowOverride = allowsNewRowOverride,
                LocklessVarNames = instrumented.LocklessVarNames,
                TempTables = tempTables,
                OriginalStatement = createStatement.TrimEnd(),
                InstrumentedStatement = instrumented.CreateStatement,
                SqlMode = sqlMode,
                CharacterSetClient = characterSetClient,
                CollationConnection = collationConnection,
                Parameters = parts.Parameters,
                Statements = instrumented.Statements,
                Scope = analysis.Statements.ToDictionary(statement => statement.Id, statement => (IReadOnlyList<VisibleVariable>)statement.Variables),
                // The parser numbers the lines of the body; the routine is shown as a whole.
                References = isLockless
                    ? []
                    : ReferenceAnalyzer.Find(analysis.Body)
                        .Select(reference => reference with { Line = reference.Line + parts.HeaderLines })
                        .ToArray(),
                CallTargets = callTargets,
                FunctionCalls = functionCalls,
                DmlTargets = dmlTargets,
            };
        }
        catch (SqlParseException failure)
        {
            // The line is said as the user sees it, in the whole statement and not in its body.
            throw failure.At(failure.Line + (parts?.HeaderLines ?? 0));
        }
    }

    /// <summary>
    /// Decides whether a standalone SQL script should run in client-side direct mode (zero DDL,
    /// supports USE / DDL / TEMPORARY TABLE / Set Next Statement) or wrapped as a temporary stored
    /// procedure (supports DECLARE / IF / WHILE / LOOP / HANDLER compound blocks).
    /// </summary>
    public static bool ShouldUseDirectScript(string script, string? requestedMode)
    {
        if (string.Equals(requestedMode, "direct", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(requestedMode, "procedure", StringComparison.OrdinalIgnoreCase)) return false;

        var tokens = SqlLexer.Tokenize(script);
        for (var i = 0; i < tokens.Count - 1; i++)
        {
            var tok = tokens[i];
            if (tok.Is("DECLARE")) return false;
            if (tok.Is("BEGIN") && !(tokens[i + 1].IsSymbol(";") || tokens[i + 1].IsAny("WORK", "TRANSACTION")))
                return false;
            if (tok.Is("IF") && !tokens[i + 1].IsSymbol("(") && !tokens[i + 1].IsAny("EXISTS", "NOT"))
                return false;
            if (tok.IsAny("WHILE", "REPEAT", "LOOP"))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Builds a direct client-side SQL script unit (zero temporary procedure DDL on the server,
    /// works without CREATE ROUTINE privilege, supports USE / DDL / TEMPORARY TABLE / Set Next Statement,
    /// and still extracts CALL / function / DML trigger targets for F11 Step Into).
    /// </summary>
    public static Unit CreateDirectScript(int id, string schema, string displayName, string script, int startLineOffset = 0)
    {
        var normalized = script.Replace("\r\n", "\n").TrimEnd();
        if (string.IsNullOrWhiteSpace(normalized))
            throw new SqlParseException("The SQL script is empty.", 1, 0);

        var tokens = SqlLexer.Tokenize(normalized);
        if (tokens.Count < 2)
            throw new SqlParseException("The SQL script has no executable statements.", 1, 0);

        var directStatements = new List<DirectScriptStatement>();
        var statementMaps = new List<StatementMap>();
        var callTargets = new Dictionary<int, RoutineReference>();
        var functionCalls = new Dictionary<int, IReadOnlyList<RoutineReference>>();
        var dmlTargets = new Dictionary<int, IReadOnlyList<DmlTableTarget>>();
        var references = new List<RoutineReference>();
        var seenRefs = new HashSet<RoutineIdentity>();

        var stmtFirstIdx = -1;
        var parenDepth = 0;

        void Flush(int firstIdx, int lastIdx)
        {
            if (firstIdx < 0 || lastIdx < firstIdx) return;
            var firstTok = tokens[firstIdx];
            var lastTok = tokens[lastIdx];
            var slice = normalized[firstTok.Start..lastTok.End].Trim();
            if (slice.Length == 0) return;

            var stmtId = directStatements.Count;
            var line = firstTok.Line + startLineOffset;
            var endLine = lastTok.Line + startLineOffset;
            directStatements.Add(new DirectScriptStatement(stmtId, line, endLine, slice));
            statementMaps.Add(new StatementMap(stmtId, line, endLine));

            // CALL target
            if (firstTok.Is("CALL") && firstIdx + 1 <= lastIdx && tokens[firstIdx + 1].IsIdentifier)
            {
                RoutineReference callRef;
                if (firstIdx + 3 <= lastIdx && tokens[firstIdx + 2].IsSymbol(".") && tokens[firstIdx + 3].IsIdentifier)
                    callRef = new RoutineReference(tokens[firstIdx + 1].IdentifierText, tokens[firstIdx + 3].IdentifierText, tokens[firstIdx + 3].Line);
                else
                    callRef = new RoutineReference(null, tokens[firstIdx + 1].IdentifierText, tokens[firstIdx + 1].Line);
                callTargets[stmtId] = callRef;
                if (seenRefs.Add(new RoutineIdentity("PROCEDURE", callRef.Schema ?? string.Empty, callRef.Name)))
                    references.Add(callRef);
            }

            // Candidate user-defined function calls
            var fns = CollectFunctionCallsInRange(tokens, firstIdx, lastIdx, headerLines: 0);
            if (fns.Count > 0) functionCalls[stmtId] = fns;

            // DML trigger targets
            var dmls = CollectDmlTargetsInRange(tokens, firstIdx, lastIdx);
            if (dmls.Count > 0) dmlTargets[stmtId] = dmls;
        }

        for (var i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (tok.Kind == TokenKind.End)
            {
                if (stmtFirstIdx >= 0) Flush(stmtFirstIdx, i - 1);
                break;
            }
            if (tok.IsSymbol(";"))
            {
                if (parenDepth == 0)
                {
                    if (stmtFirstIdx >= 0) Flush(stmtFirstIdx, i - 1);
                    stmtFirstIdx = -1;
                }
                continue;
            }
            if (stmtFirstIdx < 0) stmtFirstIdx = i;
            if (tok.IsSymbol("(")) parenDepth++;
            else if (tok.IsSymbol(")") && parenDepth > 0) parenDepth--;
        }

        if (directStatements.Count == 0)
            throw new SqlParseException("The SQL script has no executable statements.", 1, 0);

        // Extract all referenced @user_variables for live Variables panel capture.
        var userVarSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var userVars = new List<UserVariableRef>();
        foreach (var tok in tokens)
        {
            if (tok.Kind != TokenKind.UserVariable || tok.Text.Length <= 1) continue;
            var rawBody = tok.Text[1..];
            var unquoted = rawBody.Length >= 2 && (rawBody[0] is '`' or '\'' or '"') && rawBody[^1] == rawBody[0]
                ? rawBody[1..^1].Replace(rawBody[0].ToString() + rawBody[0], rawBody[0].ToString())
                : rawBody;
            if (string.IsNullOrEmpty(unquoted) || unquoted.StartsWith(Instrumenter.ReservedPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            var canonical = "@" + unquoted;
            if (userVarSeen.Add(canonical))
                userVars.Add(new UserVariableRef(canonical, tok.Text));
        }

        return new Unit
        {
            Id = id,
            ObjectType = "PROCEDURE",
            Schema = schema,
            Name = displayName,
            IsDirectScript = true,
            DirectStatements = directStatements,
            DirectUserVariables = userVars,
            OriginalStatement = normalized,
            InstrumentedStatement = normalized,
            SqlMode = string.Empty,
            CharacterSetClient = string.Empty,
            CollationConnection = string.Empty,
            Parameters = [],
            Statements = statementMaps,
            Scope = statementMaps.ToDictionary(s => s.Id, _ => (IReadOnlyList<VisibleVariable>)[]),
            References = references,
            CallTargets = callTargets,
            FunctionCalls = functionCalls,
            DmlTargets = dmlTargets,
        };
    }

    /// <summary>
    /// Wraps a standalone multi-statement SQL script in a temporary stored procedure so it
    /// can be debugged line-by-line (including stepping into called stored procedures) with
    /// exact 1-based line numbers matching the script text.
    /// </summary>
    public static Unit CreateScript(int id, string schema, string tempName, string script, string engineSchema, bool includeExitStop = false, int startLineOffset = 0)
    {
        var normalized = script.Replace("\r\n", "\n").TrimEnd();
        if (string.IsNullOrWhiteSpace(normalized))
            throw new SqlParseException("The SQL script is empty.", 1, 0);

        var tokens = SqlLexer.Tokenize(normalized);
        if (tokens.Count < 2)
            throw new SqlParseException("The SQL script has no executable statements.", 1, 0);

        var firstReal = tokens[0];
        var lastReal = tokens[^2];
        var isAlreadyBlock = firstReal.Is("BEGIN") && lastReal.Is("END");

        string wrapped;
        int lineShift;
        if (isAlreadyBlock)
        {
            wrapped = $"CREATE PROCEDURE {MySql.SqlIdent.Quote(tempName)}()\n{normalized}";
            lineShift = 1;
        }
        else
        {
            var body = lastReal.IsSymbol(";") ? normalized : normalized + "\n;";
            wrapped = $"CREATE PROCEDURE {MySql.SqlIdent.Quote(tempName)}()\nBEGIN\n{body}\nEND";
            lineShift = 2;
        }

        try
        {
            var raw = Create(id, "PROCEDURE", schema, tempName, wrapped, engineSchema, includeExitStop: includeExitStop && isAlreadyBlock);
            return new Unit
            {
                Id = raw.Id,
                ObjectType = "PROCEDURE",
                Schema = raw.Schema,
                Name = raw.Name,
                IsTemporary = true,
                OriginalStatement = normalized,
                InstrumentedStatement = raw.InstrumentedStatement,
                SqlMode = raw.SqlMode,
                CharacterSetClient = raw.CharacterSetClient,
                CollationConnection = raw.CollationConnection,
                Parameters = [],
                Statements = raw.Statements.Select(s => s with
                {
                    Line = Math.Max(1, s.Line - lineShift + startLineOffset),
                    EndLine = Math.Max(1, s.EndLine - lineShift + startLineOffset)
                }).ToArray(),
                Scope = raw.Scope,
                References = raw.References.Select(r => r with { Line = Math.Max(1, r.Line - lineShift + startLineOffset) }).ToArray(),
                CallTargets = raw.CallTargets.ToDictionary(kv => kv.Key, kv => kv.Value with { Line = Math.Max(1, kv.Value.Line - lineShift + startLineOffset) }),
                FunctionCalls = raw.FunctionCalls.ToDictionary(
                    kv => kv.Key,
                    kv => (IReadOnlyList<RoutineReference>)kv.Value.Select(r => r with { Line = Math.Max(1, r.Line - lineShift + startLineOffset) }).ToArray()),
                DmlTargets = raw.DmlTargets,
                TempTables = raw.TempTables,
            };
        }
        catch (SqlParseException failure)
        {
            throw failure.At(Math.Max(1, failure.Line - lineShift));
        }
    }

    /// <summary>
    /// Wraps a MySQL EVENT's <c>DO</c> body in a temporary stored procedure so it can be stepped
    /// interactively without disturbing the live event scheduler, while preserving original EVENT
    /// source and exact 1-based line numbers.
    /// </summary>
    public static Unit CreateEvent(
        int id, string schema, string eventName, string tempProcName, string createEventStatement,
        string engineSchema, string sqlMode = "", string characterSetClient = "", string collationConnection = "", bool includeExitStop = false)
    {
        RoutineParts? parts = null;
        try
        {
            parts = RoutineInstrumentation.Split(createEventStatement, sqlMode);
            var wrapped = $"CREATE PROCEDURE {MySql.SqlIdent.Quote(tempProcName)}()\n{parts.Body.TrimEnd()}";
            var raw = Create(id, "PROCEDURE", schema, tempProcName, wrapped, engineSchema, sqlMode, characterSetClient, collationConnection, includeExitStop);
            // `wrapped` has 1 header line; original CREATE EVENT has `parts.HeaderLines` header lines.
            var shift = parts.HeaderLines - 1;
            return new Unit
            {
                Id = raw.Id,
                ObjectType = "EVENT",
                Schema = schema,
                Name = eventName,
                ExecutionName = tempProcName,
                IsTemporary = true,
                OriginalStatement = createEventStatement.TrimEnd(),
                InstrumentedStatement = raw.InstrumentedStatement,
                SqlMode = sqlMode,
                CharacterSetClient = characterSetClient,
                CollationConnection = collationConnection,
                Parameters = [],
                Statements = raw.Statements.Select(s => s with
                {
                    Line = Math.Max(1, s.Line + shift),
                    EndLine = Math.Max(1, s.EndLine + shift)
                }).ToArray(),
                Scope = raw.Scope,
                References = raw.References.Select(r => r with { Line = Math.Max(1, r.Line + shift) }).ToArray(),
                CallTargets = raw.CallTargets.ToDictionary(kv => kv.Key, kv => kv.Value with { Line = Math.Max(1, kv.Value.Line + shift) }),
                FunctionCalls = raw.FunctionCalls.ToDictionary(
                    kv => kv.Key,
                    kv => (IReadOnlyList<RoutineReference>)kv.Value.Select(r => r with { Line = Math.Max(1, r.Line + shift) }).ToArray()),
                DmlTargets = raw.DmlTargets,
                TempTables = raw.TempTables,
            };
        }
        catch (SqlParseException failure)
        {
            throw failure.At(Math.Max(1, failure.Line + (parts?.HeaderLines ?? 0) - 1));
        }
    }

    private static readonly HashSet<string> NonUserFunctionHeads = new(StringComparer.OrdinalIgnoreCase)
    {
        "IN", "NOT", "EXISTS", "VALUES", "VALUE", "IF", "CASE", "CAST", "CONVERT", "CHAR", "BINARY",
        "COUNT", "SUM", "AVG", "MIN", "MAX", "GROUP_CONCAT", "JSON_ARRAYAGG", "JSON_OBJECTAGG",
        "COALESCE", "IFNULL", "NULLIF", "GREATEST", "LEAST", "CONCAT", "CONCAT_WS", "SUBSTR", "SUBSTRING",
        "SUBSTRING_INDEX", "LEFT", "RIGHT", "TRIM", "LTRIM", "RTRIM", "LENGTH", "CHAR_LENGTH", "UPPER", "LOWER",
        "REPLACE", "INSTR", "LOCATE", "LPAD", "RPAD", "REPEAT", "REVERSE", "FORMAT", "MD5", "SHA1", "SHA2", "UUID",
        "ABS", "CEIL", "CEILING", "FLOOR", "ROUND", "TRUNCATE", "MOD", "POW", "POWER", "SQRT", "RAND", "SIGN",
        "NOW", "CURDATE", "CURTIME", "CURRENT_TIMESTAMP", "SYSDATE", "UNIX_TIMESTAMP", "FROM_UNIXTIME",
        "DATE", "TIME", "YEAR", "MONTH", "DAY", "HOUR", "MINUTE", "SECOND", "DATEDIFF", "TIMEDIFF",
        "DATE_ADD", "DATE_SUB", "DATE_FORMAT", "STR_TO_DATE", "TIMESTAMPDIFF", "TIMESTAMPADD", "LAST_DAY",
        "JSON_EXTRACT", "JSON_UNQUOTE", "JSON_OBJECT", "JSON_ARRAY", "JSON_SET", "JSON_INSERT", "JSON_REPLACE",
        "JSON_REMOVE", "JSON_CONTAINS", "JSON_LENGTH", "JSON_TYPE", "JSON_VALID", "JSON_KEYS", "JSON_SEARCH",
        "ROW_COUNT", "FOUND_ROWS", "LAST_INSERT_ID", "CONNECTION_ID", "DATABASE", "SCHEMA", "USER", "CURRENT_USER", "VERSION",
        "GET_LOCK", "RELEASE_LOCK", "IS_FREE_LOCK", "IS_USED_LOCK", "SLEEP", "BENCHMARK", "INET_ATON", "INET_NTOA",
        "INT", "INTEGER", "BIGINT", "SMALLINT", "TINYINT", "MEDIUMINT", "DECIMAL", "NUMERIC", "FLOAT", "DOUBLE",
        "VARCHAR", "CHAR", "VARBINARY", "BLOB", "TEXT", "ENUM", "SET", "DATETIME", "TIMESTAMP", "BIT",
        "PRIMARY", "UNIQUE", "KEY", "INDEX", "FOREIGN", "REFERENCES", "USING", "OVER", "PARTITION", "MATCH", "AGAINST"
    };

    /// <summary>
    /// Collects candidate user-defined stored function calls (<c>[schema.]fn(...)</c>) per statement
    /// so Step Into can dynamically instrument and step into functions from procedures/scripts.
    /// </summary>
    private static IReadOnlyDictionary<int, IReadOnlyList<RoutineReference>> BuildFunctionCalls(RoutineAnalysis analysis, int headerLines)
    {
        var tokens = analysis.Body.Tokens;
        var map = new Dictionary<int, IReadOnlyList<RoutineReference>>();

        foreach (var statement in analysis.Statements)
        {
            int firstIdx, lastIdx;
            switch (statement.Kind)
            {
                case StatementKind.Simple when statement.Node is SimpleStatement simple:
                    firstIdx = simple.FirstToken;
                    lastIdx = simple.LastToken;
                    break;
                case StatementKind.IfBranch when statement.Node is IfNode ifNode && ifNode.Branches[statement.BranchIndex].Condition is { } ifCond:
                    firstIdx = ifCond.FirstIndex;
                    lastIdx = ifCond.LastIndex;
                    break;
                case StatementKind.WhileCondition when statement.Node is WhileNode whileNode:
                    firstIdx = whileNode.Condition.FirstIndex;
                    lastIdx = whileNode.Condition.LastIndex;
                    break;
                case StatementKind.RepeatCondition when statement.Node is RepeatNode repeatNode:
                    firstIdx = repeatNode.Condition.FirstIndex;
                    lastIdx = repeatNode.Condition.LastIndex;
                    break;
                case StatementKind.CaseHeader when statement.Node is CaseNode caseNode && caseNode.Selector is { } sel:
                    firstIdx = sel.FirstIndex;
                    lastIdx = sel.LastIndex;
                    break;
                default:
                    continue;
            }

            var found = CollectFunctionCallsInRange(tokens, firstIdx, lastIdx, headerLines);
            if (found.Count > 0) map[statement.Id] = found;
        }
        return map;
    }

    private static List<RoutineReference> CollectFunctionCallsInRange(
        IReadOnlyList<Token> tokens, int firstIdx, int lastIdx, int headerLines)
    {
        Token At(int index) => tokens[Math.Min(Math.Max(index, 0), tokens.Count - 1)];
        var found = new List<RoutineReference>();
        var seen = new HashSet<RoutineIdentity>();
        for (var i = firstIdx; i <= lastIdx; i++)
        {
            var tok = At(i);
            if (!tok.IsIdentifier) continue;
            var prev = i > firstIdx ? At(i - 1) : null;
            if (prev is not null && (prev.IsAny("CALL", "INTO", "TABLE", "FROM", "JOIN", "UPDATE", "DELETE", "REPLACE", "PROCEDURE", "FUNCTION", "TRIGGER", "CREATE", "ALTER", "DROP") || prev.IsSymbol(".")))
                continue;

            if (i + 3 <= lastIdx && At(i + 1).IsSymbol(".") && At(i + 2).IsIdentifier && At(i + 3).IsSymbol("("))
            {
                var fnSchema = tok.IdentifierText;
                var fnName = At(i + 2).IdentifierText;
                if (seen.Add(new RoutineIdentity("FUNCTION", fnSchema, fnName)))
                    found.Add(new RoutineReference(fnSchema, fnName, At(i + 2).Line + headerLines));
                i += 2;
                continue;
            }

            if (i + 1 <= lastIdx && At(i + 1).IsSymbol("("))
            {
                var fnName = tok.IdentifierText;
                if (NonUserFunctionHeads.Contains(fnName)) continue;
                if (seen.Add(new RoutineIdentity("FUNCTION", string.Empty, fnName)))
                    found.Add(new RoutineReference(null, fnName, tok.Line + headerLines));
            }
        }
        return found;
    }

    /// <summary>
    /// Identifies target tables of INSERT / REPLACE / UPDATE / DELETE statements so Step Into
    /// can dynamically instrument and step into matching table triggers.
    /// </summary>
    private static IReadOnlyDictionary<int, IReadOnlyList<DmlTableTarget>> BuildDmlTargets(RoutineAnalysis analysis)
    {
        var tokens = analysis.Body.Tokens;
        var map = new Dictionary<int, IReadOnlyList<DmlTableTarget>>();
        foreach (var statement in analysis.Statements)
        {
            if (statement.Kind != StatementKind.Simple || statement.Node is not SimpleStatement simple) continue;
            var list = CollectDmlTargetsInRange(tokens, simple.FirstToken, simple.LastToken);
            if (list.Count > 0) map[statement.Id] = list;
        }
        return map;
    }

    private static List<DmlTableTarget> CollectDmlTargetsInRange(IReadOnlyList<Token> tokens, int firstIdx, int lastIdx)
    {
        Token At(int index) => tokens[Math.Min(Math.Max(index, 0), tokens.Count - 1)];

        static (string? Schema, string Table, int NextIndex)? ReadTableRef(IReadOnlyList<Token> toks, int index, int last)
        {
            if (index > last || !toks[index].IsIdentifier) return null;
            var first = toks[index].IdentifierText;
            if (index + 2 <= last && toks[index + 1].IsSymbol(".") && toks[index + 2].IsIdentifier)
                return (first, toks[index + 2].IdentifierText, index + 3);
            return (null, first, index + 1);
        }

        var i = firstIdx;
        var head = At(i);
        var list = new List<DmlTableTarget>();

        if (head.IsAny("INSERT", "REPLACE"))
        {
            var isReplace = head.Is("REPLACE");
            i++;
            while (i <= lastIdx && At(i).IsAny("LOW_PRIORITY", "DELAYED", "HIGH_PRIORITY", "IGNORE", "INTO")) i++;
            if (ReadTableRef(tokens, i, lastIdx) is { } tbl)
            {
                list.Add(new DmlTableTarget(tbl.Schema, tbl.Table, "INSERT"));
                if (isReplace) list.Add(new DmlTableTarget(tbl.Schema, tbl.Table, "DELETE"));
                // INSERT ... ON DUPLICATE KEY UPDATE may fire BEFORE/AFTER UPDATE triggers too.
                for (var k = tbl.NextIndex; k + 3 <= lastIdx; k++)
                {
                    if (At(k).Is("ON") && At(k + 1).Is("DUPLICATE") && At(k + 2).Is("KEY") && At(k + 3).Is("UPDATE"))
                    {
                        list.Add(new DmlTableTarget(tbl.Schema, tbl.Table, "UPDATE"));
                        break;
                    }
                }
            }
        }
        else if (head.Is("UPDATE"))
        {
            i++;
            while (i <= lastIdx && At(i).IsAny("LOW_PRIORITY", "IGNORE")) i++;
            if (ReadTableRef(tokens, i, lastIdx) is { } tbl)
            {
                list.Add(new DmlTableTarget(tbl.Schema, tbl.Table, "UPDATE"));
                // Also capture JOINed tables in multi-table UPDATE statements before SET.
                for (var k = tbl.NextIndex; k <= lastIdx && !At(k).Is("SET"); k++)
                {
                    if (At(k).Is("JOIN") && ReadTableRef(tokens, k + 1, lastIdx) is { } joined)
                        list.Add(new DmlTableTarget(joined.Schema, joined.Table, "UPDATE"));
                }
            }
        }
        else if (head.Is("DELETE"))
        {
            i++;
            while (i <= lastIdx && At(i).IsAny("LOW_PRIORITY", "QUICK", "IGNORE")) i++;
            if (i <= lastIdx && At(i).Is("FROM"))
            {
                i++;
                if (ReadTableRef(tokens, i, lastIdx) is { } tbl)
                    list.Add(new DmlTableTarget(tbl.Schema, tbl.Table, "DELETE"));
            }
            else
            {
                while (i <= lastIdx && !At(i).Is("FROM")) i++;
                if (i <= lastIdx && At(i).Is("FROM"))
                {
                    i++;
                    if (ReadTableRef(tokens, i, lastIdx) is { } tbl)
                        list.Add(new DmlTableTarget(tbl.Schema, tbl.Table, "DELETE"));
                }
            }
        }

        return list;
    }

    /// <summary>
    /// Maps each <c>CALL [schema.]proc(...)</c> statement id to its exact target procedure so
    /// on-demand (lazy) debugging can instrument a callee right when the user steps into it.
    /// </summary>
    private static IReadOnlyDictionary<int, RoutineReference> BuildCallTargets(RoutineAnalysis analysis, int headerLines)
    {
        var tokens = analysis.Body.Tokens;
        var map = new Dictionary<int, RoutineReference>();
        Token At(int index) => tokens[Math.Min(index, tokens.Count - 1)];

        foreach (var statement in analysis.Statements)
        {
            if (statement.Kind != StatementKind.Simple || statement.Node is not SimpleStatement simple) continue;
            var i = simple.FirstToken;
            if (!At(i).Is("CALL") || !At(i + 1).IsIdentifier) continue;
            if (At(i + 2).IsSymbol(".") && At(i + 3).IsIdentifier)
                map[statement.Id] = new RoutineReference(At(i + 1).IdentifierText, At(i + 3).IdentifierText, At(i + 3).Line + headerLines);
            else
                map[statement.Id] = new RoutineReference(null, At(i + 1).IdentifierText, At(i + 1).Line + headerLines);
        }
        return map;
    }

    private static bool IsBeforeInsertOrUpdateTrigger(string header, bool noBackslashEscapes, bool ansiQuotes)
    {
        var tokens = SqlLexer.Tokenize(header, noBackslashEscapes, ansiQuotes);
        for (var i = 0; i + 1 < tokens.Count; i++)
        {
            if (tokens[i].Is("BEFORE") && tokens[i + 1].IsAny("INSERT", "UPDATE"))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Extracts temporary table names and their column names (or <c>LIKE:schema.table</c> markers)
    /// from <c>CREATE TEMPORARY TABLE</c> statements so paused sessions can preview target-private
    /// temporary tables cleanly without returning result sets.
    /// </summary>
    internal static IReadOnlyDictionary<string, IReadOnlyList<string>> ExtractTempTables(IReadOnlyList<Token> tokens)
    {
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var count = tokens.Count;
        Token At(int idx) => tokens[Math.Min(Math.Max(idx, 0), count - 1)];

        for (var i = 0; i + 3 < count; i++)
        {
            if (!At(i).Is("CREATE") || !At(i + 1).Is("TEMPORARY") || !At(i + 2).Is("TABLE")) continue;
            var p = i + 3;
            if (At(p).Is("IF") && At(p + 1).Is("NOT") && At(p + 2).Is("EXISTS")) p += 3;
            if (!At(p).IsIdentifier) continue;

            var tblName = At(p).IdentifierText;
            p++;
            if (At(p).IsSymbol(".") && At(p + 1).IsIdentifier)
            {
                tblName = At(p + 1).IdentifierText;
                p += 2;
            }

            if (At(p).Is("LIKE"))
            {
                p++;
                if (At(p).IsIdentifier)
                {
                    var baseFirst = At(p).IdentifierText;
                    if (At(p + 1).IsSymbol(".") && At(p + 2).IsIdentifier)
                        map[tblName] = [$"LIKE:{baseFirst}.{At(p + 2).IdentifierText}"];
                    else
                        map[tblName] = [$"LIKE:{baseFirst}"];
                }
                continue;
            }

            if (At(p).IsSymbol("("))
            {
                var cols = new List<string>();
                var depth = 0;
                var expectCol = true;
                for (var k = p + 1; k < count; k++)
                {
                    var tok = At(k);
                    if (tok.Kind == TokenKind.End) break;
                    if (tok.IsSymbol("(")) { depth++; expectCol = false; continue; }
                    if (tok.IsSymbol(")"))
                    {
                        if (depth == 0) break;
                        depth--;
                        continue;
                    }
                    if (depth == 0 && tok.IsSymbol(",")) { expectCol = true; continue; }
                    if (depth == 0 && expectCol)
                    {
                        expectCol = false;
                        if (tok.IsIdentifier && !tok.IsAny("PRIMARY", "UNIQUE", "KEY", "INDEX", "FULLTEXT", "SPATIAL", "CONSTRAINT", "FOREIGN", "CHECK"))
                            cols.Add(tok.IdentifierText);
                    }
                }
                if (cols.Count > 0) map[tblName] = cols;
                continue;
            }

            // CREATE TEMPORARY TABLE t [AS] SELECT col1 [AS alias1], ...
            if (At(p).Is("AS")) p++;
            if (At(p).Is("SELECT"))
            {
                var cols = ParseSelectAliases(tokens, p + 1);
                if (cols.Count > 0) map[tblName] = cols;
            }
        }
        return map;
    }

    private static List<string> ParseSelectAliases(IReadOnlyList<Token> tokens, int startIdx)
    {
        var cols = new List<string>();
        var depth = 0;
        var itemStart = startIdx;
        var count = tokens.Count;
        Token At(int idx) => tokens[Math.Min(Math.Max(idx, 0), count - 1)];

        void FlushItem(int from, int to)
        {
            if (to < from) return;
            var last = At(to);
            if (last.IsSymbol("*")) return;
            if (last.IsIdentifier)
                cols.Add(last.IdentifierText);
        }

        for (var i = startIdx; i < count; i++)
        {
            var tok = At(i);
            if (tok.Kind == TokenKind.End || (depth == 0 && (tok.IsSymbol(";") || tok.IsAny("FROM", "WHERE", "GROUP", "ORDER", "LIMIT", "UNION"))))
            {
                FlushItem(itemStart, i - 1);
                break;
            }
            if (tok.IsSymbol("(")) depth++;
            else if (tok.IsSymbol(")") && depth > 0) depth--;
            else if (depth == 0 && tok.IsSymbol(","))
            {
                FlushItem(itemStart, i - 1);
                itemStart = i + 1;
            }
        }
        return cols;
    }
}
