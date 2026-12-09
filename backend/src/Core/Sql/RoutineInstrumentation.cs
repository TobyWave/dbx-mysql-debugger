using System.Text;
using DbxMySqlDebugger.Sql;

namespace DbxMySqlDebugger.Sql;

/// <summary>A CREATE PROCEDURE or CREATE FUNCTION statement, as SHOW CREATE returns it, split in two.</summary>
/// <param name="Header">Everything before the body: DEFINER, name, parameters, characteristics.</param>
/// <param name="Body">The compound statement, or the single statement, that is the routine.</param>
/// <param name="NoBackslashEscapes">Whether the text is to be read with NO_BACKSLASH_ESCAPES: a backslash is then an ordinary character in strings.</param>
/// <param name="AnsiQuotes">Whether the text is to be read with ANSI_QUOTES: a double-quoted name is then an identifier.</param>
public sealed record RoutineParts(
    string Header, string Body, IReadOnlyList<ParameterInfo> Parameters, bool NoBackslashEscapes, bool AnsiQuotes, bool OracleMode = false)
{
    /// <summary>The lines the header takes in the whole statement; body lines come after them.</summary>
    public int HeaderLines { get; init; }

    /// <summary>Optional schema qualifier parsed from the CREATE header.</summary>
    public string? Schema { get; init; }

    /// <summary>Routine name parsed from the CREATE header.</summary>
    public string? Name { get; init; }

    /// <summary>The statement as it was.</summary>
    public string Original => Header + Body;
}

/// <summary>An instrumented routine: the statement that installs it, and the map back to the original source.</summary>
public sealed record InstrumentedUnit(string CreateStatement, IReadOnlyList<StatementMap> Statements)
{
    public IReadOnlyDictionary<int, IReadOnlyList<string>> LocklessVarNames { get; init; } =
        new Dictionary<int, IReadOnlyList<string>>();
}

public static class RoutineInstrumentation
{
    /// <summary>
    /// Splits the statement into its header and its body. The header is kept verbatim,
    /// so the DEFINER, the security type and the characteristics of the routine stay what
    /// they were when the instrumented version is installed.
    /// </summary>
    /// <param name="sqlMode">
    /// The sql_mode the server recorded for the routine, as SHOW CREATE reports it. The
    /// text is read under it: the server writes the header with double-quoted names when
    /// it has ANSI_QUOTES, and backslashes mean nothing special in strings when it has
    /// NO_BACKSLASH_ESCAPES.
    /// </param>
    public static RoutineParts Split(string createStatement, string sqlMode = "")
    {
        var noBackslashEscapes = HasMode(sqlMode, "NO_BACKSLASH_ESCAPES");
        var ansiQuotes = HasMode(sqlMode, "ANSI_QUOTES");
        var oracleMode = HasMode(sqlMode, "ORACLE");
        var tokens = SqlLexer.Tokenize(createStatement, noBackslashEscapes, ansiQuotes);
        var index = 0;

        void Expect(string word)
        {
            if (!tokens[index].Is(word)) throw Failure($"Expected {word}", tokens[index]);
            index++;
        }

        Expect("CREATE");
        // Skip optional OR REPLACE and DEFINER = user@host without parsing DEFINER: the account
        // contains '@', which the lexer reads as a user variable.
        while (tokens[index].Kind != TokenKind.End && !tokens[index].IsAny("PROCEDURE", "FUNCTION", "TRIGGER", "EVENT", "PACKAGE"))
        {
            if (tokens[index].IsSymbol(";")) throw Failure("Expected PROCEDURE, FUNCTION, TRIGGER or EVENT", tokens[index]);
            index++;
        }
        if (!tokens[index].IsAny("PROCEDURE", "FUNCTION", "TRIGGER", "EVENT", "PACKAGE"))
            throw Failure("Expected PROCEDURE, FUNCTION, TRIGGER or EVENT", tokens[index]);
        var isTrigger = tokens[index].Is("TRIGGER");
        var isEvent = tokens[index].Is("EVENT");
        var isPackage = tokens[index].Is("PACKAGE");
        index++;
        if (isPackage && tokens[index].Is("BODY")) index++;

        // MariaDB supports IF NOT EXISTS on PROCEDURE, FUNCTION, TRIGGER, EVENT and PACKAGE.
        if (tokens[index].Is("IF") && index + 2 < tokens.Count && tokens[index + 1].Is("NOT") && tokens[index + 2].Is("EXISTS"))
            index += 3;

        // `schema`.`name`, schema.name or name
        if (!tokens[index].IsIdentifier) throw Failure("Expected a routine name", tokens[index]);
        var firstIdent = tokens[index].IdentifierText;
        index++;
        string? parsedSchema = null;
        string parsedName = firstIdent;
        if (tokens[index].IsSymbol("."))
        {
            index++;
            if (!tokens[index].IsIdentifier) throw Failure("Expected a routine name", tokens[index]);
            parsedSchema = firstIdent;
            parsedName = tokens[index].IdentifierText;
            index++;
        }

        var parameters = new List<ParameterInfo>();
        if (isTrigger)
        {
            // Advance past FOR EACH ROW [FOLLOWS|PRECEDES other_trigger]
            while (tokens[index].Kind != TokenKind.End)
            {
                if (tokens[index].Is("FOR")
                    && index + 2 < tokens.Count
                    && tokens[index + 1].Is("EACH")
                    && tokens[index + 2].Is("ROW"))
                {
                    index += 3;
                    break;
                }
                index++;
            }
            if (tokens[index].IsAny("FOLLOWS", "PRECEDES") && index + 1 < tokens.Count)
            {
                index += 2;
            }
        }
        else if (isEvent)
        {
            // Advance past ON SCHEDULE ... [ON COMPLETION ...] [ENABLE|DISABLE] [COMMENT ...] DO
            var parenDepth = 0;
            while (tokens[index].Kind != TokenKind.End)
            {
                if (tokens[index].IsSymbol("(")) parenDepth++;
                else if (tokens[index].IsSymbol(")") && parenDepth > 0) parenDepth--;
                else if (parenDepth == 0 && tokens[index].Is("DO"))
                {
                    index++;
                    break;
                }
                index++;
            }
            if (tokens[index].Kind == TokenKind.End)
                throw Failure("Expected DO followed by the event body", tokens[index]);
        }
        else
        {
            if (tokens[index].IsSymbol("("))
            {
                index++;
                if (!tokens[index].IsSymbol(")"))
                {
                    while (true)
                    {
                        parameters.Add(ParseParameter(createStatement, tokens, ref index, oracleMode));
                        if (!tokens[index].IsSymbol(",")) break;
                        index++;
                    }
                }
                if (!tokens[index].IsSymbol(")")) throw Failure("Expected ')' after the parameters", tokens[index]);
                index++;
            }

            // Characteristics, in any order, up to the body (or Oracle-mode IS/AS).
            while (tokens[index].Kind != TokenKind.End
                && !tokens[index].Is("BEGIN")
                && !IsLabel(tokens, index)
                && !(oracleMode && tokens[index].IsAny("IS", "AS")))
            {
                index++;
            }
        }

        // A routine body can have a label. It is part of the body: the parser reads it, and
        // checks that the label after END, when one is written, is the same.
        var bodyStart = tokens[index].Start;
        var headerLines = createStatement.AsSpan(0, bodyStart).Count('\n');
        var header = createStatement[..bodyStart].TrimEnd();
        var body = createStatement[bodyStart..];
        return new RoutineParts(header, body, parameters, noBackslashEscapes, ansiQuotes, oracleMode)
        {
            HeaderLines = headerLines,
            Schema = parsedSchema,
            Name = parsedName,
        };
    }

    /// <summary>Whether an sql_mode as the server reports it, names separated by commas, has the given one.</summary>
    private static bool HasMode(string sqlMode, string name) =>
        sqlMode.Split(',').Any(mode => string.Equals(mode.Trim(), name, StringComparison.OrdinalIgnoreCase));

    private static bool IsLabel(IReadOnlyList<Token> tokens, int index) =>
        tokens[index].IsIdentifier && tokens[index + 1].IsSymbol(":");

    /// <summary>
    /// Analyzes the routine: its statements and the variables in scope at each of them.
    /// Nothing is sent to the server.
    /// </summary>
    public static RoutineAnalysis Analyze(RoutineParts parts, bool includeExitStop = false)
    {
        // SHOW CREATE returns the body without a terminating semicolon; the parser takes
        // a body that ends without one.
        var analysis = RoutineAnalyzer.Analyze(
            SqlParser.ParseBody(parts.Body.TrimEnd(), parts.NoBackslashEscapes, parts.AnsiQuotes, parts.OracleMode),
            parts.Parameters,
            includeExitStop);
        if (Instrumenter.FindReservedName(analysis) is { } reserved)
            throw new SqlParseException($"The routine uses the reserved name {reserved}; rename it to debug this routine.", 1, 0);
        return analysis;
    }

    /// <summary>
    /// Instruments the routine: returns the statement that installs the instrumented
    /// version, with the original header, and the map from statement ids to source lines.
    /// Lines refer to the whole statement, as it is shown to the user.
    /// </summary>
    /// <param name="sqlMode">The sql_mode recorded for the routine; see <see cref="Split"/>.</param>
    public static InstrumentedUnit Instrument(string createStatement, int unit, string engineSchema, string sqlMode = "", bool includeExitStop = false) =>
        Instrument(Split(createStatement, sqlMode), unit, engineSchema, includeExitStop);

    /// <summary>Instruments a routine that was split already.</summary>
    public static InstrumentedUnit Instrument(RoutineParts parts, int unit, string engineSchema, bool includeExitStop = false) =>
        Instrument(parts, Analyze(parts, includeExitStop), unit, engineSchema);

    /// <summary>Instruments a routine that was already split and analyzed, avoiding duplicate parsing.</summary>
    public static InstrumentedUnit Instrument(
        RoutineParts parts, RoutineAnalysis analysis, int unit, string engineSchema,
        string? attachSessionId = null, int attachParkSecs = 3600)
    {
        var instrumented = Instrumenter.Build(analysis, unit, engineSchema, attachSessionId, attachParkSecs);

        // The parser numbers the lines of the body; the routine is shown as a whole, so
        // the lines are shifted by those the header takes.
        return new InstrumentedUnit(
            parts.Header + "\n" + instrumented.Text,
            ShiftLines(instrumented.Statements, parts.HeaderLines));
    }

    /// <summary>Instruments a Stored Function or Trigger with zero-table lockless hooks (plus InnoDB override support).</summary>
    public static InstrumentedUnit InstrumentLockless(
        RoutineParts parts, RoutineAnalysis analysis, int unit, string engineSchema,
        bool includeTriggerRowRefs = false, bool allowNewRowOverride = false,
        string? attachSessionId = null, int attachParkSecs = 3600)
    {
        var instrumented = Instrumenter.BuildLockless(
            analysis, unit, engineSchema, includeTriggerRowRefs, allowNewRowOverride, attachSessionId, attachParkSecs);
        return new InstrumentedUnit(
            parts.Header + "\n" + instrumented.Text,
            ShiftLines(instrumented.Statements, parts.HeaderLines))
        {
            LocklessVarNames = instrumented.LocklessVarNames,
        };
    }

    /// <summary>Moves statement lines down by the lines that precede the body.</summary>
    public static IReadOnlyList<StatementMap> ShiftLines(IReadOnlyList<StatementMap> statements, int headerLines) =>
        statements.Select(statement => statement with { Line = statement.Line + headerLines, EndLine = statement.EndLine + headerLines }).ToArray();

    private static ParameterInfo ParseParameter(string statement, IReadOnlyList<Token> tokens, ref int index, bool oracleMode)
    {
        var isOutput = false;
        var isInputOutput = false;
        string name;

        if (tokens[index].IsAny("IN", "OUT", "INOUT"))
        {
            isInputOutput = tokens[index].Is("INOUT");
            isOutput = tokens[index].IsAny("OUT", "INOUT");
            index++;
            if (!tokens[index].IsIdentifier) throw Failure("Expected a parameter name", tokens[index]);
            name = tokens[index].IdentifierText;
            index++;
        }
        else
        {
            if (!tokens[index].IsIdentifier) throw Failure("Expected a parameter name", tokens[index]);
            name = tokens[index].IdentifierText;
            index++;
            // MariaDB SQL_MODE=ORACLE: direction follows the parameter name (`p_id IN INT`, `p_x IN OUT VARCHAR2(20)`).
            if (oracleMode && tokens[index].IsAny("IN", "OUT", "INOUT"))
            {
                if (tokens[index].Is("INOUT"))
                {
                    isOutput = true;
                    isInputOutput = true;
                    index++;
                }
                else if (tokens[index].Is("OUT"))
                {
                    isOutput = true;
                    index++;
                }
                else if (tokens[index].Is("IN"))
                {
                    index++;
                    if (tokens[index].Is("OUT"))
                    {
                        isOutput = true;
                        isInputOutput = true;
                        index++;
                    }
                }
                if (tokens[index].Is("NOCOPY")) index++;
            }
        }

        // The data type, with its optional (n, m) and options such as UNSIGNED or CHARSET.
        // Stop before MariaDB/Oracle parameter DEFAULT or := initializers.
        var typeStart = index;
        var typeEndIndex = index - 1;
        var depth = 0;
        var inDefault = false;
        while (tokens[index].Kind != TokenKind.End && !(depth == 0 && (tokens[index].IsSymbol(",") || tokens[index].IsSymbol(")"))))
        {
            if (tokens[index].IsSymbol("(")) depth++;
            else if (tokens[index].IsSymbol(")")) depth--;
            else if (depth == 0 && !inDefault && (tokens[index].Is("DEFAULT") || tokens[index].IsSymbol(":=")))
            {
                inDefault = true;
            }
            if (!inDefault) typeEndIndex = index;
            index++;
        }
        if (typeEndIndex < typeStart) throw Failure("Expected a data type", tokens[typeStart]);
        // As the server writes it, such as DECIMAL(12, 2), and not a space between every token.
        var typeName = statement[tokens[typeStart].Start..tokens[typeEndIndex].End];

        return new ParameterInfo(name, typeName, isOutput, isInputOutput);
    }

    private static SqlParseException Failure(string message, Token token) => new(message, token.Line, token.Start);
}
