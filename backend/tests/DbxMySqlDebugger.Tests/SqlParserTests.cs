using DbxMySqlDebugger.Engine;
using DbxMySqlDebugger.Sql;

namespace DbxMySqlDebugger.Tests;

public class SqlParserTests
{
    private static string Lines(params string[] lines) => string.Join('\n', lines);

    [Fact]
    public void Parses_declarations_handlers_and_control_flow()
    {
        var outline = Outline.Of(Lines(
            "BEGIN",
            "  DECLARE v INT DEFAULT 0;",
            "  DECLARE done, attempt INT DEFAULT 0;",
            "  DECLARE cur CURSOR FOR SELECT id FROM t;",
            "  DECLARE CONTINUE HANDLER FOR NOT FOUND SET done = 1;",
            "  DECLARE EXIT HANDLER FOR SQLEXCEPTION",
            "  BEGIN",
            "    ROLLBACK;",
            "    RESIGNAL;",
            "  END;",
            "  OPEN cur;",
            "  lp: LOOP",
            "    FETCH cur INTO v;",
            "    IF done = 1 THEN LEAVE lp; END IF;",
            "    IF v MOD 2 = 0 THEN ITERATE lp; END IF;",
            "    CASE WHEN v > 10 THEN SET v = v - 1;",
            "         ELSE BEGIN SET v = v + 1; END;",
            "    END CASE;",
            "  END LOOP lp;",
            "  CLOSE cur;",
            "END"));

        Assert.Equal(Lines(
            "BLOCK",
            "  VAR v INT",
            "  VAR done INT",
            "  VAR attempt INT",
            "  HANDLER CONTINUE NOT FOUND",
            "    STMT 0 [v done attempt] in 1 handler(s) SET done = 1",
            "  HANDLER EXIT SQLEXCEPTION",
            "    BLOCK",
            "      STMT 1 [v done attempt] in 1 handler(s) ROLLBACK",
            "      STMT 2 [v done attempt] in 1 handler(s) RESIGNAL",
            "  STMT 3 [v done attempt] OPEN cur",
            "  LOOP lp",
            "    STMT 4 [v done attempt] FETCH cur INTO v",
            "    IF",
            "      done = 1",
            "        STMT 6 [v done attempt] LEAVE lp",
            "    IF",
            "      v MOD 2 = 0",
            "        STMT 8 [v done attempt] ITERATE lp",
            "    CASE",
            "      WHEN v > 10",
            "        STMT 10 [v done attempt] SET v = v - 1",
            "      ELSE",
            "        BLOCK",
            "          STMT 11 [v done attempt] SET v = v + 1",
            "  STMT 12 [v done attempt] CLOSE cur"), outline);
    }

    [Fact]
    public void Numbers_statements_in_source_order_across_every_kind_of_list()
    {
        var outline = Outline.Of(Lines(
            "lbl: BEGIN",
            "  SET @a = 1;",
            "  IF b THEN SET @b = 1;",
            "  ELSEIF c THEN SET @c = 1;",
            "  ELSE SET @d = 1;",
            "  END IF;",
            "  WHILE e DO SET @e = 1; END WHILE;",
            "  REPEAT SET @f = 1; UNTIL g END REPEAT;",
            "  CASE h WHEN 1 THEN SET @h = 1; END CASE;",
            "END lbl"));

        Assert.Equal(Lines(
            "BLOCK lbl",
            "  STMT 0 [] SET @a = 1",
            "  IF",
            "    b",
            "      STMT 2 [] SET @b = 1",
            "    c",
            "      STMT 4 [] SET @c = 1",
            "    ELSE",
            "      STMT 5 [] SET @d = 1",
            "  WHILE e",
            "    STMT 7 [] SET @e = 1",
            "  REPEAT",
            "    STMT 8 [] SET @f = 1",
            "    UNTIL g",
            "  CASE h",
            "    WHEN 1",
            "      STMT 11 [] SET @h = 1"), outline);
    }

    [Fact]
    public void BEGIN_WORK_is_a_transaction_statement_and_not_a_block()
    {
        var outline = Outline.Of(Lines(
            "BEGIN",
            "  BEGIN WORK;",
            "  BEGIN TRANSACTION;",
            "  BEGIN;",
            "  SET a = 1;",
            "END"));

        Assert.Equal(Lines(
            "BLOCK",
            "  STMT 0 [] BEGIN WORK",
            "  STMT 1 [] BEGIN TRANSACTION",
            "  STMT 2 [] BEGIN",
            "  STMT 3 [] SET a = 1"), outline);
    }

    [Fact]
    public void Keeps_the_original_text_of_each_statement()
    {
        var body = SqlParser.ParseBody(Lines(
            "BEGIN",
            "  -- leading comment stays with the statement",
            "  SET note = 'IF THEN END; -- not a comment'; /* inline */",
            "  SELECT CASE WHEN a THEN 1 ELSE 2 END, IF(a, b, c) FROM `end`;",
            "END"));
        var analysis = RoutineAnalyzer.Analyze(body, []);

        // A statement's text runs from its first token to its last; the comments around it stay outside.
        Assert.Equal("SET note = 'IF THEN END; -- not a comment'", body.Slice(analysis.Statements[0].Start, analysis.Statements[0].End));
        Assert.Equal("SELECT CASE WHEN a THEN 1 ELSE 2 END, IF(a, b, c) FROM `end`", body.Slice(analysis.Statements[1].Start, analysis.Statements[1].End));
        Assert.Equal(3, analysis.Statements[0].Line);
        Assert.Equal(4, analysis.Statements[1].Line);
    }

    [Fact]
    public void Handles_expressions_with_CASE_and_nested_constructs()
    {
        var outline = Outline.Of(Lines(
            "BEGIN",
            "  IF (CASE WHEN a THEN 1 ELSE 0 END) = 1 THEN",
            "    CASE a",
            "      WHEN 1 THEN SET x = 2;",
            "      ELSE SET x = 3;",
            "    END CASE;",
            "  ELSE",
            "    IF b THEN SET y = 1; END IF;",
            "  END IF;",
            "  WHILE (SELECT CASE WHEN c THEN 1 ELSE 0 END) > 0 DO",
            "    SET z = z - 1;",
            "  END WHILE;",
            "END"));

        Assert.Equal(Lines(
            "BLOCK",
            "  IF",
            "    (CASE WHEN a THEN 1 ELSE 0 END) = 1",
            "      CASE a",
            "        WHEN 1",
            "          STMT 2 [] SET x = 2",
            "        ELSE",
            "          STMT 3 [] SET x = 3",
            "    ELSE",
            "      IF",
            "        b",
            "          STMT 5 [] SET y = 1",
            "  WHILE (SELECT CASE WHEN c THEN 1 ELSE 0 END) > 0",
            "    STMT 7 [] SET z = z - 1"), outline);
    }

    [Theory]
    [InlineData("SELECT 1")]
    [InlineData("SELECT 1;")]
    public void Accepts_a_single_statement_as_the_body(string source)
    {
        Assert.Equal("STMT 0 [] SELECT 1", Outline.Of(source));
    }

    [Fact]
    public void Passes_parameters_to_the_statements_of_a_single_statement_body()
    {
        Assert.Equal("STMT 0 [n] SET NEW.x = n * 2", Outline.Of("SET NEW.x = n * 2", ("n", "INT")));
    }

    [Fact]
    public void Parses_every_form_of_handler_condition()
    {
        var body = SqlParser.ParseBody(Lines(
            "BEGIN",
            "  DECLARE CONTINUE HANDLER FOR 1062 SET a = 1;",
            "  DECLARE EXIT HANDLER FOR SQLSTATE '23000', dup_key, 1064, SQLWARNING BEGIN SET b = 2; END;",
            "  DECLARE not_found CONDITION FOR SQLSTATE '02000';",
            "END"));
        var block = Assert.IsType<BlockNode>(body.Root);

        Assert.Empty(block.Variables);
        Assert.Equal(2, block.Handlers.Count);
        Assert.False(block.Handlers[0].IsExit);
        Assert.Equal(["1062"], block.Handlers[0].Conditions);
        Assert.True(block.Handlers[1].IsExit);
        Assert.Equal(["SQLSTATE '23000'", "dup_key", "1064", "SQLWARNING"], block.Handlers[1].Conditions);
        Assert.IsType<BlockNode>(block.Handlers[1].Body);
    }

    [Theory]
    [InlineData("END;")]
    [InlineData("END lbl;")]
    public void A_handler_may_run_a_labeled_block(string closing)
    {
        // Business procedures give the block a label so that it can be left early. What
        // follows the handler is still part of the routine, and of its declarations.
        var outline = Outline.Of(Lines(
            "BEGIN",
            "  DECLARE EXIT HANDLER FOR NOT FOUND",
            "  lbl:",
            "    BEGIN",
            "      SET a = 1;",
            "      LEAVE lbl;",
            "      " + closing,
            "  DECLARE EXIT HANDLER FOR SQLEXCEPTION",
            "    BEGIN",
            "      SET b = 2;",
            "    END;",
            "  SET c = 3;",
            "END"));

        Assert.Equal(Lines(
            "BLOCK",
            "  HANDLER EXIT NOT FOUND",
            "    BLOCK lbl",
            "      STMT 0 [] in 1 handler(s) SET a = 1",
            "      STMT 1 [] in 1 handler(s) LEAVE lbl",
            "  HANDLER EXIT SQLEXCEPTION",
            "    BLOCK",
            "      STMT 2 [] in 1 handler(s) SET b = 2",
            "  STMT 3 [] SET c = 3"), outline);
    }

    [Fact]
    public void Reports_the_line_of_a_declaration_after_a_statement()
    {
        var error = Assert.Throws<SqlParseException>(() => SqlParser.ParseBody(Lines("BEGIN", "SET a = 1;", "DECLARE b INT;")));

        Assert.Equal(3, error.Line);
        Assert.Contains("DECLARE", error.Message);
    }

    [Fact]
    public void The_closing_label_may_be_omitted()
    {
        var outline = Outline.Of(Lines(
            "lbl: BEGIN",
            "  lp: LOOP",
            "    LEAVE lp;",
            "  END LOOP;",
            "  w: WHILE a DO SET b = 1; END WHILE;",
            "  r: REPEAT SET c = 1; UNTIL d END REPEAT;",
            "END"));

        Assert.Equal(Lines(
            "BLOCK lbl",
            "  LOOP lp",
            "    STMT 0 [] LEAVE lp",
            "  WHILE w a",
            "    STMT 2 [] SET b = 1",
            "  REPEAT r",
            "    STMT 3 [] SET c = 1",
            "    UNTIL d"), outline);
    }

    [Fact]
    public void A_routine_body_with_a_label_is_instrumented_with_its_label()
    {
        // Business procedures label the body so that it can be left from anywhere. The
        // label belongs to the body: the header ends before it, and the END keeps it.
        var source = Lines(
            "CREATE PROCEDURE p(IN n INT)",
            "main:",
            "BEGIN",
            "  DECLARE EXIT HANDLER FOR NOT FOUND SET n = 1;",
            "  IF n = 0 THEN",
            "    LEAVE main;",
            "  END IF;",
            "  SET n = n + 1;",
            "END main");
        var parts = RoutineInstrumentation.Split(source);
        Assert.Equal("CREATE PROCEDURE p(IN n INT)", parts.Header);
        Assert.Equal(1, parts.HeaderLines);

        var instrumented = RoutineInstrumentation.Instrument(source, 1, "engine");
        // The label stays on the user's own block, inside the block the instrumentation wraps it in,
        // and the END keeps it; the statement lines are those of the whole statement, label included.
        Assert.Contains("\nmain:\nBEGIN\n", instrumented.CreateStatement, StringComparison.Ordinal);
        Assert.Contains("\nEND main;\n", instrumented.CreateStatement, StringComparison.Ordinal);
        Assert.Equal(new[] { (0, 4), (1, 5), (2, 6), (3, 8) }, instrumented.Statements.Select(statement => (statement.Id, statement.Line)).ToArray());
    }

    [Fact]
    public void A_routine_body_with_a_label_that_END_does_not_repeat_is_refused()
    {
        var source = Lines(
            "CREATE PROCEDURE p(IN n INT)",
            "main:",
            "BEGIN",
            "  SET n = n + 1;",
            "END other");

        var error = Assert.Throws<SqlParseException>(() => UnitFactory.Create(1, "PROCEDURE", "dbg", "p", source, "engine"));

        Assert.Contains("label main", error.Message);
        // The line is said in the whole statement, as it is shown: the header's line comes first.
        Assert.Equal(5, error.Line);
    }

    [Theory]
    [InlineData("BEGIN\n  SET a = 1\nEND", "not terminated")]
    [InlineData("BEGIN\n  lp: LOOP\n  END LOOP other;\nEND", "label lp")]
    [InlineData("BEGIN\n  IF a THEN SET b = 1;", "Expected END")]
    [InlineData("BEGIN\nEND extra", "Unexpected text")]
    [InlineData("BEGIN\n  LOOP\nEND", "Expected LOOP")]
    [InlineData("BEGIN\n  DECLARE EXIT HANDLER FOR NOT FOUND\n  IF a THEN SET b = 1;\nEND", "Expected IF")]
    public void Rejects_malformed_bodies_with_the_offending_line(string source, string messagePart)
    {
        var error = Assert.Throws<SqlParseException>(() => SqlParser.ParseBody(source));

        Assert.Contains(messagePart, error.Message);
        Assert.True(error.Line >= 1);
    }
}
