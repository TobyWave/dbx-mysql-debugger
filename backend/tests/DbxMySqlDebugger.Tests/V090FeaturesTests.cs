using System.Text.Json.Nodes;
using DbxMySqlDebugger.Connections;
using DbxMySqlDebugger.Engine;
using DbxMySqlDebugger.MySql;
using DbxMySqlDebugger.Sql;
using MySqlConnector;

namespace DbxMySqlDebugger.Tests;

public class V090UnitTests
{
    [Fact]
    public void UnitFactory_extracts_temp_tables_and_before_trigger_new_override_flag()
    {
        const string proc = """
            CREATE PROCEDURE tmp_demo()
            BEGIN
              CREATE TEMPORARY TABLE IF NOT EXISTS tmp_items (id INT, label VARCHAR(64), PRIMARY KEY (id));
              CREATE TEMPORARY TABLE tmp_copy LIKE orders;
              CREATE TEMPORARY TABLE tmp_proj AS SELECT a AS col_a, b col_b FROM t1;
              SELECT COUNT(*) FROM tmp_items;
            END
            """;

        var unit = UnitFactory.Create(1, "PROCEDURE", "dbg_demo", "tmp_demo", proc, "dbx_mysql_debug");
        Assert.True(unit.TempTables.TryGetValue("tmp_items", out var itemCols));
        Assert.Equal(["id", "label"], itemCols);
        Assert.True(unit.TempTables.TryGetValue("tmp_copy", out var copyCols));
        Assert.Equal(["LIKE:orders"], copyCols);
        Assert.True(unit.TempTables.TryGetValue("tmp_proj", out var projCols));
        Assert.Equal(["col_a", "col_b"], projCols);

        const string beforeTrg = """
            CREATE TRIGGER trg_before_ins BEFORE INSERT ON account FOR EACH ROW
            BEGIN
              SET NEW.name = UPPER(NEW.name);
            END
            """;
        var beforeUnit = UnitFactory.Create(1, "TRIGGER", "dbg_demo", "trg_before_ins", beforeTrg, "dbx_mysql_debug");
        Assert.True(beforeUnit.AllowsNewRowOverride);
        Assert.Contains("WHEN _utf8mb4'new.name'", beforeUnit.InstrumentedStatement);

        const string afterTrg = """
            CREATE TRIGGER trg_after_ins AFTER INSERT ON account FOR EACH ROW
            BEGIN
              SET @seen = NEW.name;
            END
            """;
        var afterUnit = UnitFactory.Create(1, "TRIGGER", "dbg_demo", "trg_after_ins", afterTrg, "dbx_mysql_debug");
        Assert.False(afterUnit.AllowsNewRowOverride);
        Assert.DoesNotContain("WHEN _utf8mb4'new.name'", afterUnit.InstrumentedStatement);
    }

    [Fact]
    public void ExpressionEvaluator_detects_session_sysvars_and_builds_safe_target_eval_sql()
    {
        Assert.True(ExpressionEvaluator.ReferencesSessionSystemVariable("@@sql_mode"));
        Assert.True(ExpressionEvaluator.ReferencesSessionSystemVariable("SELECT @@SESSION.group_concat_max_len"));
        Assert.False(ExpressionEvaluator.ReferencesSessionSystemVariable("SELECT @user_var + 1"));

        var vars = new[]
        {
            new VariableValue("v_min", "INT", System.Text.Encoding.UTF8.GetBytes("10")),
            new VariableValue("v_tag", "VARCHAR(32)", System.Text.Encoding.UTF8.GetBytes("a'b")),
        };
        var (sql, err) = ExpressionEvaluator.BuildTargetEvalSql("dbg_demo", vars, "SELECT COUNT(*) FROM tmp_x WHERE id >= v_min AND tag = v_tag");
        Assert.Null(err);
        Assert.NotNull(sql);
        Assert.Contains("INTO @__dbx_dbg_ev_val", sql);
        Assert.Contains("`dbg_demo`.`tmp_x`", sql);
        Assert.Contains("id >= 10", sql);
        Assert.Contains("'a''b'", sql);

        var (badSql, badErr) = ExpressionEvaluator.BuildTargetEvalSql("dbg_demo", vars, "DROP TABLE tmp_x");
        Assert.Null(badSql);
        Assert.NotNull(badErr);
    }

    [Fact]
    public void DirectScript_and_ProcedureScript_honor_startLineOffset_for_selection_debugging()
    {
        const string snippet = "SET @a = 1;\nSELECT @a;";
        var direct = UnitFactory.CreateDirectScript(1, "dbg_demo", "sel.sql", snippet, startLineOffset: 9);
        Assert.Equal([10, 11], direct.Statements.Select(s => s.Line).ToArray());

        var proc = UnitFactory.CreateScript(1, "dbg_demo", "__dbx_sel", snippet, "dbx_mysql_debug", includeExitStop: false, startLineOffset: 9);
        Assert.Equal([10, 11], proc.Statements.Select(s => s.Line).ToArray());
    }

    [Fact]
    public void QuickConnect_endpoint_parses_ssl_certs_and_ssh_tunnel_settings()
    {
        var ep = DbxConnectionEndpoint.FromQuickConnect(new JsonObject
        {
            ["name"] = "Prod Tunnel",
            ["host"] = "10.0.0.8",
            ["port"] = 3306,
            ["username"] = "dev",
            ["password"] = "secret",
            ["sslMode"] = "verify-ca",
            ["sslCa"] = "/etc/ssl/ca.pem",
            ["sslCert"] = "/etc/ssl/client.pem",
            ["sslKey"] = "/etc/ssl/client.key",
            ["sshHost"] = "bastion.internal",
            ["sshPort"] = 2222,
            ["sshUser"] = "ops",
            ["sshKeyPath"] = "~/.ssh/id_ed25519",
        }, "quick:ssh1");

        Assert.Equal("/etc/ssl/ca.pem", ep.SslCa);
        Assert.Equal("/etc/ssl/client.pem", ep.SslCert);
        Assert.Equal("/etc/ssl/client.key", ep.SslKey);
        Assert.True(ep.UsesSshTunnel);
        Assert.Equal("bastion.internal", ep.SshHost);
        Assert.Equal((ushort)2222, ep.SshPort);
        Assert.Equal("ops", ep.SshUser);
        Assert.Equal("~/.ssh/id_ed25519", ep.SshKeyPath);

        var forwarded = ep.WithForwardedEndpoint("127.0.0.1", 54321);
        Assert.Equal("127.0.0.1", forwarded.Host);
        Assert.Equal((ushort)54321, forwarded.Port);
        Assert.Equal("/etc/ssl/ca.pem", forwarded.SslCa);
    }

    [Fact]
    public void Instrumenter_emits_attach_claim_hook_only_when_attachSessionId_is_set()
    {
        const string proc = "CREATE PROCEDURE p_att() BEGIN SET @x = 1; END";
        var normal = UnitFactory.Create(1, "PROCEDURE", "dbg_demo", "p_att", proc, "dbx_mysql_debug");
        Assert.DoesNotContain(".claim", normal.InstrumentedStatement);

        var attach = UnitFactory.Create(1, "PROCEDURE", "dbg_demo", "p_att", proc, "dbx_mysql_debug", attachSessionId: "ABCDEF0123456789");
        Assert.Contains("dbxdbg.ABCDEF0123456789.claim", attach.InstrumentedStatement);
        Assert.Contains("target_conn_id", attach.InstrumentedStatement);
    }
}

public class V090SandboxTests : SandboxTestBase
{
    [SandboxFact]
    public async Task Paused_procedure_evaluates_temp_table_and_real_session_sysvars_and_previews_temp_table()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.CreateRoutineAsync("PROCEDURE", "dbg_v090_temp", """
            CREATE PROCEDURE dbg_v090_temp()
            BEGIN
              SET SESSION group_concat_max_len = 23456;
              CREATE TEMPORARY TABLE tmp_v090 (id INT, title VARCHAR(32));
              INSERT INTO tmp_v090 VALUES (1, 'alpha'), (2, 'beta');
              SET @done = 1;
            END
            """);

        try
        {
            await using var host = await PluginHost.ConnectAsync(server);
            var snap = await host.OkAsync("debug/start", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_v090_temp",
                ["type"] = "PROCEDURE",
                ["breakpoints"] = new JsonArray { 6 },
                ["initial"] = "continue"
            });

            snap = await host.UntilAsync(snap, "paused");
            Assert.Equal(6, Snapshots.Line(snap));
            var sid = snap["sessionId"]!.GetValue<string>();

            // 1. Watch against target-private TEMPORARY TABLE succeeds transparently via target eval bridge!
            var tempCount = await host.OkAsync("debug/evaluate", new JsonObject
            {
                ["sessionId"] = sid,
                ["expression"] = "SELECT COUNT(*) FROM tmp_v090"
            });
            Assert.Null(tempCount["error"]);
            Assert.Equal("2", tempCount["value"]?.GetValue<string>());

            // 2. Watch against @@SESSION.group_concat_max_len reflects the debugged target connection's real value!
            var sysVar = await host.OkAsync("debug/evaluate", new JsonObject
            {
                ["sessionId"] = sid,
                ["expression"] = "@@SESSION.group_concat_max_len"
            });
            Assert.Null(sysVar["error"]);
            Assert.Equal("23456", sysVar["value"]?.GetValue<string>());

            // 3. previewTable on target-private TEMPORARY TABLE returns full rows and columns!
            var preview = await host.OkAsync("debug/previewTable", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "tmp_v090",
                ["limit"] = 50
            });
            var cols = preview["columns"]!.AsArray().Select(c => c!.GetValue<string>()).ToArray();
            Assert.Equal(["id", "title"], cols);
            var rows = preview["rows"]!.AsArray();
            Assert.Equal(2, rows.Count);
            Assert.Equal("alpha", rows[0]!.AsArray()[1]?.GetValue<string>());
            Assert.Equal("beta", rows[1]!.AsArray()[1]?.GetValue<string>());

            snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "ended");
            Assert.Equal("finished", Snapshots.Outcome(snap));
        }
        finally
        {
            await server.ExecuteStatementAsync("DROP PROCEDURE IF EXISTS dbg_demo.`dbg_v090_temp`");
        }
    }

    [SandboxFact]
    public async Task Paused_procedure_streams_intermediate_select_liveResults_before_completion()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.CreateRoutineAsync("PROCEDURE", "dbg_v090_live", """
            CREATE PROCEDURE dbg_v090_live()
            BEGIN
              DECLARE v_step INT DEFAULT 1;
              SELECT 'first_batch' AS tag, v_step AS step_no;
              SET v_step = 2;
              SELECT 'second_batch' AS tag, v_step AS step_no;
            END
            """);

        try
        {
            await using var host = await PluginHost.ConnectAsync(server);
            var snap = await host.OkAsync("debug/start", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_v090_live",
                ["type"] = "PROCEDURE",
                ["breakpoints"] = new JsonArray { 5 },
                ["initial"] = "continue"
            });

            // Paused at line 5 (after first SELECT, before second SELECT)
            snap = await host.UntilAsync(snap, "paused");
            Assert.Equal(5, Snapshots.Line(snap));

            // Allow a brief moment for _target reader to finish draining the streamed result set packet.
            JsonArray? live = snap["liveResults"]?.AsArray();
            for (var i = 0; i < 15 && (live is null || live.Count == 0); i++)
            {
                await Task.Delay(50);
                snap = await host.OkAsync("debug/state", new JsonObject { ["sessionId"] = snap["sessionId"]!.GetValue<string>() });
                live = snap["liveResults"]?.AsArray();
            }
            Assert.NotNull(live);
            Assert.Single(live!);
            Assert.Equal("first_batch", live![0]!["rows"]!.AsArray()[0]!.AsArray()[0]?.GetValue<string>());

            snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "ended");
            Assert.Equal("finished", Snapshots.Outcome(snap));
            Assert.Equal(2, snap["result"]!["results"]!.AsArray().Count);
        }
        finally
        {
            await server.ExecuteStatementAsync("DROP PROCEDURE IF EXISTS dbg_demo.`dbg_v090_live`");
        }
    }

    [SandboxFact]
    public async Task Attach_mode_listens_captures_external_client_call_steps_and_auto_restores()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.CreateRoutineAsync("PROCEDURE", "dbg_v090_attach", """
            CREATE PROCEDURE dbg_v090_attach(IN p_in INT, OUT p_out INT)
            BEGIN
              DECLARE v_tmp INT DEFAULT 0;
              SET v_tmp = p_in * 3;
              SET p_out = v_tmp + 1;
            END
            """);

        try
        {
            await using var host = await PluginHost.ConnectAsync(server);
            var snap = await host.OkAsync("debug/startAttach", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_v090_attach",
                ["type"] = "PROCEDURE",
                ["breakpoints"] = new JsonArray { 5 },
                ["initial"] = "continue"
            });

            snap = await host.UntilAsync(snap, "listening");
            Assert.True(snap["isAttach"]?.GetValue<bool>());

            // Simulate a completely external application / SQL client calling the procedure!
            var externalTask = Task.Run(async () =>
            {
                await using var ext = MySqlFactory.Open(server.Endpoint(), "dbg_demo");
                await ext.OpenAsync();
                await using var cmd = new MySqlCommand("CALL dbg_v090_attach(7, @ext_out); SELECT @ext_out;", ext);
                return Convert.ToInt32(await cmd.ExecuteScalarAsync());
            });

            // Debugger intercepts the external call at breakpoint line 5!
            snap = await host.UntilAsync(snap, "paused");
            Assert.Equal(5, Snapshots.Line(snap));
            Assert.Equal("21", Snapshots.Variables(snap)["v_tmp"]);

            // Modify v_tmp = 100 in the external connection's live execution!
            snap = await host.OkAsync("debug/setVariable", new JsonObject
            {
                ["sessionId"] = snap["sessionId"]!.GetValue<string>(),
                ["name"] = "v_tmp",
                ["value"] = "100",
                ["isNull"] = false
            });

            snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "ended");
            Assert.Equal("finished", Snapshots.Outcome(snap));

            var externalResult = await externalTask;
            Assert.Equal(101, externalResult);

            // Confirm the procedure was automatically restored to its clean non-instrumented definition.
            var restored = await host.OkAsync("debug/getRoutine", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_v090_attach",
                ["type"] = "PROCEDURE"
            });
            Assert.DoesNotContain("__dbx_dbg_", restored["source"]!.GetValue<string>());
        }
        finally
        {
            await server.ExecuteStatementAsync("DROP PROCEDURE IF EXISTS dbg_demo.`dbg_v090_attach`");
        }
    }

    [SandboxFact]
    public async Task Before_insert_trigger_supports_modifying_NEW_column_at_runtime()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.ExecuteStatementAsync("DROP TRIGGER IF EXISTS dbg_demo.`trg_v090_before_ins`");
        await server.ExecuteStatementAsync("DROP TABLE IF EXISTS dbg_demo.`tbl_v090_trg`");
        await server.ExecuteStatementAsync("CREATE TABLE dbg_demo.`tbl_v090_trg` (id INT PRIMARY KEY, label VARCHAR(64)) ENGINE = InnoDB");
        await server.ExecuteStatementAsync("""
            CREATE TRIGGER dbg_demo.`trg_v090_before_ins`
            BEFORE INSERT ON dbg_demo.`tbl_v090_trg`
            FOR EACH ROW
            BEGIN
              DECLARE v_prefix VARCHAR(16) DEFAULT 'raw:';
              SET NEW.label = CONCAT(v_prefix, NEW.label);
            END
            """);

        try
        {
            await using var host = await PluginHost.ConnectAsync(server);
            var snap = await host.OkAsync("debug/start", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "trg_v090_before_ins",
                ["type"] = "TRIGGER",
                ["initial"] = "into",
                ["options"] = new JsonObject
                {
                    ["triggerSql"] = "INSERT INTO tbl_v090_trg (id, label) VALUES (1, 'orig');",
                    ["rollbackOnFinish"] = false
                }
            });

            // Line 6: SET NEW.label = CONCAT(v_prefix, NEW.label)
            snap = await host.UntilAsync(snap, "paused");
            Assert.Equal("orig", Snapshots.Variables(snap)["NEW.label"]);

            // Override NEW.label to 'patched' before SET executes!
            snap = await host.OkAsync("debug/setVariable", new JsonObject
            {
                ["sessionId"] = snap["sessionId"]!.GetValue<string>(),
                ["name"] = "NEW.label",
                ["value"] = "patched",
                ["isNull"] = false
            });

            snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "ended");
            Assert.Equal("finished", Snapshots.Outcome(snap));

            await using var verify = MySqlFactory.Open(server.Endpoint(), "dbg_demo");
            await verify.OpenAsync();
            await using var cmd = new MySqlCommand("SELECT label FROM tbl_v090_trg WHERE id = 1", verify);
            Assert.Equal("raw:patched", (await cmd.ExecuteScalarAsync())?.ToString());
        }
        finally
        {
            await server.ExecuteStatementAsync("DROP TRIGGER IF EXISTS dbg_demo.`trg_v090_before_ins`");
            await server.ExecuteStatementAsync("DROP TABLE IF EXISTS dbg_demo.`tbl_v090_trg`");
        }
    }

    [SandboxFact]
    public async Task Explain_returns_tabular_json_and_analyze_and_dropObject_removes_routine()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.CreateRoutineAsync("PROCEDURE", "dbg_v090_dropme", """
            CREATE PROCEDURE dbg_v090_dropme()
            BEGIN
              SELECT 1;
            END
            """);

        try
        {
            await using var host = await PluginHost.ConnectAsync(server);
            var plan = await host.OkAsync("debug/explain", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["sql"] = "SELECT * FROM account WHERE id = 1",
                ["analyze"] = true
            });
            Assert.True(plan["columns"]!.AsArray().Count >= 8);
            Assert.True(plan["rows"]!.AsArray().Count >= 1);
            Assert.False(string.IsNullOrWhiteSpace(plan["jsonPlan"]?.GetValue<string>()));
            Assert.False(string.IsNullOrWhiteSpace(plan["analyzeTree"]?.GetValue<string>()));

            var drop = await host.OkAsync("debug/dropObject", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_v090_dropme",
                ["type"] = "PROCEDURE"
            });
            Assert.True(drop["ok"]?.GetValue<bool>());

            // Verify dropped
            var err = await host.FailureAsync("debug/getRoutine", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_v090_dropme",
                ["type"] = "PROCEDURE"
            });
            Assert.Equal("NOT_FOUND", err.Kind);
        }
        finally
        {
            await server.ExecuteStatementAsync("DROP PROCEDURE IF EXISTS dbg_demo.`dbg_v090_dropme`");
        }
    }

    [SandboxFact]
    public async Task Script_selection_debugging_preserves_original_line_numbers()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await using var host = await PluginHost.ConnectAsync(server);
        var snap = await host.OkAsync("debug/startScript", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["script"] = "SET @sel_a = 10;\nSET @sel_b = @sel_a + 5;\nSELECT @sel_b AS total;",
            ["startLine"] = 10,
            ["initial"] = "into"
        });

        snap = await host.UntilAsync(snap, "paused");
        Assert.Equal(10, Snapshots.Line(snap));

        snap = await host.UntilAsync(await host.ContinueAsync(snap, "over"), "paused");
        Assert.Equal(11, Snapshots.Line(snap));

        snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "ended");
        Assert.Equal("finished", Snapshots.Outcome(snap));
    }
}
