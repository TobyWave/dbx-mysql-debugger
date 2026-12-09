using System.Globalization;
using System.Text;
using DbxMySqlDebugger.MySql;
using DbxMySqlDebugger.Sql;
using MySqlConnector;

namespace DbxMySqlDebugger.Engine;

/// <summary>Result of evaluating a watch expression or breakpoint condition while paused.</summary>
public sealed record EvalResult(string? Value, bool IsNull, string Type, string? Error = null);

/// <summary>
/// Evaluates read-only MySQL expressions against a paused frame's captured variables, and
/// splits multi-statement preamble SQL scripts safely using <see cref="SqlLexer"/>.
/// </summary>
public static class ExpressionEvaluator
{
    private static readonly HashSet<string> BlockedLeadingKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "INSERT", "UPDATE", "DELETE", "REPLACE", "DROP", "ALTER", "CREATE", "TRUNCATE",
        "GRANT", "REVOKE", "LOCK", "UNLOCK", "KILL", "CALL", "DO", "LOAD", "HANDLER",
        "RENAME", "SET", "START", "BEGIN", "COMMIT", "ROLLBACK", "SAVEPOINT",
        "PREPARE", "EXECUTE", "DEALLOCATE", "SHUTDOWN", "FLUSH", "RESET", "PURGE",
        "INSTALL", "UNINSTALL"
    };

    private const int EvalTimeoutSeconds = 5;
    private const int MaxEvalChars = 8192;

    /// <summary>
    /// Evaluates <paramref name="expression"/> using <paramref name="connection"/> in <paramref name="schema"/>,
    /// substituting references to variables in <paramref name="variables"/> with typed parameters,
    /// and optionally substituting <c>ROW_COUNT()</c>/<c>FOUND_ROWS()</c> with the target connection's snapshots.
    /// </summary>
    public static async Task<EvalResult> EvaluateAsync(
        MySqlConnection connection,
        string schema,
        IReadOnlyList<VariableValue> variables,
        string expression,
        CancellationToken cancellation,
        long? rowCount = null,
        long? foundRows = null,
        long? lastInsertId = null)
    {
        var trimmed = expression.Trim();
        if (trimmed.Length == 0)
            return new EvalResult(null, true, "", "Expression is empty.");

        var tokens = SqlLexer.Tokenize(trimmed);
        if (tokens.Count <= 1)
            return new EvalResult(null, true, "", "Expression is empty.");

        // Trim optional single trailing semicolon.
        var lastIndex = tokens.Count - 2;
        if (tokens[lastIndex].IsSymbol(";")) lastIndex--;
        if (lastIndex < 0)
            return new EvalResult(null, true, "", "Expression is empty.");

        // Reject multi-statement inputs and write/DDL statements.
        for (var i = 0; i <= lastIndex; i++)
        {
            if (tokens[i].IsSymbol(";"))
                return new EvalResult(null, true, "", "Only a single expression or read-only SELECT is allowed.");
            if (tokens[i].Is("OUTFILE") || tokens[i].Is("DUMPFILE"))
                return new EvalResult(null, true, "", "File output clauses are not allowed in watch expressions.");
        }

        var first = tokens[0];
        var isSelect = first.Is("SELECT");
        if (!isSelect && first.Kind == TokenKind.Word && BlockedLeadingKeywords.Contains(first.Text)
            && !(lastIndex >= 1 && tokens[1].IsSymbol("(")))
        {
            return new EvalResult(null, true, "", $"Statement '{first.Text}' is not allowed in read-only evaluation.");
        }

        // Map captured variables case-insensitively.
        var varMap = new Dictionary<string, VariableValue>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in variables)
            varMap[v.Name] = v;

        // Rewrite variable references and ROW_COUNT()/FOUND_ROWS() into bound MySQL parameters.
        var rewritten = new StringBuilder(trimmed.Length + 64);
        var bound = new List<(string ParamName, VariableValue? Variable, long? Scalar)>();
        var cursor = 0;

        for (var i = 0; i <= lastIndex; i++)
        {
            var token = tokens[i];
            var prev = i > 0 ? tokens[i - 1] : null;
            var next = i < lastIndex ? tokens[i + 1] : null;
            VariableValue? matched = null;

            if (token.Kind == TokenKind.Word && i + 2 <= lastIndex
                && tokens[i + 1].IsSymbol("(") && tokens[i + 2].IsSymbol(")"))
            {
                if (token.Is("ROW_COUNT") && rowCount is { } rc)
                {
                    rewritten.Append(trimmed, cursor, token.Start - cursor);
                    var rcParam = $"__ev_{bound.Count}";
                    rewritten.Append('?').Append(rcParam);
                    bound.Add((rcParam, null, rc));
                    cursor = tokens[i + 2].End;
                    i += 2;
                    continue;
                }
                if (token.Is("FOUND_ROWS") && foundRows is { } fr)
                {
                    rewritten.Append(trimmed, cursor, token.Start - cursor);
                    var frParam = $"__ev_{bound.Count}";
                    rewritten.Append('?').Append(frParam);
                    bound.Add((frParam, null, fr));
                    cursor = tokens[i + 2].End;
                    i += 2;
                    continue;
                }
                if (token.Is("LAST_INSERT_ID") && lastInsertId is { } lid)
                {
                    rewritten.Append(trimmed, cursor, token.Start - cursor);
                    var lidParam = $"__ev_{bound.Count}";
                    rewritten.Append('?').Append(lidParam);
                    bound.Add((lidParam, null, lid));
                    cursor = tokens[i + 2].End;
                    i += 2;
                    continue;
                }
            }

            if (token.Kind == TokenKind.UserVariable && token.Text.Length > 1)
            {
                var canonical = "@" + Unquote(token.Text[1..]);
                varMap.TryGetValue(canonical, out matched);
            }
            else if (token.IsAny("NEW", "OLD") && i + 2 <= lastIndex && tokens[i + 1].IsSymbol(".") && tokens[i + 2].IsIdentifier)
            {
                var qualified = $"{token.Text}.{tokens[i + 2].IdentifierText}";
                if (varMap.TryGetValue(qualified, out matched))
                {
                    rewritten.Append(trimmed, cursor, token.Start - cursor);
                    var rowParam = $"__ev_{bound.Count}";
                    rewritten.Append('?').Append(rowParam);
                    bound.Add((rowParam, matched, null));
                    cursor = tokens[i + 2].End;
                    i += 2;
                    continue;
                }
            }
            else if (token.IsIdentifier)
            {
                // Qualify unqualified table names after FROM / JOIN with the routine's schema because
                // dbg_run_target_eval runs inside the helper schema (dbx_mysql_debug).
                if (prev is not null && prev.IsAny("FROM", "JOIN")
                    && !(next is not null && next.IsSymbol("."))
                    && !string.IsNullOrEmpty(schema) && SqlIdent.IsValid(schema))
                {
                    rewritten.Append(trimmed, cursor, token.Start - cursor);
                    rewritten.Append(SqlIdent.QuoteQualified(schema, token.IdentifierText));
                    cursor = token.End;
                    continue;
                }

                var skip = (prev is not null && (prev.IsSymbol(".") || prev.Is("AS") || prev.Is("FROM") || prev.Is("JOIN")))
                    || (next is not null && (next.IsSymbol(".") || next.IsSymbol("(")));
                if (!skip)
                    varMap.TryGetValue(token.IdentifierText, out matched);
            }

            if (matched is null) continue;

            rewritten.Append(trimmed, cursor, token.Start - cursor);
            var paramName = $"__ev_{bound.Count}";
            rewritten.Append('?').Append(paramName);
            bound.Add((paramName, matched, null));
            cursor = token.End;
        }
        rewritten.Append(trimmed, cursor, tokens[lastIndex].End - cursor);

        var sql = isSelect ? rewritten.ToString() : $"SELECT ({rewritten})";

        try
        {
            if (!string.IsNullOrEmpty(schema) && SqlIdent.IsValid(schema))
                await connection.ChangeDatabaseAsync(schema, cancellation);

            await using var command = new MySqlCommand(sql, connection) { CommandTimeout = EvalTimeoutSeconds };
            foreach (var (paramName, variable, scalar) in bound)
            {
                if (variable is not null) command.Parameters.Add(CreateParameter(paramName, variable));
                else command.Parameters.Add(new MySqlParameter(paramName, MySqlDbType.Int64) { Value = scalar ?? 0L });
            }

            await using var reader = await command.ExecuteReaderAsync(cancellation);
            if (!await reader.ReadAsync(cancellation))
                return new EvalResult(null, true, "EMPTY");

            if (reader.FieldCount == 1)
            {
                var dataType = reader.GetDataTypeName(0);
                if (reader.IsDBNull(0)) return new EvalResult(null, true, dataType);
                var raw = MySqlText.Of(reader.GetValue(0));
                if (raw is not null && raw.Length > MaxEvalChars) raw = raw[..MaxEvalChars] + "…";
                return new EvalResult(raw, raw is null, dataType);
            }

            // Multi-column SELECT: render the first row as a compact "col1=val1, col2=val2" summary.
            var parts = new List<string>(reader.FieldCount);
            for (var col = 0; col < reader.FieldCount; col++)
            {
                var colName = reader.GetName(col);
                var val = reader.IsDBNull(col) ? "NULL" : (MySqlText.Of(reader.GetValue(col)) ?? "NULL");
                parts.Add($"{colName}={val}");
            }
            var summary = string.Join(", ", parts);
            if (summary.Length > MaxEvalChars) summary = summary[..MaxEvalChars] + "…";
            return new EvalResult(summary, false, "ROW");
        }
        catch (MySqlException error)
        {
            var msg = error.Number == 1146
                ? $"{error.Message} (Note: if this is a session TEMPORARY TABLE created in the debugged routine, it is private to the target connection and cannot be read from the watch connection.)"
                : error.Message;
            return new EvalResult(null, true, "", msg);
        }
        catch (Exception error)
        {
            return new EvalResult(null, true, "", error.Message);
        }
    }

    /// <summary>Evaluates whether an <see cref="EvalResult"/> is truthy for a conditional breakpoint.</summary>
    public static bool IsTruthy(EvalResult result)
    {
        if (result.IsNull || string.IsNullOrWhiteSpace(result.Value)) return false;
        var text = result.Value.Trim();
        if (text.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
        if (decimal.TryParse(text, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var numeric))
            return numeric != 0m;
        return true;
    }

    /// <summary>Splits a SQL script into individual non-empty statements on top-level semicolons.</summary>
    public static IReadOnlyList<string> SplitStatements(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) return [];
        var tokens = SqlLexer.Tokenize(sql);
        var statements = new List<string>();
        var start = 0;
        var depth = 0;

        for (var i = 0; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.IsSymbol("(")) depth++;
            else if (token.IsSymbol(")") && depth > 0) depth--;
            else if ((token.IsSymbol(";") && depth == 0) || token.Kind == TokenKind.End)
            {
                var slice = sql[start..token.Start].Trim();
                if (slice.Length > 0) statements.Add(slice);
                start = token.End;
            }
        }
        return statements;
    }

    /// <summary>
    /// Returns true when <paramref name="expression"/> references any MySQL system variable
    /// (<c>@@session.*</c>, <c>@@sql_mode</c>, <c>@@autocommit</c>, etc.) which must be read
    /// directly on the target connection to reflect the debugged session's live state.
    /// </summary>
    public static bool ReferencesSessionSystemVariable(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression)) return false;
        var tokens = SqlLexer.Tokenize(expression);
        foreach (var tok in tokens)
        {
            if (tok.Kind == TokenKind.UserVariable && tok.Text.StartsWith("@@", StringComparison.Ordinal))
                return true;
            if (tok.Kind == TokenKind.Symbol && tok.Text == "@@")
                return true;
        }
        return expression.Contains("@@", StringComparison.Ordinal);
    }

    /// <summary>
    /// Builds a zero-result-set SQL statement (<c>SELECT ... INTO @__dbx_dbg_ev_val</c>) safe to
    /// execute via <c>PREPARE/EXECUTE</c> inside <c>dbg_run_target_eval</c> on the target connection,
    /// substituting local variables and counter snapshots with safely escaped SQL literals.
    /// Returns <c>(Sql, Error)</c>.
    /// </summary>
    public static (string? Sql, string? Error) BuildTargetEvalSql(
        string schema,
        IReadOnlyList<VariableValue> variables,
        string expression,
        long? rowCount = null,
        long? foundRows = null,
        long? lastInsertId = null)
    {
        var trimmed = expression.Trim();
        if (trimmed.Length == 0) return (null, "Expression is empty.");

        var tokens = SqlLexer.Tokenize(trimmed);
        if (tokens.Count <= 1) return (null, "Expression is empty.");

        var lastIndex = tokens.Count - 2;
        if (tokens[lastIndex].IsSymbol(";")) lastIndex--;
        if (lastIndex < 0) return (null, "Expression is empty.");

        for (var i = 0; i <= lastIndex; i++)
        {
            if (tokens[i].IsSymbol(";"))
                return (null, "Only a single expression or read-only SELECT is allowed.");
            if (tokens[i].Is("OUTFILE") || tokens[i].Is("DUMPFILE"))
                return (null, "File output clauses are not allowed in watch expressions.");
            if (tokens[i].Is("INTO"))
                return (null, "INTO clauses are not allowed in watch expressions.");
        }

        var first = tokens[0];
        var isSelect = first.Is("SELECT");
        if (!isSelect && first.Kind == TokenKind.Word && BlockedLeadingKeywords.Contains(first.Text)
            && !(lastIndex >= 1 && tokens[1].IsSymbol("(")))
        {
            return (null, $"Statement '{first.Text}' is not allowed in read-only evaluation.");
        }

        // Map local/row variables (leave @user_variables untouched because target connection already holds their live values!).
        var varMap = new Dictionary<string, VariableValue>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in variables)
        {
            if (!v.Name.StartsWith('@'))
                varMap[v.Name] = v;
        }

        var rewritten = new StringBuilder(trimmed.Length + 64);
        var cursor = 0;
        for (var i = 0; i <= lastIndex; i++)
        {
            var token = tokens[i];
            var prev = i > 0 ? tokens[i - 1] : null;
            var next = i < lastIndex ? tokens[i + 1] : null;
            VariableValue? matched = null;

            if (token.Kind == TokenKind.Word && i + 2 <= lastIndex
                && tokens[i + 1].IsSymbol("(") && tokens[i + 2].IsSymbol(")"))
            {
                if (token.Is("ROW_COUNT") && rowCount is { } rc)
                {
                    rewritten.Append(trimmed, cursor, token.Start - cursor);
                    rewritten.Append(rc.ToString(CultureInfo.InvariantCulture));
                    cursor = tokens[i + 2].End;
                    i += 2;
                    continue;
                }
                if (token.Is("FOUND_ROWS") && foundRows is { } fr)
                {
                    rewritten.Append(trimmed, cursor, token.Start - cursor);
                    rewritten.Append(fr.ToString(CultureInfo.InvariantCulture));
                    cursor = tokens[i + 2].End;
                    i += 2;
                    continue;
                }
                if (token.Is("LAST_INSERT_ID") && lastInsertId is { } lid)
                {
                    rewritten.Append(trimmed, cursor, token.Start - cursor);
                    rewritten.Append(lid.ToString(CultureInfo.InvariantCulture));
                    cursor = tokens[i + 2].End;
                    i += 2;
                    continue;
                }
            }

            if (token.IsAny("NEW", "OLD") && i + 2 <= lastIndex && tokens[i + 1].IsSymbol(".") && tokens[i + 2].IsIdentifier)
            {
                var qualified = $"{token.Text}.{tokens[i + 2].IdentifierText}";
                if (varMap.TryGetValue(qualified, out matched))
                {
                    rewritten.Append(trimmed, cursor, token.Start - cursor);
                    rewritten.Append(ToSqlLiteral(matched));
                    cursor = tokens[i + 2].End;
                    i += 2;
                    continue;
                }
            }
            else if (token.IsIdentifier)
            {
                // Qualify unqualified table names after FROM / JOIN with the routine's schema because
                // dbg_run_target_eval runs inside the helper schema (dbx_mysql_debug).
                if (prev is not null && prev.IsAny("FROM", "JOIN")
                    && !(next is not null && next.IsSymbol("."))
                    && !string.IsNullOrEmpty(schema) && SqlIdent.IsValid(schema))
                {
                    rewritten.Append(trimmed, cursor, token.Start - cursor);
                    rewritten.Append(SqlIdent.QuoteQualified(schema, token.IdentifierText));
                    cursor = token.End;
                    continue;
                }

                var skip = (prev is not null && (prev.IsSymbol(".") || prev.Is("AS") || prev.Is("FROM") || prev.Is("JOIN")))
                    || (next is not null && (next.IsSymbol(".") || next.IsSymbol("(")));
                if (!skip)
                    varMap.TryGetValue(token.IdentifierText, out matched);
            }

            if (matched is null) continue;
            rewritten.Append(trimmed, cursor, token.Start - cursor);
            rewritten.Append(ToSqlLiteral(matched));
            cursor = token.End;
        }
        rewritten.Append(trimmed, cursor, tokens[lastIndex].End - cursor);
        var body = rewritten.ToString();

        // Scalar subquery wrapped in CAST(... AS CHAR) guarantees zero result sets AND ensures
        // @__dbx_dbg_ev_val stays STRING_RESULT across calls in MySQL 8.0 (preventing cached INT coercion).
        var finalSql = $"SELECT CAST(({body}) AS CHAR) INTO @__dbx_dbg_ev_val";
        return (finalSql, null);
    }

    private static string ToSqlLiteral(VariableValue variable)
    {
        if (variable.Value is null) return "NULL";
        var text = MySqlText.Of(variable.Value) ?? string.Empty;
        if (!string.IsNullOrEmpty(variable.TypeName) && !variable.TypeName.StartsWith('@'))
        {
            var dbType = MySqlTypes.Of(variable.TypeName);
            if (dbType is MySqlDbType.Int64 or MySqlDbType.UInt64 or MySqlDbType.Int16 or MySqlDbType.Decimal or MySqlDbType.Double
                && decimal.TryParse(text, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out _))
            {
                return text;
            }
        }
        return SqlLiteral.String(text);
    }

    private static MySqlParameter CreateParameter(string name, VariableValue variable)
    {
        if (variable.Value is null)
            return new MySqlParameter(name, DBNull.Value);

        var text = MySqlText.Of(variable.Value) ?? string.Empty;
        if (string.IsNullOrEmpty(variable.TypeName) || variable.TypeName.StartsWith('@'))
            return new MySqlParameter(name, text);

        var dbType = MySqlTypes.Of(variable.TypeName);
        object converted = text;
        try
        {
            converted = dbType switch
            {
                MySqlDbType.Int64 when long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) => l,
                MySqlDbType.Int16 when short.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) => s,
                MySqlDbType.Bit when ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var u) => u,
                MySqlDbType.Decimal when decimal.TryParse(text, NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var d) => d,
                MySqlDbType.Double when double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var f) => f,
                _ => text,
            };
        }
        catch
        {
            converted = text;
        }
        return new MySqlParameter(name, converted);
    }

    private static string Unquote(string text)
    {
        if (text.Length >= 2 && (text[0] is '`' or '\'' or '"') && text[^1] == text[0])
        {
            var q = text[0].ToString();
            return text[1..^1].Replace(q + q, q);
        }
        return text;
    }
}
