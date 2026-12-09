using System.Text.Json.Nodes;
using DbxMySqlDebugger.Connections;
using DbxMySqlDebugger.Engine;
using DbxMySqlDebugger.MySql;
using DbxMySqlDebugger.Protocol;
using MySqlConnector;

namespace DbxMySqlDebugger.Tests;

public class UpgradeUnitTests
{
    [Fact]
    public async Task Dynamic_context_menu_hides_non_mysql_and_shows_mysql_items()
    {
        var plugin = new Plugin();

        var pg = (JsonObject)(await plugin.HandleAsync(new RpcRequest(1, "contextMenu/resolve/dbx-mysql-debugger.open", new JsonObject
        {
            ["connection"] = new JsonObject { ["id"] = "pg-1", ["dbType"] = "postgresql", ["name"] = "PG" },
            ["locale"] = "zh-CN"
        }), CancellationToken.None))!;
        Assert.Empty(pg["items"]!.AsArray());

        var native = (JsonObject)(await plugin.HandleAsync(new RpcRequest(2, "contextMenu/resolve/dbx-mysql-debugger.open", new JsonObject
        {
            ["connection"] = new JsonObject { ["id"] = "my-1", ["dbType"] = "mysql", ["name"] = "Prod", ["database"] = "app_db" },
            ["locale"] = "zh-CN"
        }), CancellationToken.None))!;
        Assert.Single(native["items"]!.AsArray());
        Assert.Contains("app_db", native["items"]![0]!["label"]!.GetValue<string>());

        var dbg = (JsonObject)(await plugin.HandleAsync(new RpcRequest(3, "contextMenu/resolve/dbx-mysql-debugger.open", new JsonObject
        {
            ["connection"] = new JsonObject
            {
                ["id"] = "dbg-1",
                ["db_type"] = "plugin",
                ["plugin_connection_type"] = "mysql-debug",
                ["name"] = "MySQL debug"
            },
            ["ownerPluginId"] = "dbx-mysql-debugger",
            ["locale"] = "en-US"
        }), CancellationToken.None))!;
        Assert.Single(dbg["items"]!.AsArray());
        Assert.Equal("Open MySQL Debugger", dbg["items"]![0]!["label"]!.GetValue<string>());

        var listed = (JsonObject)(await plugin.HandleAsync(new RpcRequest(4, "debug/listConnections", new JsonObject()), CancellationToken.None))!;
        Assert.Empty(listed["connections"]!.AsArray());
        var hints = listed["nativeHints"]!.AsArray();
        Assert.Single(hints);
        Assert.Equal("my-1", hints[0]!["id"]!.GetValue<string>());
        Assert.Equal("Prod", hints[0]!["name"]!.GetValue<string>());
        Assert.Equal("mysql", hints[0]!["dbType"]!.GetValue<string>());
        Assert.Equal("app_db", hints[0]!["database"]!.GetValue<string>());
    }

    [Fact]
    public async Task QuickConnect_validates_payload_and_guards_prefix()
    {
        var ep = DbxConnectionEndpoint.FromQuickConnect(new JsonObject
        {
            ["name"] = "localhost@mysql8 Debug",
            ["host"] = "127.0.0.1",
            ["port"] = 3308,
            ["username"] = "root",
            ["password"] = "secret",
            ["database"] = "app_db",
            ["sslMode"] = "disabled",
            ["engineSchema"] = "dbx_mysql_debug",
            ["parkTimeoutSecs"] = 1200
        }, "quick:abc123");

        Assert.Equal("quick:abc123", ep.Id);
        Assert.Equal("localhost@mysql8 Debug", ep.Name);
        Assert.Equal("127.0.0.1", ep.Host);
        Assert.Equal((ushort)3308, ep.Port);
        Assert.Equal("root", ep.UserName);
        Assert.Equal("app_db", ep.Database);
        Assert.Equal(MySqlSslMode.None, ep.SslMode);
        Assert.Equal(1200, ep.ParkTimeoutSecs);

        var plugin = new Plugin();
        var badHost = (JsonObject)(await plugin.HandleAsync(
            new RpcRequest(10, "debug/testQuickConnect", new JsonObject { ["host"] = "   " }), CancellationToken.None))!;
        Assert.False(badHost["success"]!.GetValue<bool>());

        var badPort = (JsonObject)(await plugin.HandleAsync(
            new RpcRequest(11, "debug/testQuickConnect", new JsonObject { ["host"] = "127.0.0.1", ["port"] = 70000 }), CancellationToken.None))!;
        Assert.False(badPort["success"]!.GetValue<bool>());

        await Assert.ThrowsAsync<RpcError>(() => plugin.HandleAsync(
            new RpcRequest(12, "debug/quickConnect", new JsonObject { ["id"] = "dbx-conn-1", ["host"] = "127.0.0.1" }), CancellationToken.None));

        await Assert.ThrowsAsync<RpcError>(() => plugin.HandleAsync(
            new RpcRequest(13, "debug/quickDisconnect", new JsonObject { ["connectionId"] = "dbx-conn-1" }), CancellationToken.None));
    }

    [Fact]
    public void Splits_preamble_sql_statements_respecting_strings_and_comments()
    {
        var statements = ExpressionEvaluator.SplitStatements("""
            -- setup comment; not a split
            SET @a = 'hello; world';
            CREATE TEMPORARY TABLE t_tmp (id INT);
            INSERT INTO t_tmp VALUES (1), (2);
            """);

        Assert.Equal(3, statements.Count);
        Assert.Contains("'hello; world'", statements[0]);
        Assert.StartsWith("CREATE TEMPORARY TABLE", statements[1]);
        Assert.StartsWith("INSERT INTO t_tmp", statements[2]);
    }

    [Fact]
    public void Recognizes_all_mysql_integer_types()
    {
        Assert.Equal(MySqlDbType.Int64, MySqlTypes.Of("TINYINT(1)"));
        Assert.Equal(MySqlDbType.Int64, MySqlTypes.Of("SMALLINT UNSIGNED"));
        Assert.Equal(MySqlDbType.Int64, MySqlTypes.Of("MEDIUMINT"));
        Assert.Equal(MySqlDbType.Int64, MySqlTypes.Of("INT(11)"));
        Assert.Equal(MySqlDbType.Int64, MySqlTypes.Of("INTEGER"));
        Assert.Equal(MySqlDbType.Int64, MySqlTypes.Of("BIGINT(20)"));
        Assert.Equal(MySqlDbType.UInt64, MySqlTypes.Of("BIGINT UNSIGNED"));
        Assert.Equal(MySqlDbType.UInt64, MySqlTypes.Of("BIGINT(20) UNSIGNED"));
    }

    [Fact]
    public void Evaluates_truthiness_for_conditional_breakpoints()
    {
        Assert.False(ExpressionEvaluator.IsTruthy(new EvalResult(null, true, "INT")));
        Assert.False(ExpressionEvaluator.IsTruthy(new EvalResult("0", false, "INT")));
        Assert.False(ExpressionEvaluator.IsTruthy(new EvalResult("0.00", false, "DECIMAL")));
        Assert.False(ExpressionEvaluator.IsTruthy(new EvalResult("", false, "VARCHAR")));
        Assert.True(ExpressionEvaluator.IsTruthy(new EvalResult("1", false, "INT")));
        Assert.True(ExpressionEvaluator.IsTruthy(new EvalResult("-5", false, "INT")));
        Assert.True(ExpressionEvaluator.IsTruthy(new EvalResult("ok", false, "VARCHAR")));
    }

    [Fact]
    public void QuickSecretStore_encrypts_persists_and_deletes_passwords_with_dpapi()
    {
        if (!OperatingSystem.IsWindows()) return;
        var tempFile = Path.Combine(Path.GetTempPath(), $"dbx-secrets-test-{Guid.NewGuid():N}.json");
        try
        {
            var store1 = new QuickSecretStore(tempFile);
            store1.Save("quick:mysql5", "s3cr3t-中文-pwd!");
            Assert.True(store1.HasSecret("quick:mysql5"));
            Assert.Contains("quick:mysql5", store1.SavedIds());

            // Must NOT be stored in plaintext on disk
            var disk = File.ReadAllText(tempFile);
            Assert.DoesNotContain("s3cr3t", disk);

            // Re-opening from disk (simulating DBX restart) decrypts identically
            var store2 = new QuickSecretStore(tempFile);
            Assert.True(store2.HasSecret("quick:mysql5"));
            Assert.Equal("s3cr3t-中文-pwd!", store2.TryGet("quick:mysql5"));

            // Deleting wipes it from disk too
            store2.Delete("quick:mysql5");
            var store3 = new QuickSecretStore(tempFile);
            Assert.False(store3.HasSecret("quick:mysql5"));
            Assert.Null(store3.TryGet("quick:mysql5"));
        }
        finally
        {
            try { File.Delete(tempFile); } catch { }
        }
    }
}

public class UpgradeSandboxTests : SandboxTestBase
{
    [SandboxFact]
    public async Task Captures_more_than_24_variables_and_user_variables()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.EnsureEngineAsync();

        var decls = string.Join('\n', Enumerable.Range(1, 30).Select(i => $"  DECLARE v{i} INT DEFAULT {i * 10};"));
        await server.CreateRoutineAsync("PROCEDURE", "dbg_many_vars", $"""
            CREATE PROCEDURE dbg_many_vars(IN p_seed INT, OUT p_sum INT)
            BEGIN
            {decls}
              SET @dbg_user_tag = CONCAT('seed-', p_seed);
              SET p_sum = v1 + v25 + v30;
            END
            """);

        await using var host = await PluginHost.ConnectAsync(server);
        var snap = await host.OkAsync("debug/start", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["name"] = "dbg_many_vars",
            ["type"] = "PROCEDURE",
            ["parameters"] = new JsonObject { ["p_seed"] = "7" },
            ["initial"] = "into"
        });

        // Step past SET @dbg_user_tag so it gets assigned, stop at SET p_sum
        snap = await host.UntilAsync(snap, "paused");
        snap = await host.ContinueAsync(snap, "into");
        snap = await host.UntilAsync(snap, "paused");

        var vars = Snapshots.Variables(snap);
        Assert.Equal("7", vars["p_seed"]);
        Assert.Equal("10", vars["v1"]);
        Assert.Equal("250", vars["v25"]);
        Assert.Equal("300", vars["v30"]);
        Assert.Equal("seed-7", vars["@dbg_user_tag"]);

        snap = await host.ContinueAsync(snap, "continue");
        snap = await host.UntilAsync(snap, "ended");
        Assert.Equal("finished", Snapshots.Outcome(snap));
        Assert.Equal([("p_sum", "560")], Snapshots.Outputs(snap));
    }

    [SandboxFact]
    public async Task Captures_caller_frame_variables_when_paused_in_callee()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.EnsureEngineAsync();

        await server.CreateRoutineAsync("PROCEDURE", "dbg_frame_callee", """
            CREATE PROCEDURE dbg_frame_callee(IN p_in INT, OUT p_out INT)
            BEGIN
              DECLARE v_child INT DEFAULT 0;
              SET v_child = p_in * 2;
              SET p_out = v_child + 1;
            END
            """);
        await server.CreateRoutineAsync("PROCEDURE", "dbg_frame_caller", """
            CREATE PROCEDURE dbg_frame_caller(IN p_base INT, OUT p_res INT)
            BEGIN
              DECLARE v_parent VARCHAR(32) DEFAULT 'init';
              SET v_parent = 'before-call';
              CALL dbg_frame_callee(p_base, p_res);
              SET v_parent = 'after-call';
            END
            """);

        await using var host = await PluginHost.ConnectAsync(server);
        // Put breakpoint on line 5 of callee (SET p_out = ...) and run straight to it without pausing in caller!
        var snap = await host.OkAsync("debug/start", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["name"] = "dbg_frame_caller",
            ["type"] = "PROCEDURE",
            ["parameters"] = new JsonObject { ["p_base"] = "11" },
            ["initial"] = "continue",
            ["unitBreakpoints"] = new JsonArray
            {
                new JsonObject
                {
                    ["database"] = "dbg_demo",
                    ["name"] = "dbg_frame_callee",
                    ["type"] = "PROCEDURE",
                    ["breakpoints"] = new JsonArray { 5 }
                }
            }
        });

        snap = await host.UntilAsync(snap, "paused");
        var stack = snap["pause"]!["stack"]!.AsArray();
        Assert.Equal(2, stack.Count);
        Assert.Equal("dbg_frame_callee", stack[0]!["name"]!.GetValue<string>());
        Assert.Equal("dbg_frame_caller", stack[1]!["name"]!.GetValue<string>());

        var calleeVars = stack[0]!["variables"]!.AsArray().ToDictionary(v => v!["name"]!.GetValue<string>(), v => Snapshots.Text(v!["value"]));
        var callerVars = stack[1]!["variables"]!.AsArray().ToDictionary(v => v!["name"]!.GetValue<string>(), v => Snapshots.Text(v!["value"]));
        Assert.Equal("22", calleeVars["v_child"]);
        Assert.Equal("before-call", callerVars["v_parent"]);
        Assert.Equal("11", callerVars["p_base"]);

        snap = await host.ContinueAsync(snap, "continue");
        snap = await host.UntilAsync(snap, "ended");
        Assert.Equal([("p_res", "23")], Snapshots.Outputs(snap));
    }

    [SandboxFact]
    public async Task Modifies_variables_at_runtime_and_evaluates_watch_expressions()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.EnsureEngineAsync();

        await server.CreateRoutineAsync("PROCEDURE", "dbg_edit_var", """
            CREATE PROCEDURE dbg_edit_var(IN p_x INT, OUT p_label VARCHAR(64), OUT p_total INT)
            BEGIN
              DECLARE v_num INT DEFAULT 10;
              DECLARE v_text VARCHAR(64) DEFAULT 'orig';
              DECLARE v_step INT DEFAULT 0;
              SET @dbg_uv = 'u1';
              SET v_step = 1;
              IF v_num > 50 THEN
                SET p_label = CONCAT(v_text, ':', @dbg_uv);
              ELSE
                SET p_label = 'small';
              END IF;
              SET p_total = v_num + p_x;
            END
            """);

        await using var host = await PluginHost.ConnectAsync(server);
        var snap = await host.OkAsync("debug/start", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["name"] = "dbg_edit_var",
            ["type"] = "PROCEDURE",
            ["parameters"] = new JsonObject { ["p_x"] = "5" },
            ["initial"] = "into"
        });

        // Step past SET @dbg_uv so we are paused right before IF v_num > 50
        snap = await host.UntilAsync(snap, "paused");
        snap = await host.ContinueAsync(snap, "into");
        snap = await host.UntilAsync(snap, "paused");

        // Evaluate expression before editing
        var eval1 = await host.OkAsync("debug/evaluate", new JsonObject
        {
            ["sessionId"] = Snapshots.SessionId(snap),
            ["expression"] = "v_num + p_x * 2"
        });
        Assert.Equal("20", Snapshots.Text(eval1["value"]));
        Assert.Null(Snapshots.Text(eval1["error"]));

        // Read-only protection blocks DML
        var blocked = await host.OkAsync("debug/evaluate", new JsonObject
        {
            ["sessionId"] = Snapshots.SessionId(snap),
            ["expression"] = "DELETE FROM account"
        });
        Assert.NotNull(Snapshots.Text(blocked["error"]));

        // Modify v_num, v_text (including Chinese characters), and @dbg_uv while paused!
        await host.OkAsync("debug/setVariable", new JsonObject
        {
            ["sessionId"] = Snapshots.SessionId(snap),
            ["name"] = "v_num",
            ["value"] = "100"
        });
        await host.OkAsync("debug/setVariable", new JsonObject
        {
            ["sessionId"] = Snapshots.SessionId(snap),
            ["name"] = "v_text",
            ["value"] = "中文测试"
        });
        snap = await host.OkAsync("debug/setVariable", new JsonObject
        {
            ["sessionId"] = Snapshots.SessionId(snap),
            ["name"] = "@dbg_uv",
            ["value"] = "u2"
        });

        // Snapshot reflects edited values immediately
        var vars = Snapshots.Variables(snap);
        Assert.Equal("100", vars["v_num"]);
        Assert.Equal("中文测试", vars["v_text"]);
        Assert.Equal("u2", vars["@dbg_uv"]);

        // Evaluate expression sees edited value
        var eval2 = await host.OkAsync("debug/evaluate", new JsonObject
        {
            ["sessionId"] = Snapshots.SessionId(snap),
            ["expression"] = "v_num > 50"
        });
        Assert.Equal("1", Snapshots.Text(eval2["value"]));

        // Continue: the routine MUST take the v_num > 50 branch and return the overridden values!
        snap = await host.ContinueAsync(snap, "continue");
        snap = await host.UntilAsync(snap, "ended");
        Assert.Equal("finished", Snapshots.Outcome(snap));
        Assert.Equal([("p_label", "中文测试:u2"), ("p_total", "105")], Snapshots.Outputs(snap));
    }

    [SandboxFact]
    public async Task Conditional_and_disabled_breakpoints_filter_pauses()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.EnsureEngineAsync();

        await server.CreateRoutineAsync("PROCEDURE", "dbg_loop_cond", """
            CREATE PROCEDURE dbg_loop_cond(OUT p_final INT)
            BEGIN
              DECLARE v_i INT DEFAULT 0;
              WHILE v_i < 6 DO
                SET v_i = v_i + 1;
                SET p_final = v_i * 10;
              END WHILE;
            END
            """);

        await using var host = await PluginHost.ConnectAsync(server);
        // Line 5 (SET v_i = ...) disabled; Line 6 (SET p_final = ...) conditional v_i = 4
        var snap = await host.OkAsync("debug/start", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["name"] = "dbg_loop_cond",
            ["type"] = "PROCEDURE",
            ["initial"] = "continue",
            ["breakpoints"] = new JsonArray
            {
                new JsonObject { ["line"] = 5, ["enabled"] = false },
                new JsonObject { ["line"] = 6, ["enabled"] = true, ["condition"] = "v_i = 4" }
            }
        });

        snap = await host.UntilAsync(snap, "paused");
        Assert.Equal(6, Snapshots.Line(snap));
        Assert.Equal("4", Snapshots.Variables(snap)["v_i"]);

        snap = await host.ContinueAsync(snap, "continue");
        snap = await host.UntilAsync(snap, "ended");
        Assert.Equal([("p_final", "60")], Snapshots.Outputs(snap));
    }

    [SandboxFact]
    public async Task Supports_pauseOnCaughtError_false_rollbackOnFinish_and_preambleSql()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.EnsureEngineAsync();

        await server.CreateRoutineAsync("PROCEDURE", "dbg_options_demo", """
            CREATE PROCEDURE dbg_options_demo(OUT p_pre INT, OUT p_caught INT)
            BEGIN
              DECLARE CONTINUE HANDLER FOR SQLEXCEPTION SET p_caught = 1;
              SET p_caught = 0;
              SELECT val INTO p_pre FROM tmp_dbg_pre LIMIT 1;
              INSERT INTO audit (note) VALUES ('should-be-rolled-back');
              SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'expected';
            END
            """);

        var beforeCount = await server.ScalarAsync("SELECT COUNT(*) FROM dbg_demo.audit WHERE note = 'should-be-rolled-back'");

        await using var host = await PluginHost.ConnectAsync(server);
        var snap = await host.OkAsync("debug/start", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["name"] = "dbg_options_demo",
            ["type"] = "PROCEDURE",
            ["initial"] = "continue",
            ["options"] = new JsonObject
            {
                ["pauseOnCaughtError"] = false,
                ["rollbackOnFinish"] = true,
                ["instrumentScope"] = "entry",
                ["preambleSql"] = "CREATE TEMPORARY TABLE tmp_dbg_pre (val INT); INSERT INTO tmp_dbg_pre VALUES (42);"
            }
        });

        // With pauseOnCaughtError = false and no breakpoints, it must finish immediately without pausing on SIGNAL!
        snap = await host.UntilAsync(snap, "ended");
        Assert.Equal("finished", Snapshots.Outcome(snap));
        Assert.Null(Snapshots.Text(snap["result"]!["reason"]));
        Assert.True(snap["result"]!["rolledBack"]!.GetValue<bool>());
        Assert.Equal([("p_pre", "42"), ("p_caught", "1")], Snapshots.Outputs(snap));

        // Verify the INSERT was actually rolled back!
        var afterCount = await server.ScalarAsync("SELECT COUNT(*) FROM dbg_demo.audit WHERE note = 'should-be-rolled-back'");
        Assert.Equal(beforeCount, afterCount);
    }

    [SandboxFact]
    public async Task SaveRoutine_updates_valid_ddl_and_restores_on_syntax_error()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.CreateRoutineAsync("PROCEDURE", "dbg_editable", """
            CREATE PROCEDURE dbg_editable(OUT p_v INT)
            BEGIN
              SET p_v = 1;
            END
            """);

        await using var host = await PluginHost.ConnectAsync(server);

        // Save valid change
        var updated = await host.OkAsync("debug/saveRoutine", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["name"] = "dbg_editable",
            ["type"] = "PROCEDURE",
            ["source"] = "CREATE PROCEDURE `dbg_editable`(OUT p_v INT)\nBEGIN\n  SET p_v = 99;\nEND"
        });
        Assert.Contains("99", updated["source"]!.GetValue<string>());
        Assert.NotNull(updated["unit"]);

        // Broken DDL must fail AND restore the previous working routine!
        var err = await host.FailureAsync("debug/saveRoutine", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["name"] = "dbg_editable",
            ["type"] = "PROCEDURE",
            ["source"] = "CREATE PROCEDURE `dbg_editable`(OUT p_v INT)\nBEGIN\n  THIS IS NOT VALID SQL;\nEND"
        });
        Assert.Equal("MYSQL_ERROR", err.Kind);

        var stillThere = await server.ShowCreateAsync("PROCEDURE", "dbg_demo", "dbg_editable");
        Assert.NotNull(stillThere);
        Assert.Contains("99", stillThere);
    }

    [SandboxFact]
    public async Task RunFunction_executes_directly_and_start_steps_through_function()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.CreateRoutineAsync("FUNCTION", "dbg_fn_mul", """
            CREATE FUNCTION dbg_fn_mul(p_a BIGINT UNSIGNED, p_b TINYINT) RETURNS BIGINT UNSIGNED
            DETERMINISTIC
            BEGIN
              DECLARE v_res BIGINT UNSIGNED DEFAULT 0;
              SET v_res = p_a * p_b;
              RETURN v_res;
            END
            """);

        await using var host = await PluginHost.ConnectAsync(server);

        // debug/runFunction executes directly with BIGINT UNSIGNED and TINYINT
        var res = await host.OkAsync("debug/runFunction", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["name"] = "dbg_fn_mul",
            ["parameters"] = new JsonObject { ["p_a"] = "10000000000000000000", ["p_b"] = "1" },
            ["options"] = new JsonObject { ["rollbackOnFinish"] = true }
        });
        Assert.Equal("finished", res["outcome"]!.GetValue<string>());
        Assert.True(res["rolledBack"]!.GetValue<bool>());
        var table = Assert.Single(res["results"]!.AsArray())!.AsObject();
        var row = Assert.Single(table["rows"]!.AsArray())!.AsArray();
        Assert.Equal("10000000000000000000", row[0]!.GetValue<string>());

        // debug/start NOW step-debugs Stored Functions via lockless zero-table hooks!
        var snap = await host.OkAsync("debug/start", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["name"] = "dbg_fn_mul",
            ["type"] = "FUNCTION",
            ["parameters"] = new JsonObject { ["p_a"] = "21", ["p_b"] = "2" },
            ["initial"] = "into"
        });

        // Line 5: SET v_res = p_a * p_b
        snap = await host.UntilAsync(snap, "paused");
        Assert.Equal(5, Snapshots.Line(snap));
        Assert.Equal("21", Snapshots.Variables(snap)["p_a"]);
        Assert.Equal("2", Snapshots.Variables(snap)["p_b"]);
        Assert.Equal("0", Snapshots.Variables(snap)["v_res"]);

        // Line 6: RETURN v_res (after v_res = 42!)
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "into"), "paused");
        Assert.Equal(6, Snapshots.Line(snap));
        Assert.Equal("42", Snapshots.Variables(snap)["v_res"]);

        // Watch expression works inside Stored Function!
        var eval = await host.OkAsync("debug/evaluate", new JsonObject
        {
            ["sessionId"] = Snapshots.SessionId(snap),
            ["expression"] = "v_res + p_a"
        });
        Assert.Equal("63", Snapshots.Text(eval["value"]));

        // Continue to finish and verify return value & original function restoration
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "ended");
        Assert.Equal("finished", Snapshots.Outcome(snap));
        var fnTable = Assert.Single(snap["result"]!["results"]!.AsArray())!.AsObject();
        Assert.Equal("42", fnTable["rows"]![0]![0]!.GetValue<string>());
        Assert.DoesNotContain("__dbx_dbg_", (await server.RoutineRecordAsync("FUNCTION", "dbg_fn_mul")).Definition);
    }

    [SandboxFact]
    public async Task Steps_through_control_flow_conditions_and_overrides_branch_before_evaluation()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.EnsureEngineAsync();

        await server.CreateRoutineAsync("PROCEDURE", "dbg_ctrl_flow", """
            CREATE PROCEDURE dbg_ctrl_flow(IN p_n INT, OUT p_trace VARCHAR(128))
            BEGIN
              DECLARE v_i INT DEFAULT 0;
              DECLARE v_null INT DEFAULT NULL;
              SET p_trace = '';
              IF p_n = 1 THEN
                SET p_trace = CONCAT(p_trace, 'if1,');
              ELSEIF p_n = 2 THEN
                SET p_trace = CONCAT(p_trace, 'elseif2,');
              ELSE
                SET p_trace = CONCAT(p_trace, 'else,');
              END IF;
              w_lbl: WHILE v_i < 3 DO
                SET v_i = v_i + 1;
                IF v_i = 2 THEN ITERATE w_lbl; END IF;
                SET p_trace = CONCAT(p_trace, v_i, ',');
              END WHILE w_lbl;
              WHILE v_null > 0 DO
                SET p_trace = CONCAT(p_trace, 'never,');
              END WHILE;
              REPEAT
                SET v_i = v_i + 10;
              UNTIL v_i >= 13
              END REPEAT;
              CASE p_n
                WHEN 2 THEN SET p_trace = CONCAT(p_trace, 'case2');
                ELSE SET p_trace = CONCAT(p_trace, 'caseOther');
              END CASE;
            END
            """);

        await using var host = await PluginHost.ConnectAsync(server);
        var snap = await host.OkAsync("debug/start", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["name"] = "dbg_ctrl_flow",
            ["type"] = "PROCEDURE",
            ["parameters"] = new JsonObject { ["p_n"] = "1" },
            ["initial"] = "into"
        });

        // Line 5: SET p_trace = ''
        snap = await host.UntilAsync(snap, "paused");
        Assert.Equal(5, Snapshots.Line(snap));

        // Line 6: IF p_n = 1 THEN — edit p_n from 1 to 2 right before evaluating IF!
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "into"), "paused");
        Assert.Equal(6, Snapshots.Line(snap));
        snap = await host.OkAsync("debug/setVariable", new JsonObject
        {
            ["sessionId"] = Snapshots.SessionId(snap),
            ["name"] = "p_n",
            ["value"] = "2"
        });

        // Because p_n is now 2, IF p_n = 1 is false -> stops on line 8 (ELSEIF p_n = 2 THEN)!
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "into"), "paused");
        Assert.Equal(8, Snapshots.Line(snap));

        // Enters ELSEIF body: line 9
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "into"), "paused");
        Assert.Equal(9, Snapshots.Line(snap));

        // Next stop: line 13 (w_lbl: WHILE v_i < 3 DO)
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "into"), "paused");
        Assert.Equal(13, Snapshots.Line(snap));

        // Set breakpoint on UNTIL line (line 23) and CASE line (line 25), then continue!
        await host.OkAsync("debug/setBreakpoints", new JsonObject
        {
            ["sessionId"] = Snapshots.SessionId(snap),
            ["unit"] = 1,
            ["breakpoints"] = new JsonArray { 23, 25 }
        });

        // Hits UNTIL line 23 (proving WHILE w_lbl with ITERATE AND WHILE v_null > 0 both terminated properly!)
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "paused");
        Assert.Equal(23, Snapshots.Line(snap));
        Assert.Equal("13", Snapshots.Variables(snap)["v_i"]);

        // Hits CASE line 25
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "paused");
        Assert.Equal(25, Snapshots.Line(snap));

        // Run to end and verify complete trace!
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "ended");
        Assert.Equal("finished", Snapshots.Outcome(snap));
        Assert.Equal([("p_trace", "elseif2,1,3,case2")], Snapshots.Outputs(snap));
    }

    [SandboxFact]
    public async Task QuickConnect_tests_registers_lists_and_disconnects()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        var ep = server.Endpoint();

        await using var host = await PluginHost.ConnectAsync(server);

        var testRes = await host.OkAsync("debug/testQuickConnect", new JsonObject
        {
            ["name"] = "localhost@mysql8 Debug",
            ["host"] = ep.Host,
            ["port"] = (int)ep.Port,
            ["username"] = ep.UserName,
            ["password"] = ep.Password,
            ["database"] = ep.Database,
            ["sslMode"] = "disabled"
        });
        Assert.True(testRes["success"]!.GetValue<bool>());

        var connected = await host.OkAsync("debug/quickConnect", new JsonObject
        {
            ["name"] = "localhost@mysql8 Debug",
            ["host"] = ep.Host,
            ["port"] = (int)ep.Port,
            ["username"] = ep.UserName,
            ["password"] = ep.Password,
            ["database"] = ep.Database,
            ["sslMode"] = "disabled"
        });
        var quickId = connected["id"]!.GetValue<string>();
        Assert.StartsWith("quick:", quickId);
        Assert.Equal("localhost@mysql8 Debug", connected["name"]!.GetValue<string>());
        Assert.True(connected["quick"]!.GetValue<bool>());

        var listed = await host.OkAsync("debug/listConnections", new JsonObject());
        var conns = listed["connections"]!.AsArray();
        Assert.Contains(conns, c => c!["id"]!.GetValue<string>() == quickId && c["quick"]!.GetValue<bool>());

        var info = await host.OkAsync("debug/serverInfo", new JsonObject { ["connectionId"] = quickId });
        Assert.NotEmpty(info["version"]!.GetValue<string>());

        var disc = await host.OkAsync("debug/quickDisconnect", new JsonObject { ["connectionId"] = quickId });
        Assert.True(disc["ok"]!.GetValue<bool>());

        var listedAfter = await host.OkAsync("debug/listConnections", new JsonObject());
        Assert.DoesNotContain(listedAfter["connections"]!.AsArray(), c => c!["id"]!.GetValue<string>() == quickId);
    }

    [SandboxFact]
    public async Task Lazy_scope_starts_with_entry_only_and_instruments_nested_callees_on_step_into()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.EnsureEngineAsync();

        await server.CreateRoutineAsync("PROCEDURE", "dbg_lazy_leaf", """
            CREATE PROCEDURE dbg_lazy_leaf(IN p_x INT, OUT p_res INT)
            BEGIN
              SET p_res = p_x + 100;
            END
            """);
        await server.CreateRoutineAsync("PROCEDURE", "dbg_lazy_mid", """
            CREATE PROCEDURE dbg_lazy_mid(IN p_x INT, OUT p_res INT)
            BEGIN
              DECLARE v_tmp INT DEFAULT 0;
              CALL dbg_lazy_leaf(p_x, v_tmp);
              SET p_res = v_tmp * 2;
            END
            """);
        await server.CreateRoutineAsync("PROCEDURE", "dbg_lazy_entry", """
            CREATE PROCEDURE dbg_lazy_entry(IN p_in INT, OUT p_out INT)
            BEGIN
              DECLARE v_a INT DEFAULT 0;
              CALL dbg_lazy_leaf(p_in, v_a);
              CALL dbg_lazy_mid(v_a, p_out);
            END
            """);

        await using var host = await PluginHost.ConnectAsync(server);
        var start = await host.OkAsync("debug/start", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["name"] = "dbg_lazy_entry",
            ["type"] = "PROCEDURE",
            ["parameters"] = new JsonObject { ["p_in"] = "5" },
            ["initial"] = "into",
            ["options"] = new JsonObject { ["instrumentScope"] = "lazy" }
        });

        // Starts immediately with ONLY the entry unit (0 callees instrumented upfront!)
        Assert.Single(start["units"]!.AsArray());
        var snap = await host.UntilAsync(start, "paused");
        Assert.Equal("dbg_lazy_entry", Snapshots.Top(snap)["name"]!.GetValue<string>());
        Assert.Equal(4, Snapshots.Line(snap));
        Assert.DoesNotContain("__dbx_dbg_", (await server.RoutineRecordAsync("PROCEDURE", "dbg_lazy_leaf")).Definition);
        Assert.DoesNotContain("__dbx_dbg_", (await server.RoutineRecordAsync("PROCEDURE", "dbg_lazy_mid")).Definition);

        // Step OVER the first CALL (dbg_lazy_leaf): must NOT instrument dbg_lazy_leaf!
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "over"), "paused");
        Assert.Equal(5, Snapshots.Line(snap));
        Assert.Equal("105", Snapshots.Variables(snap)["v_a"]);
        Assert.DoesNotContain("__dbx_dbg_", (await server.RoutineRecordAsync("PROCEDURE", "dbg_lazy_leaf")).Definition);

        // Step INTO dbg_lazy_mid: dynamically instruments dbg_lazy_mid on demand and stops inside it!
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "into"), "paused");
        Assert.Equal("dbg_lazy_mid", Snapshots.Top(snap)["name"]!.GetValue<string>());
        Assert.Equal(4, Snapshots.Line(snap));

        // Step INTO nested dbg_lazy_leaf from inside dbg_lazy_mid: dynamically instruments dbg_lazy_leaf too!
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "into"), "paused");
        Assert.Equal("dbg_lazy_leaf", Snapshots.Top(snap)["name"]!.GetValue<string>());
        Assert.Equal(3, Snapshots.Line(snap));

        // Continue to finish and verify ALL dynamically replaced routines are cleanly restored!
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "ended");
        Assert.Equal("finished", Snapshots.Outcome(snap));
        Assert.Equal([("p_out", "410")], Snapshots.Outputs(snap));
        Assert.DoesNotContain("__dbx_dbg_", (await server.RoutineRecordAsync("PROCEDURE", "dbg_lazy_entry")).Definition);
        Assert.DoesNotContain("__dbx_dbg_", (await server.RoutineRecordAsync("PROCEDURE", "dbg_lazy_mid")).Definition);
        Assert.DoesNotContain("__dbx_dbg_", (await server.RoutineRecordAsync("PROCEDURE", "dbg_lazy_leaf")).Definition);
        Assert.Equal("0", await server.ScalarAsync($"SELECT COUNT(*) FROM {server.EngineSchema}.dbg_journal WHERE restored_at IS NULL"));
    }

    [SandboxFact]
    public async Task Pause_interrupts_running_procedure_and_reports_step_elapsed()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.EnsureEngineAsync();

        await server.CreateRoutineAsync("PROCEDURE", "dbg_pause_loop", """
            CREATE PROCEDURE dbg_pause_loop(OUT p_count INT)
            BEGIN
              DECLARE v_i INT DEFAULT 0;
              WHILE v_i < 25 DO
                DO SLEEP(0.05);
                SET v_i = v_i + 1;
              END WHILE;
              SET p_count = v_i;
            END
            """);

        await using var host = await PluginHost.ConnectAsync(server);
        var snap = await host.OkAsync("debug/start", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["name"] = "dbg_pause_loop",
            ["type"] = "PROCEDURE",
            ["initial"] = "continue"
        });

        snap = await host.UntilAsync(snap, "running");
        await Task.Delay(150);
        await host.OkAsync("debug/pause", new JsonObject
        {
            ["sessionId"] = Snapshots.SessionId(snap)
        });

        snap = await host.UntilAsync(snap, "paused");
        Assert.NotNull(snap["pause"]!["stepElapsedMs"]);
        var vi = int.Parse(Snapshots.Variables(snap)["v_i"]!);
        Assert.InRange(vi, 0, 24);

        snap = await host.ContinueAsync(snap, "continue");
        snap = await host.UntilAsync(snap, "ended");
        Assert.Equal("finished", Snapshots.Outcome(snap));
        Assert.Equal([("p_count", "25")], Snapshots.Outputs(snap));
    }

    [SandboxFact]
    public async Task Conditional_breakpoint_is_skipped_during_step_over_and_tracks_hit_counts()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.EnsureEngineAsync();

        await server.CreateRoutineAsync("PROCEDURE", "dbg_cond_child", """
            CREATE PROCEDURE dbg_cond_child(OUT p_sum INT)
            BEGIN
              DECLARE v_i INT DEFAULT 0;
              SET p_sum = 0;
              WHILE v_i < 5 DO
                SET v_i = v_i + 1;
                SET p_sum = p_sum + v_i;
              END WHILE;
            END
            """);
        await server.CreateRoutineAsync("PROCEDURE", "dbg_cond_parent", """
            CREATE PROCEDURE dbg_cond_parent(OUT p_out INT)
            BEGIN
              CALL dbg_cond_child(p_out);
              SET p_out = p_out + 100;
            END
            """);

        await using var host = await PluginHost.ConnectAsync(server);
        // Line 6 (SET v_i = ...) has impossible condition v_i = 999
        // Line 7 (SET p_sum = ...) has hitCount = 3
        var snap = await host.OkAsync("debug/start", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["name"] = "dbg_cond_parent",
            ["type"] = "PROCEDURE",
            ["initial"] = "into",
            ["options"] = new JsonObject { ["instrumentScope"] = "all" },
            ["unitBreakpoints"] = new JsonArray
            {
                new JsonObject
                {
                    ["database"] = "dbg_demo",
                    ["name"] = "dbg_cond_child",
                    ["type"] = "PROCEDURE",
                    ["breakpoints"] = new JsonArray
                    {
                        new JsonObject { ["line"] = 6, ["enabled"] = true, ["condition"] = "v_i = 999" },
                        new JsonObject { ["line"] = 7, ["enabled"] = true, ["hitCount"] = 3 }
                    }
                }
            }
        });

        // Stopped on line 3 of dbg_cond_parent (CALL dbg_cond_child)
        snap = await host.UntilAsync(snap, "paused");
        Assert.Equal("dbg_cond_parent", Snapshots.Top(snap)["name"]!.GetValue<string>());

        // Step OVER the CALL: false conditional bp on line 6 MUST NOT pause; hitCount=3 on line 7 MUST pause at v_i = 3!
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "over"), "paused");
        Assert.Equal("dbg_cond_child", Snapshots.Top(snap)["name"]!.GetValue<string>());
        Assert.Equal(7, Snapshots.Line(snap));
        Assert.Equal("3", Snapshots.Variables(snap)["v_i"]);
        var bpLine7 = snap["breakpoints"]!.AsArray().First(b => b!["line"]!.GetValue<int>() == 7)!;
        Assert.Equal(3, bpLine7["currentHits"]!.GetValue<int>());

        // Disable breakpoints before continuing to finish (otherwise hitCount >= 3 pauses on v_i = 4 and 5 too)
        await host.OkAsync("debug/enableBreakpoints", new JsonObject
        {
            ["sessionId"] = Snapshots.SessionId(snap),
            ["enabled"] = false
        });
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "ended");
        Assert.Equal("finished", Snapshots.Outcome(snap));
        Assert.Equal([("p_out", "115")], Snapshots.Outputs(snap));
    }

    [SandboxFact]
    public async Task ElapsedMs_excludes_pause_time_and_stop_preserves_partial_results()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.EnsureEngineAsync();

        await server.CreateRoutineAsync("PROCEDURE", "dbg_partial_res", """
            CREATE PROCEDURE dbg_partial_res()
            BEGIN
              DECLARE v_x INT DEFAULT 0;
              SELECT 'first_batch' AS tag;
              SET v_x = 1;
              SELECT 'second_batch' AS tag;
            END
            """);

        await using var host = await PluginHost.ConnectAsync(server);
        var snap = await host.OkAsync("debug/start", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["name"] = "dbg_partial_res",
            ["type"] = "PROCEDURE",
            ["initial"] = "continue",
            ["breakpoints"] = new JsonArray { 5 }
        });

        snap = await host.UntilAsync(snap, "paused");
        Assert.Equal(5, Snapshots.Line(snap));

        // Sleep 600ms while paused — this user thinking time must NOT be counted in elapsedMs!
        await Task.Delay(600);
        snap = await host.OkAsync("debug/stop", new JsonObject
        {
            ["sessionId"] = Snapshots.SessionId(snap)
        });
        snap = await host.UntilAsync(snap, "ended");

        Assert.Equal("stopped", Snapshots.Outcome(snap));
        var elapsedMs = snap["result"]!["elapsedMs"]!.GetValue<long>();
        Assert.True(elapsedMs < 500, $"Expected active elapsedMs < 500 (excluding 600ms pause), got {elapsedMs}");

        // Partial result set emitted before the breakpoint must be preserved!
        var results = snap["result"]!["results"]!.AsArray();
        Assert.Single(results);
        Assert.Equal("first_batch", results[0]!["rows"]![0]![0]!.GetValue<string>());
    }

    [SandboxFact]
    public async Task SaveRoutine_rejects_in_place_rename_and_preserves_collation()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await using (var conn = await server.OpenAsync())
        {
            await conn.ChangeDatabaseAsync("dbg_demo");
            await using (var drop = new MySqlCommand("DROP PROCEDURE IF EXISTS dbg_demo.`dbg_save_coll`", conn))
                await drop.ExecuteNonQueryAsync();
            await using (var setNames = new MySqlCommand("SET NAMES utf8mb4 COLLATE utf8mb4_unicode_ci", conn))
                await setNames.ExecuteNonQueryAsync();
            await using (var create = new MySqlCommand("""
                CREATE PROCEDURE dbg_save_coll(OUT p_v INT)
                BEGIN
                  SET p_v = 1;
                END
                """, conn))
                await create.ExecuteNonQueryAsync();
        }

        await using var host = await PluginHost.ConnectAsync(server);

        // Attempting to rename in-place must be refused before dropping the original
        var renamed = await host.FailureAsync("debug/saveRoutine", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["name"] = "dbg_save_coll",
            ["type"] = "PROCEDURE",
            ["source"] = "CREATE PROCEDURE `dbg_other_name`(OUT p_v INT)\nBEGIN\n  SET p_v = 2;\nEND"
        });
        Assert.Equal("INVALID_INPUT", renamed.Kind);
        Assert.Contains("SET p_v = 1", await server.ShowCreateAsync("PROCEDURE", "dbg_demo", "dbg_save_coll"));

        // Valid save must preserve utf8mb4_unicode_ci collation_connection
        var saved = await host.OkAsync("debug/saveRoutine", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["name"] = "dbg_save_coll",
            ["type"] = "PROCEDURE",
            ["source"] = "CREATE PROCEDURE `dbg_save_coll`(OUT p_v INT)\nBEGIN\n  SET p_v = 77;\nEND"
        });
        Assert.Equal("utf8mb4_unicode_ci", saved["collationConnection"]!.GetValue<string>());
        var rec = await server.RoutineRecordAsync("PROCEDURE", "dbg_save_coll");
        Assert.Equal("utf8mb4_unicode_ci", rec.Collation);
    }

    [SandboxFact]
    public async Task StartScript_debugs_standalone_sql_steps_into_callee_tracks_timings_and_cleans_up()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.EnsureEngineAsync();

        await server.CreateRoutineAsync("PROCEDURE", "dbg_script_callee", """
            CREATE PROCEDURE dbg_script_callee(IN p_x INT, OUT p_y INT)
            BEGIN
              SET p_y = p_x * 3;
            END
            """);

        var script = """
            SET @s_in = 7;
            SET @s_out = 0;
            CALL dbg_script_callee(@s_in, @s_out);
            SELECT @s_in AS input_val, @s_out AS output_val;
            """;

        await using var host = await PluginHost.ConnectAsync(server);

        var prep = await host.OkAsync("debug/prepareScript", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["script"] = script,
            ["name"] = "ad_hoc.sql"
        });
        Assert.Equal(4, prep["unit"]!["statements"]!.AsArray().Count);

        var start = await host.OkAsync("debug/startScript", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["script"] = script,
            ["initial"] = "into",
            ["options"] = new JsonObject { ["instrumentScope"] = "lazy" }
        });
        var tempProcName = start["units"]![0]!["name"]!.GetValue<string>();
        Assert.StartsWith("__dbx_script_", tempProcName);

        // Line 1: SET @s_in = 7
        var snap = await host.UntilAsync(start, "paused");
        Assert.Equal(1, Snapshots.Line(snap));

        // Line 2: SET @s_out = 0
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "into"), "paused");
        Assert.Equal(2, Snapshots.Line(snap));
        Assert.Equal("7", Snapshots.Variables(snap)["@s_in"]);

        // Line 3: CALL dbg_script_callee(@s_in, @s_out)
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "into"), "paused");
        Assert.Equal(3, Snapshots.Line(snap));

        // Step INTO dbg_script_callee via lazy JIT!
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "into"), "paused");
        Assert.Equal("dbg_script_callee", Snapshots.Top(snap)["name"]!.GetValue<string>());

        // Continue to end
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "ended");
        Assert.Equal("finished", Snapshots.Outcome(snap));

        // Verify SELECT result set
        var table = Assert.Single(snap["result"]!["results"]!.AsArray())!.AsObject();
        var row = Assert.Single(table["rows"]!.AsArray())!.AsArray();
        Assert.Equal("7", row[0]!.GetValue<string>());
        Assert.Equal("21", row[1]!.GetValue<string>());

        // Verify per-statement timings were recorded
        var timings = snap["timings"]!.AsArray();
        Assert.True(timings.Count >= 3, $"Expected >= 3 statement timings, got {timings.Count}");

        // Verify temporary wrapper procedure was cleanly dropped and journal closed!
        Assert.Equal(0, await server.CountRoutineAsync(tempProcName));
        Assert.Equal("0", await server.ScalarAsync($"SELECT COUNT(*) FROM {server.EngineSchema}.dbg_journal WHERE restored_at IS NULL"));
    }

    [SandboxFact]
    public async Task Trigger_supports_step_debugging_new_old_variables_watches_and_rollback()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.EnsureEngineAsync();

        await using (var conn = await server.OpenAsync())
        {
            await conn.ChangeDatabaseAsync("dbg_demo");
            await using (var drop = new MySqlCommand("DROP TRIGGER IF EXISTS dbg_demo.`dbg_trg_balance`", conn))
                await drop.ExecuteNonQueryAsync();
            await using (var create = new MySqlCommand("""
                CREATE TRIGGER dbg_trg_balance AFTER UPDATE ON account FOR EACH ROW
                BEGIN
                  DECLARE v_diff DECIMAL(12,2) DEFAULT 0;
                  SET v_diff = NEW.balance - OLD.balance;
                  INSERT INTO audit (note) VALUES (CONCAT('trg_diff:', v_diff));
                END
                """, conn))
                await create.ExecuteNonQueryAsync();
        }

        try
        {
            var beforeAudit = await server.ScalarAsync("SELECT COUNT(*) FROM dbg_demo.audit WHERE note LIKE 'trg_diff:%'");
            await using var host = await PluginHost.ConnectAsync(server);

            var prep = await host.OkAsync("debug/prepare", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_trg_balance",
                ["type"] = "TRIGGER"
            });
            Assert.NotNull(prep["unit"]);
            Assert.Equal(2, prep["unit"]!["statements"]!.AsArray().Count);

            var snap = await host.OkAsync("debug/start", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_trg_balance",
                ["type"] = "TRIGGER",
                ["initial"] = "into",
                ["options"] = new JsonObject
                {
                    ["rollbackOnFinish"] = true,
                    ["triggerSql"] = "UPDATE account SET balance = balance + 15 WHERE id = 1;"
                }
            });

            // Line 4: SET v_diff = NEW.balance - OLD.balance
            snap = await host.UntilAsync(snap, "paused");
            var vars1 = Snapshots.Variables(snap);
            Assert.True(vars1.ContainsKey("NEW.balance"));
            Assert.True(vars1.ContainsKey("OLD.balance"));

            // Step to Line 5: INSERT INTO audit ...
            snap = await host.UntilAsync(await host.ContinueAsync(snap, "into"), "paused");
            var vars2 = Snapshots.Variables(snap);
            Assert.Equal(15m, decimal.Parse(vars2["v_diff"]!, System.Globalization.CultureInfo.InvariantCulture));

            // Watch expression referencing NEW.balance and OLD.balance!
            var eval = await host.OkAsync("debug/evaluate", new JsonObject
            {
                ["sessionId"] = Snapshots.SessionId(snap),
                ["expression"] = "NEW.balance - OLD.balance"
            });
            Assert.Equal(15m, decimal.Parse(Snapshots.Text(eval["value"])!, System.Globalization.CultureInfo.InvariantCulture));

            snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "ended");
            Assert.Equal("finished", Snapshots.Outcome(snap));
            Assert.True(snap["result"]!["rolledBack"]!.GetValue<bool>());

            // Verify rollback prevented permanent audit row AND original trigger was restored!
            Assert.Equal(beforeAudit, await server.ScalarAsync("SELECT COUNT(*) FROM dbg_demo.audit WHERE note LIKE 'trg_diff:%'"));
            var restoredTrg = await server.ShowCreateAsync("TRIGGER", "dbg_demo", "dbg_trg_balance");
            Assert.NotNull(restoredTrg);
            Assert.DoesNotContain("__dbx_dbg_", restoredTrg);
        }
        finally
        {
            await using var conn = await server.OpenAsync();
            await using var drop = new MySqlCommand("DROP TRIGGER IF EXISTS dbg_demo.`dbg_trg_balance`", conn);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [SandboxFact]
    public async Task InnoDb_runtime_engine_supports_debugging_breakpoints_and_rollback_sandbox()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await using (var conn = await server.OpenAsync())
        {
            await EngineInstaller.InstallAsync(conn, server.EngineSchema, DbxMySqlDebugger.Logging.Log.Open(), CancellationToken.None, forceInnoDb: true);
            Assert.True(await EngineInstaller.IsInnoDbRuntimeAsync(conn, server.EngineSchema, CancellationToken.None));
        }

        try
        {
            await server.CreateRoutineAsync("PROCEDURE", "dbg_innodb_tx", """
                CREATE PROCEDURE dbg_innodb_tx(OUT p_val INT)
                BEGIN
                  DECLARE v_x INT DEFAULT 10;
                  INSERT INTO audit (note) VALUES ('innodb-tx-test');
                  SET v_x = v_x + 5;
                  SET p_val = v_x;
                END
                """);

            var beforeCount = await server.ScalarAsync("SELECT COUNT(*) FROM dbg_demo.audit WHERE note = 'innodb-tx-test'");

            await using var host = await PluginHost.ConnectAsync(server);
            var snap = await host.OkAsync("debug/start", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_innodb_tx",
                ["type"] = "PROCEDURE",
                ["initial"] = "into",
                ["options"] = new JsonObject { ["rollbackOnFinish"] = true }
            });

            // Line 4: INSERT INTO audit
            snap = await host.UntilAsync(snap, "paused");
            Assert.Equal(4, Snapshots.Line(snap));

            // Add dynamic breakpoint on line 6 mid-transaction (must be visible to target under READ COMMITTED!)
            await host.OkAsync("debug/setBreakpoints", new JsonObject
            {
                ["sessionId"] = Snapshots.SessionId(snap),
                ["unit"] = 1,
                ["breakpoints"] = new JsonArray { 6 }
            });

            // Continue to dynamic breakpoint on line 6
            snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "paused");
            Assert.Equal(6, Snapshots.Line(snap));
            Assert.Equal("15", Snapshots.Variables(snap)["v_x"]);

            // Modify variable mid-transaction under InnoDB runtime tables!
            await host.OkAsync("debug/setVariable", new JsonObject
            {
                ["sessionId"] = Snapshots.SessionId(snap),
                ["name"] = "v_x",
                ["value"] = "99"
            });

            snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "ended");
            Assert.Equal("finished", Snapshots.Outcome(snap));
            Assert.True(snap["result"]!["rolledBack"]!.GetValue<bool>());
            Assert.Equal([("p_val", "99")], Snapshots.Outputs(snap));
            Assert.Equal(beforeCount, await server.ScalarAsync("SELECT COUNT(*) FROM dbg_demo.audit WHERE note = 'innodb-tx-test'"));
        }
        finally
        {
            // Restore default runtime table engine for subsequent sandbox tests
            await using var conn = await server.OpenAsync();
            await EngineInstaller.InstallAsync(conn, server.EngineSchema, DbxMySqlDebugger.Logging.Log.Open(), CancellationToken.None, forceInnoDb: false);
        }
    }

    [SandboxFact]
    public async Task Watch_reads_uncommitted_sandbox_rows_accurate_row_count_and_hints_temp_table()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.CreateRoutineAsync("PROCEDURE", "dbg_watch_tx_rc", """
            CREATE PROCEDURE dbg_watch_tx_rc(OUT p_rc INT)
            BEGIN
              INSERT INTO audit (note) VALUES ('watch-uncommitted-row');
              SET p_rc = ROW_COUNT();
            END
            """);

        await using var host = await PluginHost.ConnectAsync(server);
        var snap = await host.OkAsync("debug/start", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["name"] = "dbg_watch_tx_rc",
            ["type"] = "PROCEDURE",
            ["initial"] = "into",
            ["options"] = new JsonObject { ["rollbackOnFinish"] = true }
        });

        // Line 3: INSERT INTO audit
        snap = await host.UntilAsync(snap, "paused");
        Assert.Equal(3, Snapshots.Line(snap));

        // Step over INSERT -> now at line 4 (SET p_rc = ROW_COUNT())
        snap = await host.UntilAsync(await host.ContinueAsync(snap, "over"), "paused");
        Assert.Equal(4, Snapshots.Line(snap));

        var sid = Snapshots.SessionId(snap);
        // Watch must see uncommitted row written inside rollback sandbox (READ UNCOMMITTED)
        var uncommitted = await host.OkAsync("debug/evaluate", new JsonObject
        {
            ["sessionId"] = sid,
            ["expression"] = "SELECT COUNT(*) FROM audit WHERE note = 'watch-uncommitted-row'"
        });
        Assert.Null(uncommitted["error"]);
        Assert.Equal("1", uncommitted["value"]!.GetValue<string>());

        // Watch ROW_COUNT() must reflect the target connection's last INSERT row count (= 1)
        var rcEval = await host.OkAsync("debug/evaluate", new JsonObject
        {
            ["sessionId"] = sid,
            ["expression"] = "ROW_COUNT()"
        });
        Assert.Null(rcEval["error"]);
        Assert.Equal("1", rcEval["value"]!.GetValue<string>());

        // Non-existent / temp table watch returns a helpful hint mentioning TEMPORARY TABLE
        var missingTbl = await host.OkAsync("debug/evaluate", new JsonObject
        {
            ["sessionId"] = sid,
            ["expression"] = "SELECT * FROM tmp_nonexistent_watch_tbl"
        });
        Assert.Contains("TEMPORARY TABLE", missingTbl["error"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);

        snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "ended");
        Assert.Equal("finished", Snapshots.Outcome(snap));
        Assert.True(snap["result"]!["rolledBack"]!.GetValue<bool>());
        Assert.Equal([("p_rc", "1")], Snapshots.Outputs(snap));
    }

    [SandboxFact]
    public async Task Procedure_steps_into_trigger_on_dml_with_merged_stack_and_returns_to_caller()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await using (var conn = await server.OpenAsync())
        {
            await using var drop = new MySqlCommand("DROP TRIGGER IF EXISTS dbg_demo.`dbg_cross_trg`", conn);
            await drop.ExecuteNonQueryAsync();
            await using var create = new MySqlCommand("""
                CREATE TRIGGER dbg_demo.`dbg_cross_trg` BEFORE UPDATE ON dbg_demo.`account`
                FOR EACH ROW
                BEGIN
                  DECLARE v_delta DECIMAL(12,2);
                  SET v_delta = NEW.balance - OLD.balance;
                  IF v_delta > 0 THEN
                    SET NEW.balance = NEW.balance + 1;
                  END IF;
                END
                """, conn);
            await create.ExecuteNonQueryAsync();
        }

        await server.CreateRoutineAsync("PROCEDURE", "dbg_cross_dml_proc", """
            CREATE PROCEDURE dbg_cross_dml_proc(OUT p_after DECIMAL(12,2))
            BEGIN
              UPDATE account SET balance = balance + 10 WHERE id = 1;
              SELECT balance INTO p_after FROM account WHERE id = 1;
            END
            """);

        try
        {
            var beforeBal = await server.ScalarAsync("SELECT balance FROM dbg_demo.account WHERE id = 1");
            await using var host = await PluginHost.ConnectAsync(server);
            var snap = await host.OkAsync("debug/start", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_cross_dml_proc",
                ["type"] = "PROCEDURE",
                ["initial"] = "into",
                ["options"] = new JsonObject { ["rollbackOnFinish"] = true, ["instrumentScope"] = "lazy" }
            });

            // Line 3: UPDATE account
            snap = await host.UntilAsync(snap, "paused");
            Assert.Equal("dbg_cross_dml_proc", Snapshots.Top(snap)["name"]!.GetValue<string>());
            Assert.Equal(3, Snapshots.Line(snap));

            // F11 on UPDATE dynamically instruments dbg_cross_trg and pauses inside it with merged call stack!
            snap = await host.UntilAsync(await host.ContinueAsync(snap, "into"), "paused");
            Assert.Equal("TRIGGER", Snapshots.Top(snap)["type"]!.GetValue<string>());
            Assert.Equal("dbg_cross_trg", Snapshots.Top(snap)["name"]!.GetValue<string>());
            var stack = snap["pause"]!["stack"]!.AsArray();
            Assert.Equal(2, stack.Count);
            Assert.Equal("dbg_cross_trg", stack[0]!["name"]!.GetValue<string>());
            Assert.Equal("dbg_cross_dml_proc", stack[1]!["name"]!.GetValue<string>());
            Assert.Equal(3, stack[1]!["line"]!.GetValue<int>());

            // Step over inside trigger, then Step Out back to caller line 4
            snap = await host.UntilAsync(await host.ContinueAsync(snap, "over"), "paused");
            Assert.Equal("dbg_cross_trg", Snapshots.Top(snap)["name"]!.GetValue<string>());
            Assert.Equal(10m, decimal.Parse(Snapshots.Variables(snap)["v_delta"]!, System.Globalization.CultureInfo.InvariantCulture));

            snap = await host.UntilAsync(await host.ContinueAsync(snap, "out"), "paused");
            Assert.Equal("dbg_cross_dml_proc", Snapshots.Top(snap)["name"]!.GetValue<string>());
            Assert.Equal(4, Snapshots.Line(snap));

            snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "ended");
            Assert.Equal("finished", Snapshots.Outcome(snap));
            Assert.True(snap["result"]!["rolledBack"]!.GetValue<bool>());
            Assert.Equal(beforeBal, await server.ScalarAsync("SELECT balance FROM dbg_demo.account WHERE id = 1"));
        }
        finally
        {
            await using var conn = await server.OpenAsync();
            await using var drop = new MySqlCommand("DROP TRIGGER IF EXISTS dbg_demo.`dbg_cross_trg`", conn);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [SandboxFact]
    public async Task Lockless_function_pauses_on_runtime_error_with_error_details()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.CreateRoutineAsync("FUNCTION", "dbg_fn_err_demo", """
            CREATE FUNCTION dbg_fn_err_demo(p_x INT) RETURNS INT
              DETERMINISTIC
            BEGIN
              DECLARE v_res INT DEFAULT 0;
              SET v_res = p_x + 1;
              SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'boom-in-function';
              RETURN v_res;
            END
            """);

        await using var host = await PluginHost.ConnectAsync(server);
        var snap = await host.OkAsync("debug/start", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["name"] = "dbg_fn_err_demo",
            ["type"] = "FUNCTION",
            ["parameters"] = new JsonObject { ["p_x"] = "41" },
            ["initial"] = "continue"
        });

        // Must pause on SIGNAL line with error details even without any breakpoint!
        snap = await host.UntilAsync(snap, "paused");
        var top = Snapshots.Top(snap);
        Assert.True(top["isError"]!.GetValue<bool>());
        Assert.Equal(1644, top["errorCode"]!.GetValue<int>());
        Assert.Equal("45000", top["sqlState"]!.GetValue<string>());
        Assert.Equal("boom-in-function", top["message"]!.GetValue<string>());
        Assert.Equal("42", Snapshots.Variables(snap)["v_res"]);

        snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "ended");
        Assert.Equal("failed", Snapshots.Outcome(snap));
        Assert.Equal(1644, snap["result"]!["errorCode"]!.GetValue<int>());
    }

    [SandboxFact]
    public async Task SaveRoutine_supports_trigger_edit_and_rollback_on_syntax_error()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await using (var conn = await server.OpenAsync())
        {
            await using var drop = new MySqlCommand("DROP TRIGGER IF EXISTS dbg_demo.`dbg_edit_trg`", conn);
            await drop.ExecuteNonQueryAsync();
            await using var create = new MySqlCommand("""
                CREATE TRIGGER dbg_demo.`dbg_edit_trg` BEFORE INSERT ON dbg_demo.`audit`
                FOR EACH ROW
                BEGIN
                  SET NEW.note = CONCAT('v1:', NEW.note);
                END
                """, conn);
            await create.ExecuteNonQueryAsync();
        }

        try
        {
            await using var host = await PluginHost.ConnectAsync(server);
            // Valid trigger compile & save
            var saved = await host.OkAsync("debug/saveRoutine", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_edit_trg",
                ["type"] = "TRIGGER",
                ["source"] = """
                    CREATE TRIGGER `dbg_edit_trg` BEFORE INSERT ON `audit`
                    FOR EACH ROW
                    BEGIN
                      SET NEW.note = CONCAT('v2:', NEW.note);
                    END
                    """
            });
            Assert.Contains("v2:", saved["source"]!.GetValue<string>());

            // Invalid DDL must fail and restore v2 automatically
            var err = await host.FailureAsync("debug/saveRoutine", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_edit_trg",
                ["type"] = "TRIGGER",
                ["source"] = "CREATE TRIGGER `dbg_edit_trg` BEFORE INSERT ON `audit` FOR EACH ROW BEGIN BROKEN SYNTAX; END"
            });
            Assert.Equal("MYSQL_ERROR", err.Kind);

            var afterFail = await host.OkAsync("debug/prepare", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_edit_trg",
                ["type"] = "TRIGGER"
            });
            Assert.Contains("v2:", afterFail["source"]!.GetValue<string>());
        }
        finally
        {
            await using var conn = await server.OpenAsync();
            await using var drop = new MySqlCommand("DROP TRIGGER IF EXISTS dbg_demo.`dbg_edit_trg`", conn);
            await drop.ExecuteNonQueryAsync();
        }
    }

    [SandboxFact]
    public async Task Event_can_be_listed_prepared_step_debugged_and_saved()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await using (var conn = await server.OpenAsync())
        {
            await using var drop = new MySqlCommand("DROP EVENT IF EXISTS dbg_demo.`dbg_ev_demo`", conn);
            await drop.ExecuteNonQueryAsync();
            await using var create = new MySqlCommand("""
                CREATE EVENT dbg_demo.`dbg_ev_demo`
                ON SCHEDULE EVERY 1 DAY
                DISABLE
                DO
                BEGIN
                  DECLARE v_tag VARCHAR(32) DEFAULT 'ev-run';
                  INSERT INTO audit (note) VALUES (v_tag);
                END
                """, conn);
            await create.ExecuteNonQueryAsync();
        }

        try
        {
            await using var host = await PluginHost.ConnectAsync(server);
            var objects = await host.OkAsync("debug/listObjects", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId
            });
            var events = objects["events"]!["dbg_demo"]!.AsArray();
            Assert.Contains(events, e => e!["name"]!.GetValue<string>() == "dbg_ev_demo");

            var prepared = await host.OkAsync("debug/prepare", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_ev_demo",
                ["type"] = "EVENT"
            });
            Assert.NotNull(prepared["unit"]);
            Assert.Null(prepared["issue"]);

            var snap = await host.OkAsync("debug/start", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_ev_demo",
                ["type"] = "EVENT",
                ["initial"] = "into",
                ["options"] = new JsonObject { ["rollbackOnFinish"] = true }
            });
            snap = await host.UntilAsync(snap, "paused");
            Assert.Equal("EVENT", Snapshots.Top(snap)["type"]!.GetValue<string>());
            Assert.Equal("dbg_ev_demo", Snapshots.Top(snap)["name"]!.GetValue<string>());
            Assert.Equal("ev-run", Snapshots.Variables(snap)["v_tag"]);

            snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "ended");
            Assert.Equal("finished", Snapshots.Outcome(snap));
            Assert.True(snap["result"]!["rolledBack"]!.GetValue<bool>());

            // Verify temporary wrapper procedure was cleaned up
            var leftover = await server.ScalarAsync("SELECT COUNT(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = 'dbg_demo' AND ROUTINE_NAME LIKE '__dbx_event_%'");
            Assert.Equal("0", leftover);

            // Verify table columns endpoint works too
            var cols = await host.OkAsync("debug/getTableColumns", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["tables"] = new JsonArray { "account", "audit" }
            });
            var accountCols = cols["columns"]!["account"]!.AsArray().Select(c => c!.GetValue<string>()).ToArray();
            Assert.Contains("balance", accountCols);
        }
        finally
        {
            await using var conn = await server.OpenAsync();
            await using var drop = new MySqlCommand("DROP EVENT IF EXISTS dbg_demo.`dbg_ev_demo`", conn);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
