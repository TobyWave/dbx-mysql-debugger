using System.Text.Json.Nodes;
using Xunit;

namespace DbxMySqlDebugger.Tests;

[Collection("Sandbox")]
public sealed class V100SandboxTests
{
    [SandboxFact]
    public async Task Logpoint_emits_interpolated_trace_logs_without_stopping_execution()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.CreateRoutineAsync("PROCEDURE", "dbg_v100_logpoint", """
            CREATE PROCEDURE dbg_v100_logpoint()
            BEGIN
              DECLARE v_i INT DEFAULT 1;
              DECLARE v_sum INT DEFAULT 0;
              WHILE v_i <= 3 DO
                SET v_sum = v_sum + v_i;
                SET v_i = v_i + 1;
              END WHILE;
              SELECT v_sum AS total;
            END
            """);

        try
        {
            await using var host = await PluginHost.ConnectAsync(server);
            // Line 7 is `SET v_i = v_i + 1;` (right after v_sum = v_sum + v_i).
            var snap = await host.OkAsync("debug/start", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_v100_logpoint",
                ["type"] = "PROCEDURE",
                ["breakpoints"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["line"] = 7,
                        ["enabled"] = true,
                        ["logMessage"] = "iter={v_i}, sum={v_sum}"
                    }
                },
                ["initial"] = "continue"
            });

            // Logpoint must NOT pause execution: session runs straight to ended!
            snap = await host.UntilAsync(snap, "ended");
            Assert.Equal("finished", Snapshots.Outcome(snap));

            var logs = snap["traceLogs"]!.AsArray();
            Assert.Equal(3, logs.Count);
            Assert.Equal("logpoint", logs[0]!["kind"]?.GetValue<string>());
            Assert.Equal("iter=1, sum=1", logs[0]!["message"]?.GetValue<string>());
            Assert.Equal("iter=2, sum=3", logs[1]!["message"]?.GetValue<string>());
            Assert.Equal("iter=3, sum=6", logs[2]!["message"]?.GetValue<string>());
        }
        finally
        {
            await server.ExecuteStatementAsync("DROP PROCEDURE IF EXISTS dbg_demo.`dbg_v100_logpoint`");
        }
    }

    [SandboxFact]
    public async Task Watchpoint_breaks_automatically_when_watched_variable_changes()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.CreateRoutineAsync("PROCEDURE", "dbg_v100_watchpoint", """
            CREATE PROCEDURE dbg_v100_watchpoint()
            BEGIN
              DECLARE v_other INT DEFAULT 0;
              DECLARE v_total INT DEFAULT 10;
              SET v_other = 1;
              SET v_total = 25;
              SET v_other = 2;
              SET v_total = 99;
              SELECT v_total;
            END
            """);

        try
        {
            await using var host = await PluginHost.ConnectAsync(server);
            var snap = await host.OkAsync("debug/start", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_v100_watchpoint",
                ["type"] = "PROCEDURE",
                ["breakpoints"] = new JsonArray(),
                ["watchpoints"] = new JsonArray { "v_total" },
                ["initial"] = "continue"
            });

            // First pause must occur right after `SET v_total = 25;` (at line 7: `SET v_other = 2;`).
            snap = await host.UntilAsync(snap, "paused");
            Assert.Equal(7, Snapshots.Line(snap));
            var hit1 = snap["pause"]!["watchpointHit"]!.AsObject();
            Assert.Equal("v_total", hit1["name"]?.GetValue<string>());
            Assert.Equal("10", hit1["oldValue"]?.GetValue<string>());
            Assert.Equal("25", hit1["newValue"]?.GetValue<string>());

            // Continuing must pause again right after `SET v_total = 99;` (at line 9: `SELECT v_total;`).
            snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "paused");
            Assert.Equal(9, Snapshots.Line(snap));
            var hit2 = snap["pause"]!["watchpointHit"]!.AsObject();
            Assert.Equal("v_total", hit2["name"]?.GetValue<string>());
            Assert.Equal("25", hit2["oldValue"]?.GetValue<string>());
            Assert.Equal("99", hit2["newValue"]?.GetValue<string>());

            snap = await host.UntilAsync(await host.ContinueAsync(snap, "continue"), "ended");
            Assert.Equal("finished", Snapshots.Outcome(snap));

            var logs = snap["traceLogs"]!.AsArray();
            Assert.True(logs.Count >= 2);
            Assert.Equal("watchpoint", logs[0]!["kind"]?.GetValue<string>());
        }
        finally
        {
            await server.ExecuteStatementAsync("DROP PROCEDURE IF EXISTS dbg_demo.`dbg_v100_watchpoint`");
        }
    }

    [SandboxFact]
    public async Task Explain_analyze_captures_session_status_profiler_metrics_and_duration()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await using var host = await PluginHost.ConnectAsync(server);
        var plan = await host.OkAsync("debug/explain", new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = "dbg_demo",
            ["sql"] = "SELECT * FROM account WHERE id >= 1 ORDER BY id",
            ["analyze"] = true
        });

        Assert.NotNull(plan["durationMs"]);
        Assert.True(plan["durationMs"]!.GetValue<double>() >= 0);
        var metrics = plan["statusMetrics"]!.AsObject();
        Assert.True(metrics.ContainsKey("Innodb_rows_read"));
        Assert.True(metrics.ContainsKey("Handler_read_key"));
        Assert.False(string.IsNullOrWhiteSpace(plan["jsonPlan"]?.GetValue<string>()));
        Assert.False(string.IsNullOrWhiteSpace(plan["analyzeTree"]?.GetValue<string>()));
    }

    [SandboxFact]
    public async Task FindReferences_returns_accurate_callers_and_callees_across_routines_and_tables()
    {
        var server = (await SandboxServer.ConnectAsync())!;
        await server.CreateRoutineAsync("PROCEDURE", "dbg_v100_leaf", """
            CREATE PROCEDURE dbg_v100_leaf()
            BEGIN
              SELECT COUNT(*) FROM account;
            END
            """);
        await server.CreateRoutineAsync("PROCEDURE", "dbg_v100_parent", """
            CREATE PROCEDURE dbg_v100_parent()
            BEGIN
              CALL dbg_v100_leaf();
            END
            """);

        try
        {
            await using var host = await PluginHost.ConnectAsync(server);

            var leafRefs = await host.OkAsync("debug/findReferences", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "dbg_v100_leaf",
                ["type"] = "PROCEDURE"
            });

            var callers = leafRefs["callers"]!.AsArray();
            Assert.Contains(callers, c => string.Equals(c!["name"]?.GetValue<string>(), "dbg_v100_parent", StringComparison.OrdinalIgnoreCase));
            var callees = leafRefs["callees"]!.AsArray();
            Assert.Contains(callees, c => string.Equals(c!["name"]?.GetValue<string>(), "account", StringComparison.OrdinalIgnoreCase)
                && string.Equals(c!["type"]?.GetValue<string>(), "TABLE", StringComparison.OrdinalIgnoreCase));

            var tblRefs = await host.OkAsync("debug/findReferences", new JsonObject
            {
                ["connectionId"] = PluginHost.ConnectionId,
                ["database"] = "dbg_demo",
                ["name"] = "account",
                ["type"] = "TABLE"
            });
            Assert.Contains(tblRefs["callers"]!.AsArray(), c => string.Equals(c!["name"]?.GetValue<string>(), "dbg_v100_leaf", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await server.ExecuteStatementAsync("DROP PROCEDURE IF EXISTS dbg_demo.`dbg_v100_parent`");
            await server.ExecuteStatementAsync("DROP PROCEDURE IF EXISTS dbg_demo.`dbg_v100_leaf`");
        }
    }
}
