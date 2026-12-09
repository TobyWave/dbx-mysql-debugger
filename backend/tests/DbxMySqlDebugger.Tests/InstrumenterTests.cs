using System.Text.RegularExpressions;
using DbxMySqlDebugger.Sql;

namespace DbxMySqlDebugger.Tests;

public class InstrumenterTests
{
    private const string Engine = "dbx_mysql_debug";
    private const string Depth = "`__dbx_dbg_depth`";
    private const string Stmt = "`__dbx_dbg_stmt`";
    private const string Guard = "DECLARE CONTINUE HANDLER FOR SQLEXCEPTION BEGIN END;";

    private const string Transfer = """
        BEGIN
          DECLARE v_balance DECIMAL(12, 2);
          -- keep the two updates atomic
          SELECT balance INTO v_balance FROM account WHERE id = from_id;
          IF v_balance < amount THEN
            SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'insufficient funds';
          END IF;
          lp: LOOP
            UPDATE account SET balance = balance - amount WHERE id = from_id;
            SET moved = moved + ROW_COUNT();
            IF moved >= amount THEN LEAVE lp; END IF;
          END LOOP lp;
        END
        """;

    private static InstrumentedRoutine Build(string body, params (string Name, string Type)[] parameters)
    {
        var analysis = RoutineAnalyzer.Analyze(
            SqlParser.ParseBody(body),
            parameters.Select(parameter => new ParameterInfo(parameter.Name, parameter.Type, false)).ToArray());
        var result = Instrumenter.Build(analysis, 7, Engine);

        // Setting DBX_DUMP_INSTRUMENTED to a directory writes every result there for inspection.
        if (Environment.GetEnvironmentVariable("DBX_DUMP_INSTRUMENTED") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, $"{Interlocked.Increment(ref dumps):D3}.sql"), result.Text);
        }
        return result;
    }

    private static int dumps;

    /// <summary>The arguments of a variable batch call inside a statement's pause block.</summary>
    private static string PauseArguments(string text, int statement, string kind)
    {
        var leading = kind == "error" ? "`__dbx_dbg_en`, `__dbx_dbg_es`, `__dbx_dbg_em`" : "NULL, NULL, NULL";
        var stmtExpr = kind == "error" ? $"(?:{statement}|{Regex.Escape(Stmt)})" : statement.ToString();
        var match = Regex.Match(
            text,
            $@"dbg_frame_begin\({Regex.Escape(Depth)}, 7, {stmtExpr}, {leading}, [01]\);.*?dbg_var_batch\({Regex.Escape(Depth)}, 0, (?<args>[^;]*)\);",
            RegexOptions.Singleline);
        Assert.True(match.Success, $"No {kind} pause var batch for statement {statement}.");
        return match.Groups["args"].Value;
    }

    /// <summary>All catchable flags emitted on error pause calls in source order.</summary>
    private static string[] CatchableFlags(string text) =>
        Regex.Matches(text, $@"dbg_frame_begin\({Regex.Escape(Depth)}, 7, (?:\d+|{Regex.Escape(Stmt)}), `__dbx_dbg_en`, `__dbx_dbg_es`, `__dbx_dbg_em`, (?<flag>[01])\);")
            .Select(match => match.Groups["flag"].Value)
            .ToArray();

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    [Fact]
    public void Puts_a_check_and_shared_block_error_handler_around_statements()
    {
        var result = Build(Transfer, ("from_id", "int"), ("amount", "decimal(12,2)"), ("moved", "int"));

        Assert.Equal(7, result.Statements.Count);
        Assert.Equal(7, Count(result.Text, $"CALL `{Engine}`.dbg_check({Depth}, 7,"));
        // The entry snapshot and one after every simple statement.
        Assert.Equal(6, Count(result.Text, "SET @__dbx_dbg_rc := ROW_COUNT(), @__dbx_dbg_fr := FOUND_ROWS();"));
        // 7 normal pause checks + 1 shared block-level error handler (instead of 5 per-statement wrappers!).
        Assert.Equal(8, Count(result.Text, $"CALL `{Engine}`.dbg_frame_begin("));
        Assert.Equal(8, Count(result.Text, $"CALL `{Engine}`.dbg_pause_park("));
        // No per-statement CONTINUE error wrappers needed when there is no active CONTINUE error handler.
        Assert.Equal(0, Count(result.Text, "DECLARE CONTINUE HANDLER FOR SQLEXCEPTION\n"));
        // One for the shared block error handler, plus the top-level exit handler.
        Assert.Equal(2, Count(result.Text, "RESIGNAL;"));
        Assert.Equal(2, Count(result.Text, "DECLARE EXIT HANDLER FOR SQLEXCEPTION\n"));
        Assert.StartsWith("BEGIN\n  DECLARE `__dbx_dbg_depth` INT DEFAULT 0;\n", result.Text);
        Assert.EndsWith($"CALL `{Engine}`.dbg_leave({Depth});\n  END;\nEND", result.Text);
    }

    [Fact]
    public void Maps_statement_ids_to_the_lines_of_the_original_source()
    {
        var result = Build(Transfer);

        Assert.Equal(
            [(0, 4, 4), (1, 5, 5), (2, 6, 6), (3, 9, 9), (4, 10, 10), (5, 11, 11), (6, 11, 11)],
            result.Statements.Select(statement => (statement.Id, statement.Line, statement.EndLine)));
    }

    [Fact]
    public void Keeps_the_users_text_and_comments_verbatim()
    {
        var result = Build(Transfer);

        Assert.Contains("-- keep the two updates atomic\n", result.Text);
        Assert.Contains("SELECT balance INTO v_balance FROM account WHERE id = from_id;", result.Text);
        Assert.Contains("SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'insufficient funds';", result.Text);
        Assert.Contains("END LOOP lp;\n  END;\nEND;\n", result.Text);
    }

    [Fact]
    public void Guards_every_hook_call_so_a_broken_engine_cannot_break_the_routine()
    {
        var result = Build("BEGIN\n  DECLARE a INT;\n  SET a = 1;\nEND");
        var lines = result.Text.Split('\n');

        // combined entry (depth+enter), combined check+pause, block error pause, leave on normal exit and leave on uncaught error: 5 guarded blocks.
        Assert.Equal(5, lines.Count(line => line.Trim() == Guard));
        // Every hook line sits inside a guarded block (preceded by a Guard at shallower/equal indentation).
        var hookIndices = lines.Select((line, index) => (line, index))
            .Where(pair => pair.line.Contains($"`{Engine}`.dbg_"))
            .Select(pair => pair.index)
            .ToArray();
        Assert.True(hookIndices.Length >= 7);
        Assert.All(hookIndices, idx =>
        {
            var foundGuard = false;
            for (var back = idx - 1; back >= 0 && back >= idx - 14; back--)
            {
                if (lines[back].Trim() == Guard) { foundGuard = true; break; }
            }
            Assert.True(foundGuard, $"Hook at line {idx} is not inside a guarded block: {lines[idx]}");
        });
    }

    [Fact]
    public void Reads_ROW_COUNT_and_FOUND_ROWS_from_the_snapshot_but_leaves_LAST_INSERT_ID_alone()
    {
        var result = Build("""
            BEGIN
              UPDATE account SET balance = balance - 1 WHERE id = 1;
              SET a = ROW_COUNT(), b = FOUND_ROWS(), c = LAST_INSERT_ID(), d = row_count() * 2;
            END
            """, ("a", "int"), ("b", "int"), ("c", "int"), ("d", "int"));

        Assert.Contains("SET a = @__dbx_dbg_rc, b = @__dbx_dbg_fr, c = LAST_INSERT_ID(), d = @__dbx_dbg_rc * 2;", result.Text);
        // Outside the snapshot statements themselves no counter call is left.
        Assert.DoesNotContain("ROW_COUNT()", result.Text.Replace("@__dbx_dbg_rc := ROW_COUNT()", string.Empty));
        Assert.DoesNotContain("FOUND_ROWS()", result.Text.Replace("@__dbx_dbg_fr := FOUND_ROWS()", string.Empty));
    }

    [Fact]
    public void Hands_the_engine_the_variables_in_scope_parameters_first()
    {
        var result = Build("""
            BEGIN
              DECLARE v_outer INT DEFAULT 0;
              BEGIN
                DECLARE v_inner VARCHAR(10) DEFAULT '';
                SET v_inner = 'x';
              END;
              SET v_outer = 1;
            END
            """, ("p_count", "int"));

        Assert.StartsWith("'p_count', `p_count`, 'v_outer', `v_outer`, 'v_inner', `v_inner`", PauseArguments(result.Text, 0, "pause"));
        Assert.StartsWith("'p_count', `p_count`, 'v_outer', `v_outer`, NULL, NULL", PauseArguments(result.Text, 1, "pause"));
    }

    [Fact]
    public void Passes_the_same_variables_on_the_error_path()
    {
        var result = Build("BEGIN\n  DECLARE a INT;\n  SET a = 1;\nEND");

        Assert.Equal(PauseArguments(result.Text, 0, "pause"), PauseArguments(result.Text, 0, "error"));
    }

    [Fact]
    public void Pads_the_arguments_to_the_engines_batch_size_and_emits_multiple_batches_for_many_variables()
    {
        var result = Build("BEGIN\n  DECLARE a INT;\n  SET a = 1;\nEND");

        var arguments = PauseArguments(result.Text, 0, "pause");
        Assert.StartsWith("'a', `a`, ", arguments);
        Assert.Equal(
            string.Join(", ", Enumerable.Repeat("NULL, NULL", Instrumenter.BatchSize - 1)),
            arguments["'a', `a`, ".Length..]);

        // 35 variables must spill across 3 batches (0, 16, 32) without dropping any variable.
        var decls = string.Join('\n', Enumerable.Range(1, 35).Select(i => $"  DECLARE v{i} INT DEFAULT {i};"));
        var many = Build($"BEGIN\n{decls}\n  SET v35 = v1 + 1;\nEND");
        Assert.Contains($"dbg_var_batch({Depth}, 0, 'v1', `v1`", many.Text);
        Assert.Contains($"dbg_var_batch({Depth}, 16, 'v17', `v17`", many.Text);
        Assert.Contains($"dbg_var_batch({Depth}, 32, 'v33', `v33`, 'v34', `v34`, 'v35', `v35`", many.Text);
    }

    [Fact]
    public void Marks_only_errors_a_user_handler_would_catch_as_catchable()
    {
        // A handler covers regular statements in its own block and nested blocks, but never
        // errors raised inside its own body (only an outer block's handler catches those).
        var result = Build("""
            BEGIN
              DECLARE a INT DEFAULT 0;
              DECLARE b INT DEFAULT 0;
              DECLARE c INT DEFAULT 0;
              DECLARE f INT DEFAULT 0;
              BEGIN
                DECLARE EXIT HANDLER FOR SQLEXCEPTION
                BEGIN
                  BEGIN
                    DECLARE CONTINUE HANDLER FOR SQLEXCEPTION SET a = 1;
                    SET a = 2;
                  END;
                  SET b = 2;
                END;
                SET c = 3;
              END;
              BEGIN
                DECLARE CONTINUE HANDLER FOR NOT FOUND SET c = 4;
                SET f = 6;
              END;
            END
            """);

        // Block & per-statement error handlers in source order:
        // outer block (0), block with EXIT HANDLER (1), EXIT handler body block (0),
        // Stmt 0 single-stmt handler body (0), Stmt 1 under CONTINUE HANDLER (1),
        // NOT FOUND block (0), Stmt 4 NOT FOUND handler body (0).
        Assert.Equal(["0", "0", "0", "1", "1", "0", "0"], CatchableFlags(result.Text));
        // Statement 1 (under CONTINUE HANDLER FOR SQLEXCEPTION) keeps its individual CONTINUE wrapper.
        Assert.Contains($"dbg_frame_begin({Depth}, 7, 1, `__dbx_dbg_en`, `__dbx_dbg_es`, `__dbx_dbg_em`, 1);", result.Text);
    }

    [Fact]
    public void A_statement_directly_inside_a_handler_is_not_catchable_by_it()
    {
        var result = Build("""
            BEGIN
              DECLARE x INT DEFAULT 0;
              DECLARE EXIT HANDLER FOR SQLEXCEPTION SET x = 1;
              SET x = 2;
            END
            """);

        // Stmt 0 (SET x = 1) is the single-statement handler body -> 0; outer block (SET x = 2) -> 1.
        Assert.Equal(["0", "1"], CatchableFlags(result.Text));
    }

    [Fact]
    public void Keeps_a_single_statement_handler_body_as_one_statement()
    {
        var result = Build("""
            BEGIN
              DECLARE done INT DEFAULT 0;
              DECLARE CONTINUE HANDLER FOR NOT FOUND SET done = 1;
              SET done = 0;
            END
            """);

        Assert.Contains(
            $"DECLARE CONTINUE HANDLER FOR NOT FOUND BEGIN\nBEGIN\n  {Guard}\n  SET {Stmt} := 0, `__dbx_dbg_err` := 0;\n  CALL `{Engine}`.dbg_check({Depth}, 7, 0);",
            result.Text);
        Assert.Contains(
            "  SET done = 1;\nEND;\nSET @__dbx_dbg_rc := ROW_COUNT(), @__dbx_dbg_fr := FOUND_ROWS();\nEND\n;",
            result.Text);
    }

    [Fact]
    public void Wraps_a_single_statement_body_in_a_block()
    {
        var result = Build("SET NEW.x = n * 2", ("n", "int"));

        Assert.StartsWith("BEGIN\n  DECLARE `__dbx_dbg_depth` INT DEFAULT 0;", result.Text);
        Assert.Contains("  SET NEW.x = n * 2;\nEND;\n", result.Text);
        Assert.Single(result.Statements);
    }

    [Fact]
    public void Reads_the_error_diagnostics_first_with_variables_declared_at_top_level()
    {
        var result = Build("BEGIN\n  DECLARE a INT;\n  SET a = 1;\nEND");

        Assert.Contains("DECLARE `__dbx_dbg_es` VARCHAR(5) DEFAULT '00000';", result.Text);
        Assert.Contains("DECLARE `__dbx_dbg_en` INT DEFAULT 0;", result.Text);
        Assert.Contains("DECLARE `__dbx_dbg_em` VARCHAR(128) DEFAULT '';", result.Text);
        var handlerIdx = result.Text.IndexOf("DECLARE EXIT HANDLER FOR SQLEXCEPTION\n    BEGIN", StringComparison.Ordinal);
        Assert.True(handlerIdx > 0);
        var handlerBody = result.Text[handlerIdx..];
        var diagIdx = handlerBody.IndexOf("GET DIAGNOSTICS CONDITION 1 `__dbx_dbg_es` = RETURNED_SQLSTATE, `__dbx_dbg_en` = MYSQL_ERRNO, `__dbx_dbg_em` = MESSAGE_TEXT;", StringComparison.Ordinal);
        var frameIdx = handlerBody.IndexOf("dbg_frame_begin(", StringComparison.Ordinal);
        var resignalIdx = handlerBody.IndexOf("RESIGNAL;", StringComparison.Ordinal);
        Assert.True(diagIdx > 0 && frameIdx > diagIdx && resignalIdx > frameIdx);
    }

    [Fact]
    public void Finds_variables_that_use_the_reserved_prefix()
    {
        var clean = RoutineAnalyzer.Analyze(SqlParser.ParseBody("BEGIN DECLARE a INT; SET a = @other; END"), []);
        var declared = RoutineAnalyzer.Analyze(SqlParser.ParseBody("BEGIN DECLARE __DBX_DBG_X INT; SET a = 1; END"), []);
        var userVariable = RoutineAnalyzer.Analyze(SqlParser.ParseBody("BEGIN SET @__dbx_dbg_x = 1; END"), []);

        Assert.Null(Instrumenter.FindReservedName(clean));
        Assert.Equal("__DBX_DBG_X", Instrumenter.FindReservedName(declared));
        Assert.Equal("@__dbx_dbg_x", Instrumenter.FindReservedName(userVariable));
    }

    [Fact]
    public void Result_still_parses_and_keeps_every_user_statement_in_its_place()
    {
        const string source = """
            main: BEGIN
              DECLARE v_id INT DEFAULT 0;
              DECLARE done INT DEFAULT 0;
              DECLARE cur CURSOR FOR SELECT id FROM account ORDER BY id;
              DECLARE CONTINUE HANDLER FOR NOT FOUND SET done = 1;
              DECLARE EXIT HANDLER FOR SQLEXCEPTION
              BEGIN
                ROLLBACK;
                RESIGNAL;
              END;
              OPEN cur;
              lp: LOOP
                FETCH cur INTO v_id;
                IF done = 1 THEN LEAVE lp; END IF;
                CASE v_id
                  WHEN 1 THEN UPDATE account SET balance = balance + 1 WHERE id = v_id;
                  ELSE BEGIN SET v_id = v_id + 1; END;
                END CASE;
              END LOOP lp;
              CLOSE cur;
            END main
            """;
        var result = Build(source);

        var instrumented = Strip.Generated(Strip.Annotations(Outline.Of(result.Text)));

        Assert.Equal(Strip.Annotations(Outline.Of(source)), instrumented);
    }

    [Fact]
    public void Matches_the_golden_text_for_a_small_routine()
    {
        var result = Build("BEGIN\n  DECLARE a INT;\n  SET a = ROW_COUNT();\nEND");
        var padding = string.Concat(Enumerable.Repeat(", NULL, NULL", Instrumenter.BatchSize - 1));
        var varBatch = $"CALL `{Engine}`.dbg_var_batch({Depth}, 0, 'a', `a`{padding});";

        var expected = string.Join('\n', new[]
        {
            "BEGIN",
            "  DECLARE `__dbx_dbg_depth` INT DEFAULT 0;",
            "  DECLARE `__dbx_dbg_stmt` INT DEFAULT 0;",
            "  DECLARE `__dbx_dbg_err` TINYINT DEFAULT 0;",
            "  DECLARE `__dbx_dbg_es` VARCHAR(5) DEFAULT '00000';",
            "  DECLARE `__dbx_dbg_en` INT DEFAULT 0;",
            "  DECLARE `__dbx_dbg_em` VARCHAR(128) DEFAULT '';",
            "  DECLARE EXIT HANDLER FOR SQLEXCEPTION",
            "  BEGIN",
            "    BEGIN",
            $"      {Guard}",
            $"      CALL `{Engine}`.dbg_leave({Depth});",
            "    END;",
            "    RESIGNAL;",
            "  END;",
            "  SET @__dbx_dbg_rc := ROW_COUNT(), @__dbx_dbg_fr := FOUND_ROWS();",
            "  BEGIN",
            $"    {Guard}",
            $"    SET {Depth} := `{Engine}`.dbg_depth();",
            $"    CALL `{Engine}`.dbg_enter({Depth}, 7);",
            "  END;",
            "BEGIN",
            "  DECLARE a INT;",
            "  BEGIN",
            "    DECLARE EXIT HANDLER FOR SQLEXCEPTION",
            "    BEGIN",
            "      GET DIAGNOSTICS CONDITION 1 `__dbx_dbg_es` = RETURNED_SQLSTATE, `__dbx_dbg_en` = MYSQL_ERRNO, `__dbx_dbg_em` = MESSAGE_TEXT;",
            "      IF `__dbx_dbg_err` = 0 THEN",
            "        SET `__dbx_dbg_err` := 1;",
            "        BEGIN",
            $"          {Guard}",
            $"          CALL `{Engine}`.dbg_frame_begin({Depth}, 7, {Stmt}, `__dbx_dbg_en`, `__dbx_dbg_es`, `__dbx_dbg_em`, 0);",
            "          IF @__dbx_dbg_stop THEN",
            $"            {varBatch}",
            $"            CALL `{Engine}`.dbg_pause_park({Depth});",
            "          END IF;",
            "        END;",
            "      END IF;",
            "      RESIGNAL;",
            "    END;",
            "  BEGIN",
            $"    {Guard}",
            $"    SET {Stmt} := 0, `__dbx_dbg_err` := 0;",
            $"    CALL `{Engine}`.dbg_check({Depth}, 7, 0);",
            "    IF @__dbx_dbg_w THEN",
            $"      CALL `{Engine}`.dbg_frame_begin({Depth}, 7, 0, NULL, NULL, NULL, 0);",
            "      IF @__dbx_dbg_stop THEN",
            $"        {varBatch}",
            $"        CALL `{Engine}`.dbg_pause_park({Depth});",
            "        WHILE @__dbx_dbg_ov > 0 DO",
            $"          CALL `{Engine}`.dbg_pop_override({Depth}, @__dbx_dbg_on, @__dbx_dbg_ovv);",
            "          CASE CONVERT(LOWER(@__dbx_dbg_on) USING utf8mb4) COLLATE utf8mb4_general_ci",
            "            WHEN _utf8mb4'a' COLLATE utf8mb4_general_ci THEN SET `a` := @__dbx_dbg_ovv;",
            "            ELSE BEGIN END;",
            "          END CASE;",
            "        END WHILE;",
            "      END IF;",
            "    END IF;",
            "  END;",
            "  SET a = @__dbx_dbg_rc;",
            "  SET @__dbx_dbg_rc := ROW_COUNT(), @__dbx_dbg_fr := FOUND_ROWS();",
            "  END;",
            "END;",
            "  BEGIN",
            $"    {Guard}",
            $"    CALL `{Engine}`.dbg_leave({Depth});",
            "  END;",
            "END",
        });

        Assert.Equal(expected, result.Text);
    }

    [Fact]
    public void Keeps_large_routine_instrumentation_compact_with_shared_block_handler_and_case_overrides()
    {
        var decls = string.Join('\n', Enumerable.Range(1, 30).Select(i => $"  DECLARE v{i} INT DEFAULT {i};"));
        var stmts = string.Join('\n', Enumerable.Range(1, 100).Select(i => $"  SET v{(i % 30) + 1} = v{(i % 30) + 1} + {i};"));
        var result = Build($"BEGIN\n{decls}\n{stmts}\nEND");

        Assert.Equal(100, result.Statements.Count);
        // Only 1 shared block EXIT handler + 1 top-level EXIT handler (instead of 100 per-statement error handlers!)
        Assert.Equal(2, Count(result.Text, "DECLARE EXIT HANDLER FOR SQLEXCEPTION\n"));
        Assert.Equal(0, Count(result.Text, "DECLARE CONTINUE HANDLER FOR SQLEXCEPTION\n"));
        // Uses compact WHILE + CASE override loop instead of 100 * 30 = 3000 dbg_read_override CALLs!
        Assert.Equal(100, Count(result.Text, "dbg_pop_override("));
        Assert.Equal(0, Count(result.Text, "dbg_read_override("));
    }

    [Fact]
    public void Reads_a_routine_created_with_ansi_quotes_under_that_mode()
    {
        // SHOW CREATE writes the header with double quotes when the sql_mode of the
        // routine has ANSI_QUOTES; the body is read under the same mode.
        const string create = """
            CREATE DEFINER="root"@"localhost" PROCEDURE "p"(IN a INT)
            BEGIN
              DECLARE v VARCHAR(10) DEFAULT "abc";
              SET v = 'x';
            END
            """;
        const string mode = "PIPES_AS_CONCAT,ANSI_QUOTES,STRICT_TRANS_TABLES";

        var instrumented = RoutineInstrumentation.Instrument(create, 1, Engine, mode);

        // The header is kept as the server wrote it, and the lines are those of the whole statement.
        Assert.StartsWith("CREATE DEFINER=\"root\"@\"localhost\" PROCEDURE \"p\"(IN a INT)\n", instrumented.CreateStatement);
        Assert.Equal(new[] { 4 }, instrumented.Statements.Select(statement => statement.Line));
        var parts = RoutineInstrumentation.Split(create, mode);
        Assert.Equal("a", parts.Parameters.Single().Name);
        // The declaration before it is read under the mode too: "abc" is a name there, not a string.
        Assert.Equal(new[] { ("a", "INT"), ("v", "VARCHAR(10)") },
            RoutineInstrumentation.Analyze(parts).Statements.Single().Variables.Select(variable => (variable.Name, variable.TypeName)));
        // Read under the default mode the quoted name is a string, which is no routine name.
        var failure = Assert.Throws<SqlParseException>(() => RoutineInstrumentation.Split(create));
        Assert.Contains("Expected a routine name", failure.Message);
    }
}

internal static class Strip
{
    private static readonly Regex GeneratedLine = new(@"^STMT \d+ (CALL |IF @__dbx_dbg_|SET @__dbx_dbg_|SET `__dbx_dbg_|RESIGNAL|GET DIAGNOSTICS|SET .+ := @__dbx_dbg_ovv)", RegexOptions.Compiled);

    /// <summary>
    /// Removes what the outline numbers afresh in an instrumented routine: statement ids,
    /// variable lists (the wrapper adds its own) and handler counts.
    /// </summary>
    public static string Annotations(string outline) =>
        Regex.Replace(Regex.Replace(outline, @"^(\s*)STMT \d+", "$1STMT", RegexOptions.Multiline), @" \[[^\]]*\]( in \d+ handler\(s\))?", string.Empty);

    /// <summary>Removes the statements the instrumentation inserted.</summary>
    public static string Generated(string outline) =>
        string.Join('\n', outline.Split('\n').Where(line => !GeneratedLine.IsMatch(line.TrimStart())));
}
