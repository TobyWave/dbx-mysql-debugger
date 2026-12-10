using System.Text.Json.Nodes;
using DbxMySqlDebugger.Connections;
using DbxMySqlDebugger.Engine;
using DbxMySqlDebugger.MySql;
using DbxMySqlDebugger.Sql;
using MySqlConnector;

namespace DbxMySqlDebugger.Tests;

public class V080UnitTests
{
    [Fact]
    public void ParseHandler_supports_compound_control_flow_statements()
    {
        const string source = """
            BEGIN
              DECLARE v_err INT DEFAULT 0;
              DECLARE v_loops INT DEFAULT 0;
              DECLARE EXIT HANDLER FOR SQLEXCEPTION
                IF v_err = 0 THEN
                  SET v_err = 1;
                ELSE
                  SET v_err = 2;
                END IF;
              DECLARE CONTINUE HANDLER FOR NOT FOUND
                lp: LOOP
                  SET v_loops = v_loops + 1;
                  LEAVE lp;
                END LOOP lp;
              SET v_err = 0;
            END
            """;

        var body = SqlParser.ParseBody(source);
        var root = Assert.IsType<BlockNode>(body.Root);
        Assert.Equal(2, root.Handlers.Count);
        Assert.IsType<IfNode>(root.Handlers[0].Body);
        Assert.IsType<LoopNode>(root.Handlers[1].Body);

        var analysis = RoutineAnalyzer.Analyze(body, []);
        Assert.Equal(2, analysis.CompoundHandlerBodies.Count);

        var instrumented = Instrumenter.Build(analysis, 1, "dbx_mysql_debug");
        Assert.Contains("DECLARE EXIT HANDLER FOR SQLEXCEPTION\n    BEGIN\n", instrumented.Text);
        Assert.Contains("END IF;\n    END;", instrumented.Text);
    }

    [Fact]
    public void Supports_MariaDB_for_loops_elsif_create_or_replace_if_not_exists_and_type_of()
    {
        const string mariaProc = """
            CREATE OR REPLACE PROCEDURE IF NOT EXISTS `shop`.`maria_demo`(IN p_n INT)
            BEGIN
              DECLARE v_sum INT DEFAULT 0;
              DECLARE v_ref TYPE OF orders.amount;
              DECLARE v_row ROW(a INT, b VARCHAR(32));
              FOR i IN 1..p_n DO
                IF i = 1 THEN
                  SET v_sum = v_sum + 1;
                ELSIF i = 2 THEN
                  SET v_sum = v_sum + 2;
                ELSE
                  SET v_sum = v_sum + i;
                END IF;
              END FOR;
            END
            """;

        var parts = RoutineInstrumentation.Split(mariaProc);
        Assert.Equal("shop", parts.Schema);
        Assert.Equal("maria_demo", parts.Name);
        Assert.Single(parts.Parameters);

        var analysis = RoutineInstrumentation.Analyze(parts, includeExitStop: true);
        Assert.Contains(analysis.Statements, s => s.Kind == StatementKind.ForHeader);
        Assert.Contains(analysis.Statements, s => s.Kind == StatementKind.RoutineExit);
        Assert.Contains("v_ref", analysis.AllVariables);
        Assert.Contains("v_row", analysis.AllVariables);
        Assert.Contains("i", analysis.AllVariables);

        var instrumented = RoutineInstrumentation.Instrument(parts, analysis, 1, "dbx_mysql_debug");
        Assert.Contains("FOR i IN 1..p_n DO", instrumented.CreateStatement);
    }

    [Fact]
    public void Supports_MariaDB_Oracle_sql_mode_syntax_and_MySQL9_types()
    {
        const string oracleProc = """
            CREATE OR REPLACE PROCEDURE oracle_demo(p_id IN INT, p_out IN OUT VARCHAR2(64) DEFAULT 'x')
            IS
              v_cnt PLS_INTEGER := 0;
              v_vec VECTOR(4);
            BEGIN
              WHILE v_cnt < p_id LOOP
                v_cnt := v_cnt + 1;
              END LOOP;
              IF v_cnt > 5 THEN
                p_out := 'big';
              ELSIF v_cnt > 0 THEN
                p_out := 'ok';
              END IF;
            EXCEPTION
              WHEN OTHERS THEN
                p_out := 'err';
            END oracle_demo
            """;

        var parts = RoutineInstrumentation.Split(oracleProc, "PIPES_AS_CONCAT,ANSI_QUOTES,ORACLE");
        Assert.True(parts.OracleMode);
        Assert.Equal(2, parts.Parameters.Count);
        Assert.Equal(("p_id", "INT", false, false), (parts.Parameters[0].Name, parts.Parameters[0].TypeName, parts.Parameters[0].IsOutput, parts.Parameters[0].IsInputOutput));
        Assert.Equal(("p_out", "VARCHAR2(64)", true, true), (parts.Parameters[1].Name, parts.Parameters[1].TypeName, parts.Parameters[1].IsOutput, parts.Parameters[1].IsInputOutput));

        var analysis = RoutineInstrumentation.Analyze(parts);
        Assert.Contains("v_cnt", analysis.AllVariables);
        Assert.Contains("v_vec", analysis.AllVariables);
        Assert.True(analysis.Statements.Count >= 5);

        Assert.Equal(MySqlDbType.VarChar, MySqlTypes.Of("VECTOR(1536)"));
        Assert.Equal(MySqlDbType.VarChar, MySqlTypes.Of("UUID"));
        Assert.Equal(MySqlDbType.VarChar, MySqlTypes.Of("INET6"));
        Assert.Equal(MySqlDbType.JSON, MySqlTypes.Of("JSON"));
        Assert.Equal(MySqlDbType.Decimal, MySqlTypes.Of("NUMBER(10, 2)"));
    }

    [Fact]
    public void QuickSecretStore_refuses_to_persist_without_os_keychain_and_formats_macos_stdin_command()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"dbx-no-keychain-test-{Guid.NewGuid():N}.json");
        try
        {
            var store = new QuickSecretStore(tempFile, disableOsKeychain: true);
            Assert.False(store.Save("quick:linux-headless", "P@ssw0rd-跨平台!"));
            Assert.False(store.HasSecret("quick:linux-headless"));
            Assert.Null(store.TryGet("quick:linux-headless"));
            Assert.False(File.Exists(tempFile));

            // macOS Keychain interactive stdin command encodes password as ASCII b64: without exposing plaintext in argv.
            var cmd = QuickSecretStore.BuildMacKeychainAddCommand("quick:mac-dev", "P@ss\"w0rd-\n中文!");
            Assert.NotNull(cmd);
            Assert.StartsWith("add-generic-password -U -s \"dbx-mysql-debugger\" -a \"quick:mac-dev\" -w \"b64:", cmd);
            Assert.DoesNotContain("P@ss", cmd);
            var start = cmd!.IndexOf("b64:", StringComparison.Ordinal);
            var end = cmd.IndexOf('"', start);
            Assert.Equal("P@ss\"w0rd-\n中文!", QuickSecretStore.DecodeMacKeychainValue(cmd[start..end]));

            // Reject unsafe account names containing quotes/newlines.
            Assert.Null(QuickSecretStore.BuildMacKeychainAddCommand("bad\"acct", "secret"));
        }
        finally
        {
            try { File.Delete(tempFile); } catch { }
        }
    }

    [Fact]
    public void DirectScript_auto_detection_and_statement_splitting()
    {
        const string plainScript = """
            USE dbg_demo;
            SET @x = 10;
            CREATE TEMPORARY TABLE tmp_t (id INT);
            INSERT INTO tmp_t VALUES (@x);
            SELECT * FROM tmp_t;
            """;
        Assert.True(UnitFactory.ShouldUseDirectScript(plainScript, "auto"));
        Assert.False(UnitFactory.ShouldUseDirectScript(plainScript, "procedure"));

        const string compoundScript = """
            BEGIN
              DECLARE v INT DEFAULT 1;
              IF v > 0 THEN SET v = 2; END IF;
            END
            """;
        Assert.False(UnitFactory.ShouldUseDirectScript(compoundScript, "auto"));
        Assert.True(UnitFactory.ShouldUseDirectScript(compoundScript, "direct"));

        var unit = UnitFactory.CreateDirectScript(1, "dbg_demo", "test.sql", plainScript);
        Assert.True(unit.IsDirectScript);
        Assert.Equal(5, unit.DirectStatements.Count);
        Assert.Equal([1, 2, 3, 4, 5], unit.Statements.Select(s => s.Line).ToArray());
        Assert.Contains(unit.DirectUserVariables, v => v.Name == "@x");
    }
}

public class V080SandboxTests : SandboxTestBase
{
    [SandboxFact]
    public async Task PauseOnExit_pauses_at_END_line_with_final_variable_values()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.CreateRoutineAsync("PROCEDURE", "dbg_v080_exit", """
            CREATE PROCEDURE dbg_v080_exit(IN p_in INT)
            BEGIN
              DECLARE v_final INT DEFAULT 0;
              SET v_final = p_in * 10;
            END
            """);

        try
        {
            await using var host = await PluginHost.ConnectAsync(server);
            var snap = await host.OkAsync("debug/start", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_v080_exit",
                ["type"] = "PROCEDURE",
                ["parameters"] = new JsonObject { ["p_in"] = "7" },
                ["initial"] = "into",
                ["options"] = new JsonObject { ["pauseOnExit"] = true }
            });

            // Line 4: SET v_final = p_in * 10 (before execution -> 0)
            snap = await host.UntilAsync(snap, "paused");
            Assert.Equal(4, Snapshots.Line(snap));
            Assert.Equal("0", Snapshots.Variables(snap)["v_final"]);

            // Step over -> pauses on line 5 (END) with v_final = 70!
            snap = await host.UntilAsync(await host.ContinueAsync(snap, "over"), "paused");
            Assert.Equal(5, Snapshots.Line(snap));
            Assert.Equal("70", Snapshots.Variables(snap)["v_final"]);

            // Step once more -> finishes cleanly
            snap = await host.UntilAsync(await host.ContinueAsync(snap, "over"), "ended");
            Assert.Equal("finished", Snapshots.Outcome(snap));
        }
        finally
        {
            await server.ExecuteStatementAsync("DROP PROCEDURE IF EXISTS dbg_demo.`dbg_v080_exit`");
        }
    }

    [SandboxFact]
    public async Task Lockless_function_supports_runtime_variable_modification_and_nested_depth_stepping()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.CreateRoutineAsync("FUNCTION", "dbg_v080_fn_inner", """
            CREATE FUNCTION dbg_v080_fn_inner(p_x INT) RETURNS INT DETERMINISTIC
            BEGIN
              DECLARE v_inner INT DEFAULT 0;
              SET v_inner = p_x + 5;
              RETURN v_inner;
            END
            """);
        await server.CreateRoutineAsync("FUNCTION", "dbg_v080_fn_outer", """
            CREATE FUNCTION dbg_v080_fn_outer(p_base INT) RETURNS INT DETERMINISTIC
            BEGIN
              DECLARE v_a INT DEFAULT 0;
              DECLARE v_b INT DEFAULT 0;
              SET v_a = dbg_v080_fn_inner(p_base);
              SET v_b = dbg_v080_fn_inner(v_a);
              RETURN v_b;
            END
            """);

        try
        {
            await using var host = await PluginHost.ConnectAsync(server);
            var snap = await host.OkAsync("debug/start", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_v080_fn_outer",
                ["type"] = "FUNCTION",
                ["parameters"] = new JsonObject { ["p_base"] = "10" },
                ["initial"] = "into",
                ["options"] = new JsonObject { ["instrumentScope"] = "lazy" }
            });

            // First executable line: SET v_a = dbg_v080_fn_inner(p_base)
            snap = await host.UntilAsync(snap, "paused");
            Assert.Equal("dbg_v080_fn_outer", Snapshots.Top(snap)["name"]!.GetValue<string>());
            var firstLine = Snapshots.Line(snap);

            // F11 Step Into -> enters dbg_v080_fn_inner with 2-level lockless stack!
            snap = await host.UntilAsync(await host.ContinueAsync(snap, "into"), "paused");
            Assert.Equal("dbg_v080_fn_inner", Snapshots.Top(snap)["name"]!.GetValue<string>());
            var stack = snap["pause"]!["stack"]!.AsArray();
            Assert.Equal(2, stack.Count);
            Assert.Equal("dbg_v080_fn_inner", stack[0]!["name"]!.GetValue<string>());
            Assert.Equal("dbg_v080_fn_outer", stack[1]!["name"]!.GetValue<string>());

            // Modify p_x inside the paused Stored Function from 10 -> 100!
            var sid = snap["sessionId"]!.GetValue<string>();
            snap = await host.OkAsync("debug/setVariable", new JsonObject
            {
                ["sessionId"] = sid,
                ["name"] = "p_x",
                ["value"] = "100",
                ["isNull"] = false
            });
            Assert.Equal("100", Snapshots.Variables(snap)["p_x"]);

            // Step Out -> returns directly to dbg_v080_fn_outer next line with v_a = 105!
            snap = await host.UntilAsync(await host.ContinueAsync(snap, "out"), "paused");
            Assert.Equal("dbg_v080_fn_outer", Snapshots.Top(snap)["name"]!.GetValue<string>());
            Assert.Equal(firstLine + 1, Snapshots.Line(snap));
            Assert.Equal("105", Snapshots.Variables(snap)["v_a"]);

            // Step Over next line (calls dbg_v080_fn_inner again) -> skips inner function, stops at RETURN with v_b = 110!
            snap = await host.UntilAsync(await host.ContinueAsync(snap, "over"), "paused");
            Assert.Equal("dbg_v080_fn_outer", Snapshots.Top(snap)["name"]!.GetValue<string>());
            Assert.Equal(firstLine + 2, Snapshots.Line(snap));
            Assert.Equal("110", Snapshots.Variables(snap)["v_b"]);

            snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "ended");
            Assert.Equal("finished", Snapshots.Outcome(snap));
            var resTable = Assert.Single(snap["result"]!["results"]!.AsArray())!.AsObject();
            Assert.Equal("110", resTable["rows"]![0]![0]!.GetValue<string>());
        }
        finally
        {
            await server.ExecuteStatementAsync("DROP FUNCTION IF EXISTS dbg_demo.`dbg_v080_fn_outer`");
            await server.ExecuteStatementAsync("DROP FUNCTION IF EXISTS dbg_demo.`dbg_v080_fn_inner`");
        }
    }

    [SandboxFact]
    public async Task Direct_script_supports_temp_table_watch_set_variable_and_set_next_statement()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        const string script = """
            CREATE TEMPORARY TABLE tmp_v080_items (id INT AUTO_INCREMENT PRIMARY KEY, label VARCHAR(32));
            SET @tag = 'first';
            INSERT INTO tmp_v080_items (label) VALUES (@tag);
            SET @tag = 'skipped';
            SELECT COUNT(*) AS cnt, MAX(label) AS last_label FROM tmp_v080_items;
            """;

        await using var host = await PluginHost.ConnectAsync(server);
        var start = await host.OkAsync("debug/startScript", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["script"] = script,
            ["initial"] = "into",
            ["options"] = new JsonObject { ["scriptMode"] = "direct" }
        });
        Assert.True(start["units"]![0]!["isDirectScript"]!.GetValue<bool>());

        var sid = start["sessionId"]!.GetValue<string>();
        // Line 1 -> Line 2 -> Line 3 -> Line 4
        var snap = await host.UntilAsync(start, "paused");
        Assert.Equal(1, Snapshots.Line(snap));
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "over"), "paused");
        Assert.Equal(2, Snapshots.Line(snap));
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "over"), "paused");
        Assert.Equal(3, Snapshots.Line(snap));

        // Modify @tag directly on target connection before INSERT!
        snap = await host.OkAsync("debug/setVariable", new JsonObject
        {
            ["sessionId"] = sid,
            ["name"] = "@tag",
            ["value"] = "edited",
            ["isNull"] = false
        });
        Assert.Equal("edited", Snapshots.Variables(snap)["@tag"]);

        // Execute line 3 (INSERT) -> pause at line 4
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "over"), "paused");
        Assert.Equal(4, Snapshots.Line(snap));

        // Watch can directly query the session TEMPORARY TABLE and LAST_INSERT_ID()!
        var tmpWatch = await host.OkAsync("debug/evaluate", new JsonObject
        {
            ["sessionId"] = sid,
            ["expression"] = "SELECT label FROM tmp_v080_items LIMIT 1"
        });
        Assert.Null(tmpWatch["error"]);
        Assert.Equal("edited", tmpWatch["value"]!.GetValue<string>());

        var lidWatch = await host.OkAsync("debug/evaluate", new JsonObject
        {
            ["sessionId"] = sid,
            ["expression"] = "LAST_INSERT_ID()"
        });
        Assert.Null(lidWatch["error"]);
        Assert.Equal("1", lidWatch["value"]!.GetValue<string>());

        // Set Next Statement -> jump over line 4 straight to line 5!
        snap = await host.UntilAsync(await host.OkAsync("debug/continue", new JsonObject
        {
            ["sessionId"] = sid,
            ["step"] = "setNext",
            ["unit"] = 1,
            ["line"] = 5
        }), "paused");
        Assert.Equal(5, Snapshots.Line(snap));
        Assert.Equal("edited", Snapshots.Variables(snap)["@tag"]);

        snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "ended");
        Assert.Equal("finished", Snapshots.Outcome(snap));
        var resTable = Assert.Single(snap["result"]!["results"]!.AsArray())!.AsObject();
        Assert.Equal("1", resTable["rows"]![0]![0]!.GetValue<string>());
        Assert.Equal("edited", resTable["rows"]![0]![1]!.GetValue<string>());
    }

    [SandboxFact]
    public async Task Watch_last_insert_id_and_previewTable_see_uncommitted_sandbox_rows()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.ExecuteStatementAsync("DROP TABLE IF EXISTS dbg_demo.`dbg_v080_tbl`");
        await server.ExecuteStatementAsync("CREATE TABLE dbg_demo.`dbg_v080_tbl` (id INT AUTO_INCREMENT PRIMARY KEY, note VARCHAR(64)) ENGINE=InnoDB");
        await server.CreateRoutineAsync("PROCEDURE", "dbg_v080_preview", """
            CREATE PROCEDURE dbg_v080_preview()
            BEGIN
              INSERT INTO dbg_v080_tbl (note) VALUES ('v080-uncommitted-row');
              SET @after_ins = 1;
            END
            """);

        try
        {
            await using var host = await PluginHost.ConnectAsync(server);
            var start = await host.OkAsync("debug/start", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_v080_preview",
                ["type"] = "PROCEDURE",
                ["initial"] = "into",
                ["options"] = new JsonObject { ["rollbackOnFinish"] = true }
            });
            var sid = start["sessionId"]!.GetValue<string>();

            // Line 3: INSERT INTO dbg_v080_tbl
            var snap = await host.UntilAsync(start, "paused");
            Assert.Equal(3, Snapshots.Line(snap));

            // Step over INSERT -> pause at line 4
            snap = await host.UntilAsync(await host.ContinueAsync(snap, "over"), "paused");
            Assert.Equal(4, Snapshots.Line(snap));

            // Watch LAST_INSERT_ID() returns 1
            var lidEval = await host.OkAsync("debug/evaluate", new JsonObject
            {
                ["sessionId"] = sid,
                ["expression"] = "LAST_INSERT_ID()"
            });
            Assert.Null(lidEval["error"]);
            Assert.Equal("1", lidEval["value"]!.GetValue<string>());

            // debug/previewTable returns the uncommitted row while paused!
            var preview = await host.OkAsync("debug/previewTable", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_v080_tbl",
                ["limit"] = 100
            });
            Assert.True(preview["uncommitted"]!.GetValue<bool>());
            var allNotes = preview["rows"]!.AsArray().SelectMany(r => r!.AsArray().Select(c => c?.GetValue<string>())).ToArray();
            Assert.Contains("v080-uncommitted-row", allNotes);

            // Finish and confirm rollback cleaned up the row
            snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "ended");
            Assert.Equal("finished", Snapshots.Outcome(snap));
            Assert.True(snap["result"]!["rolledBack"]!.GetValue<bool>());
            Assert.Equal("0", await server.ScalarAsync("SELECT COUNT(*) FROM dbg_demo.dbg_v080_tbl"));
        }
        finally
        {
            await server.ExecuteStatementAsync("DROP PROCEDURE IF EXISTS dbg_demo.`dbg_v080_preview`");
            await server.ExecuteStatementAsync("DROP TABLE IF EXISTS dbg_demo.`dbg_v080_tbl`");
        }
    }

    [SandboxFact]
    public async Task Compound_handler_body_if_runs_and_steps_on_server()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.CreateRoutineAsync("PROCEDURE", "dbg_v080_compound_handler", """
            CREATE PROCEDURE dbg_v080_compound_handler(OUT p_flag INT)
            BEGIN
              DECLARE v_mode INT DEFAULT 1;
              DECLARE EXIT HANDLER FOR SQLEXCEPTION
                IF v_mode = 1 THEN
                  SET p_flag = 99;
                ELSE
                  SET p_flag = 42;
                END IF;
              SET p_flag = 0;
              SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'trigger-handler';
            END
            """);

        try
        {
            await using var host = await PluginHost.ConnectAsync(server);
            var snap = await host.OkAsync("debug/start", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_v080_compound_handler",
                ["type"] = "PROCEDURE",
                ["initial"] = "continue",
                ["options"] = new JsonObject { ["pauseOnCaughtError"] = false }
            });
            snap = await host.UntilAsync(snap, "ended");
            Assert.Equal("finished", Snapshots.Outcome(snap));
            Assert.Equal([("p_flag", "99")], Snapshots.Outputs(snap));
        }
        finally
        {
            await server.ExecuteStatementAsync("DROP PROCEDURE IF EXISTS dbg_demo.`dbg_v080_compound_handler`");
        }
    }
}
