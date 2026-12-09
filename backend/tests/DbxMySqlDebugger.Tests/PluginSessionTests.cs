using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using DbxMySqlDebugger;
using DbxMySqlDebugger.Connections;
using DbxMySqlDebugger.Engine;
using DbxMySqlDebugger.Logging;
using MySqlConnector;

namespace DbxMySqlDebugger.Tests;

/// <summary>
/// Debug sessions through the sidecar's own routing, the way the UI drives them: start,
/// follow the session by asking for changes, step, set breakpoints, stop. Skipped when
/// DBX_TEST_MYSQL is not set.
/// </summary>
public sealed class PluginSessionTests : SandboxTestBase
{
    /// <summary>The debug/prepare or debug/start call of a routine, with what else the call names.</summary>
    private static JsonObject Routine(string name = SessionDemo.Name, params (string Name, JsonNode? Value)[] fields)
    {
        var call = new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = SessionDemo.Schema,
            ["name"] = name,
            ["type"] = "PROCEDURE"
        };
        foreach (var (key, value) in fields) call[key] = value?.Parent is null ? value : value.DeepClone();
        return call;
    }

    private static JsonArray Lines(params int[] lines) => new(lines.Select(line => (JsonNode)line).ToArray());

    private static JsonObject Transfer(int amount) => new() { ["p_from"] = 1, ["p_to"] = 2, ["p_amount"] = amount };

    /// <summary>
    /// A routine that moves an amount inside a transaction of its own: until it commits,
    /// another connection sees none of it. Its statements are, in source order, the two of
    /// the handler, START TRANSACTION (line 9), the two UPDATEs (lines 10 and 11) and COMMIT.
    /// </summary>
    private static string Transactional(string name) => $"""
        CREATE PROCEDURE {name}(IN p_amount INT)
        BEGIN
          DECLARE EXIT HANDLER FOR SQLEXCEPTION
          BEGIN
            ROLLBACK;
            RESIGNAL;
          END;

          START TRANSACTION;
          UPDATE account SET balance = balance - p_amount WHERE id = 1;
          UPDATE account SET balance = balance + p_amount WHERE id = 2;
          COMMIT;
        END
        """;

    private Task<RoutineRecord> RecordAsync() => Server.RoutineRecordAsync("PROCEDURE", SessionDemo.Name);

    /// <summary>Runs the test with the demo routine in the sandbox, the accounts reset, and drops the routine afterwards.</summary>
    private async Task WithDemoAsync(Func<Task> test)
    {
        await Server.ExecuteAsync(SessionDemo.ResetAccounts);
        await Server.CreateRoutineAsync("PROCEDURE", SessionDemo.Name, SessionDemo.Create);
        try
        {
            await test();
        }
        finally
        {
            await Server.ExecuteStatementAsync(SessionDemo.Drop);
        }
    }

    /// <summary>
    /// The routine is the user's again, created under the settings it was created with,
    /// and nothing of the session is left on the server.
    /// </summary>
    private async Task AssertRestoredAsync(RoutineRecord before, JsonObject? session = null, string name = SessionDemo.Name)
    {
        Assert.Equal(before, await Server.RoutineRecordAsync("PROCEDURE", name));
        var engine = Server.EngineSchema;
        Assert.Equal("0", await Server.ScalarAsync($"SELECT COUNT(*) FROM {engine}.dbg_journal WHERE restored_at IS NULL"));
        Assert.Equal("0", await Server.ScalarAsync($"SELECT COUNT(*) FROM {engine}.dbg_session"));
        Assert.Equal("0", await Server.ScalarAsync($"SELECT COUNT(*) FROM {engine}.dbg_frame"));
        if (session is not null)
            Assert.Equal("0", await Server.ScalarAsync($"SELECT COUNT(*) FROM {engine}.dbg_breakpoint WHERE sid = '{session["sessionId"]!.GetValue<string>()}'"));
    }

    private Task<string?> Balance(int account) => Server.ScalarAsync($"SELECT balance FROM dbg_demo.account WHERE id = {account}");

    // ------------------------------------------------------------ before a session

    [SandboxFact]
    public async Task Prepare_gives_the_parameters_and_the_statement_lines_and_changes_nothing()
    {
        await WithDemoAsync(async () =>
        {
            var before = await RecordAsync();
            await using var host = await PluginHost.ConnectAsync(Server);

            var prepared = await host.OkAsync("debug/prepare", Routine());

            Assert.Equal(before.Definition, prepared["source"]!.GetValue<string>());
            Assert.Equal(before.SqlMode, prepared["sqlMode"]!.GetValue<string>());
            Assert.Null(prepared["issue"]);
            var unit = prepared["unit"]!.AsObject();
            Assert.Equal(SessionDemo.Lines,
                unit["statements"]!.AsArray().Select(statement => statement!["line"]!.GetValue<int>()));
            Assert.Equal(new[] { "p_from", "p_to", "p_amount", "p_moved" },
                unit["parameters"]!.AsArray().Select(parameter => parameter!["name"]!.GetValue<string>()));
            Assert.Equal(new[] { "in", "in", "in", "out" },
                unit["parameters"]!.AsArray().Select(parameter => parameter!["direction"]!.GetValue<string>()));
            Assert.Equal(before, await RecordAsync());
        });
    }

    [SandboxFact]
    public async Task A_routine_that_cannot_be_instrumented_can_still_be_read_and_is_refused_with_a_reason()
    {
        const string name = "dbg_reserved_demo";
        var create = $"""
            CREATE PROCEDURE {name}()
            BEGIN
              DECLARE __dbx_dbg_total INT DEFAULT 0;
              SET __dbx_dbg_total = 1;
              SELECT __dbx_dbg_total;
            END
            """;
        await Server.CreateRoutineAsync("PROCEDURE", name, create);
        try
        {
            var before = await Server.RoutineRecordAsync("PROCEDURE", name);
            await using var host = await PluginHost.ConnectAsync(Server);

            var prepared = await host.OkAsync("debug/prepare", Routine(name));
            Assert.Null(prepared["unit"]);
            Assert.Contains("reserved name __dbx_dbg_total", prepared["issue"]!["message"]!.GetValue<string>());
            Assert.Contains("DECLARE __dbx_dbg_total", prepared["source"]!.GetValue<string>());

            var refused = await host.FailureAsync("debug/start", Routine(name));
            Assert.Equal(ErrorKinds.UnsupportedRoutine, refused.Kind);
            Assert.Contains("reserved name __dbx_dbg_total", refused.Detail);
            // Nothing was replaced and no session was left behind.
            Assert.Equal(before, await Server.RoutineRecordAsync("PROCEDURE", name));
            // Nothing was replaced and no session was left behind: asked quietly, there is none.
            Assert.True(Snapshots.IsNull(await host.CallAsync("debug/state", new JsonObject { ["connectionId"] = PluginHost.ConnectionId })));
        }
        finally
        {
            await Server.ExecuteStatementAsync($"DROP PROCEDURE IF EXISTS {SessionDemo.Schema}.`{name}`");
        }
    }

    // ------------------------------------------------------------ a session from start to end

    [SandboxFact]
    public async Task A_session_is_followed_from_its_start_to_its_end()
    {
        await WithDemoAsync(async () =>
        {
            var before = await RecordAsync();
            await using var host = await PluginHost.ConnectAsync(Server);

            // The answer comes before anything ran on the server.
            var start = await host.StartAsync(arguments: Transfer(30), breakpoints: Lines(10));
            Assert.Equal("starting", Snapshots.Status(start));
            Assert.Equal(0, Snapshots.Seq(start));
            var unit = start["units"]!.AsArray().Single()!.AsObject();
            Assert.Equal(1, unit["id"]!.GetValue<int>());
            Assert.Equal(SessionDemo.Lines,
                unit["statements"]!.AsArray().Select(statement => statement!["line"]!.GetValue<int>()));
            Assert.Equal(new[] { 10 }, Snapshots.BreakpointLines(start));

            var paused = await host.UntilAsync(start, "paused");
            Assert.True(Snapshots.Seq(paused) > Snapshots.Seq(start));
            // A change carries everything that is shown, except the units, which never change.
            Assert.True(Snapshots.IsNull(paused["units"]));
            var top = Snapshots.Top(paused);
            Assert.Equal((1, 4, 10, 1), (
                top["unit"]!.GetValue<int>(), top["statementId"]!.GetValue<int>(),
                top["line"]!.GetValue<int>(), top["depth"]!.GetValue<int>()));
            Assert.Equal(SessionDemo.Name, top["name"]!.GetValue<string>());
            Assert.Equal("PROCEDURE", top["type"]!.GetValue<string>());
            Assert.False(top["isError"]!.GetValue<bool>());
            Assert.Equal(
                new Dictionary<string, string?>
                {
                    ["p_from"] = "1", ["p_to"] = "2", ["p_amount"] = "30", ["p_moved"] = null,
                    ["v_from_balance"] = "100", ["v_to_balance"] = "251"
                },
                Snapshots.Variables(paused));

            // The state call is what a workbench that was not following the session needs
            // to show it: the same moment, with the units.
            var state = await host.StateAsync(paused);
            Assert.Equal((Snapshots.Seq(paused), "paused"), (Snapshots.Seq(state), Snapshots.Status(state)));
            Assert.False(Snapshots.IsNull(state["units"]));
            // On the server the routine is its instrumented form now. What is told of it
            // is still the user's routine, whose lines the statements are on, so that a
            // workbench opened meanwhile shows what the user wrote and not the hooks.
            Assert.Contains("__dbx_dbg_", (await RecordAsync()).Definition);
            var unitShown = state["units"]![0]!.AsObject();
            Assert.Equal(before.Definition, unitShown["source"]!.GetValue<string>());
            Assert.Equal(SessionDemo.Lines,
                unitShown["statements"]!.AsArray().Select(statement => statement!["line"]!.GetValue<int>()));
            var prepared = await host.OkAsync("debug/prepare", Routine());
            Assert.Equal(before.Definition, prepared["source"]!.GetValue<string>());
            Assert.False(Snapshots.IsNull(prepared["unit"]));
            Assert.True(Snapshots.IsNull(prepared["issue"]));
            // The statement it stopped at has not run: nothing of it is visible from another connection.
            Assert.Equal("100.00", await Balance(1));

            var resumed = await host.ContinueAsync(paused);
            Assert.True(Snapshots.Seq(resumed) > Snapshots.Seq(paused));
            var end = await host.UntilAsync(resumed, "ended");
            Assert.Equal("finished", Snapshots.Outcome(end));
            Assert.True(Snapshots.IsNull(end["pause"]));
            Assert.Equal(new (string Name, string? Value)[] { ("p_moved", "30") }, Snapshots.Outputs(end));
            Assert.Empty(end["result"]!["results"]!.AsArray());

            Assert.Equal("70.00", await Balance(1));
            Assert.Equal("280.50", await Balance(2));
            // By the time the end is told, the server is back to how it was.
            await AssertRestoredAsync(before, start);

            // How it ended stays readable; there is nothing to resume any more.
            Assert.Equal(Snapshots.Seq(end), Snapshots.Seq(await host.StateAsync(end)));
            var late = await host.FailureAsync("debug/continue", Session(start));
            Assert.Equal(ErrorKinds.NotPaused, late.Kind);
        });
    }

    [SandboxFact]
    public async Task A_session_leaves_the_recorded_sql_mode_and_charset_as_they_were()
    {
        // The routine is created under other settings than a connection's defaults. The
        // instrumented routine, and the original when it is put back, have to be created
        // under these, or the server records others and the routine means something else.
        await Server.ExecuteAsync(SessionDemo.ResetAccounts);
        await using (var connection = await Server.OpenAsync())
        {
            await using var mode = new MySqlCommand("SET SESSION sql_mode = 'PIPES_AS_CONCAT,ANSI_QUOTES,STRICT_TRANS_TABLES'", connection);
            await mode.ExecuteNonQueryAsync();
            await using var names = new MySqlCommand("SET NAMES latin1 COLLATE latin1_swedish_ci", connection);
            await names.ExecuteNonQueryAsync();
            await connection.ChangeDatabaseAsync(SessionDemo.Schema);
            await using var create = new MySqlCommand(SessionDemo.Create, connection);
            await create.ExecuteNonQueryAsync();
        }
        try
        {
            var before = await RecordAsync();
            Assert.Contains("PIPES_AS_CONCAT", before.SqlMode);
            Assert.Equal(("latin1", "latin1_swedish_ci"), (before.CharacterSet, before.Collation));

            await using var host = await PluginHost.ConnectAsync(Server);
            var start = await host.StartAsync(arguments: Transfer(30), breakpoints: Lines(10));
            var paused = await host.UntilAsync(start, "paused");
            Assert.Equal(10, Snapshots.Line(paused));
            var end = await host.UntilAsync(await host.ContinueAsync(paused), "ended");

            Assert.Equal("finished", Snapshots.Outcome(end));
            await AssertRestoredAsync(before, start);
            Assert.Equal("70.00", await Balance(1));
        }
        finally
        {
            await Server.ExecuteStatementAsync(SessionDemo.Drop);
        }
    }

    [SandboxFact]
    public async Task Steps_and_run_to_a_line_are_given_as_lines()
    {
        await WithDemoAsync(async () =>
        {
            await using var host = await PluginHost.ConnectAsync(Server);

            // An amount the first account cannot cover: the IF branch is taken. Stepping
            // over and stepping into both go to the next statement of the routine.
            var snapshot = await host.UntilAsync(await host.StartAsync(arguments: Transfer(500), initial: "into"), "paused");
            var visited = new List<int> { Snapshots.Line(snapshot) };
            foreach (var step in new[] { "over", "into", "into", "into" })
            {
                snapshot = await host.UntilAsync(await host.ContinueAsync(snapshot, step), "paused", "ended");
                if (Snapshots.Status(snapshot) == "ended") break;
                visited.Add(Snapshots.Line(snapshot));
            }
            Assert.Equal(new[] { 5, 6, 7, 8 }, visited);
            Assert.Equal("finished", Snapshots.Outcome(snapshot));
            Assert.Equal(new (string Name, string? Value)[] { ("p_moved", "0") }, Snapshots.Outputs(snapshot));
            Assert.Equal("100.00", await Balance(1));

            // Running to a line passes everything before it. Stepping out of the routine
            // the user started lets it run to its end.
            snapshot = await host.UntilAsync(await host.StartAsync(arguments: Transfer(30), breakpoints: Lines(5)), "paused");
            Assert.Equal(5, Snapshots.Line(snapshot));
            var toLine = await host.OkAsync("debug/continue",
                Session(snapshot, "step", "runTo", "line", 11));
            snapshot = await host.UntilAsync(toLine, "paused");
            Assert.Equal(11, Snapshots.Line(snapshot));
            snapshot = await host.UntilAsync(await host.ContinueAsync(snapshot, "out"), "ended");
            Assert.Equal("finished", Snapshots.Outcome(snapshot));
            Assert.Equal(new (string Name, string? Value)[] { ("p_moved", "30") }, Snapshots.Outputs(snapshot));
            Assert.Equal("280.50", await Balance(2));
        });
    }

    // ------------------------------------------------------------ stopping

    [SandboxFact]
    public async Task Stop_ends_the_routine_and_rolls_back_what_it_had_not_committed()
    {
        const string name = "dbg_transaction_demo";
        await Server.ExecuteAsync(SessionDemo.ResetAccounts);
        await Server.CreateRoutineAsync("PROCEDURE", name, Transactional(name));
        try
        {
            var before = await Server.RoutineRecordAsync("PROCEDURE", name);
            await using var host = await PluginHost.ConnectAsync(Server);

            // Stopped before the second UPDATE: the first ran on the debugged connection only.
            var start = await host.OkAsync("debug/start", Routine(name, ("parameters", new JsonObject { ["p_amount"] = 30 }), ("breakpoints", Lines(11))));
            var paused = await host.UntilAsync(start, "paused");
            Assert.Equal(11, Snapshots.Line(paused));
            Assert.Equal("100.00", await Balance(1));

            var end = await host.StopAsync(paused);
            Assert.Equal(("ended", "stopped"), (Snapshots.Status(end), Snapshots.Outcome(end)));
            // Nothing of the routine ran after the stop, and its transaction was rolled back.
            Assert.Equal("100.00", await Balance(1));
            Assert.Equal("250.50", await Balance(2));
            await AssertRestoredAsync(before, start, name);

            // The same routine, not stopped, does what it says.
            start = await host.OkAsync("debug/start", Routine(name, ("parameters", new JsonObject { ["p_amount"] = 30 })));
            var finished = await host.UntilAsync(start, "ended");
            Assert.Equal("finished", Snapshots.Outcome(finished));
            Assert.Equal("70.00", await Balance(1));
            Assert.Equal("280.50", await Balance(2));
        }
        finally
        {
            await Server.ExecuteStatementAsync($"DROP PROCEDURE IF EXISTS {SessionDemo.Schema}.`{name}`");
        }
    }

    [SandboxFact]
    public async Task Stop_leaves_what_the_routine_had_already_committed()
    {
        // Without a transaction of its own the routine commits every statement as it
        // goes, which is what the server does by default. Stopping is an end, not an undo:
        // what ran stays, and nothing runs after it.
        await WithDemoAsync(async () =>
        {
            var before = await RecordAsync();
            await using var host = await PluginHost.ConnectAsync(Server);
            var start = await host.StartAsync(arguments: Transfer(30), breakpoints: Lines(11));
            var paused = await host.UntilAsync(start, "paused");
            Assert.Equal(11, Snapshots.Line(paused));
            Assert.Equal("70.00", await Balance(1));

            var end = await host.StopAsync(paused);
            Assert.Equal(("ended", "stopped"), (Snapshots.Status(end), Snapshots.Outcome(end)));
            // The stop was not the user's: the reason is a word the UI says in its own language.
            Assert.True(Snapshots.IsNull(end["result"]!["reason"]));
            Assert.Null(Snapshots.Text(end["result"]!["message"]));
            Assert.Equal("70.00", await Balance(1));
            Assert.Equal("250.50", await Balance(2));
            await AssertRestoredAsync(before, start);

            // Stopping what is over changes nothing.
            Assert.Equal(Snapshots.Seq(end), Snapshots.Seq(await host.StopAsync(end)));
        });
    }

    [SandboxFact]
    public async Task A_routine_that_waits_at_its_stop_longer_than_the_pause_allows_runs_on_and_ends_the_session()
    {
        // A routine does not wait for the debugger for ever: once its pause has run out it
        // runs on by itself, so that no routine stays stopped with nobody at the debugger.
        await WithDemoAsync(async () =>
        {
            var before = await RecordAsync();
            var unit = UnitFactory.Create(1, "PROCEDURE", SessionDemo.Schema, SessionDemo.Name, SessionDemo.Create, Server.EngineSchema);
            await using var session = DebugSession.Open(Server.Endpoint(parkTimeoutSecs: 2), Log.Open());
            session.AddUnit(unit);
            session.SetBreakpoint(1, unit.Statements[4].Id);
            session.SetParameter("p_from", 1);
            session.SetParameter("p_to", 2);
            session.SetParameter("p_amount", 30);

            var pause = await session.StartAsync(unit, StepRequest.Continue, CancellationToken.None);
            Assert.Equal(4, pause!.Top.StatementId);

            // Nobody answers. The session ends by itself, and says why the routine ran to its end:
            // it does not wait for the user to ask for the next thing, and the routine is not
            // left replaced until then.
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);
            Assert.True(session.Result!.Finished, $"The session ended as {session.Result.Outcome}: {session.Result.Message}");
            Assert.Equal(SessionReasons.PauseTimeout, session.Result.Reason);
            Assert.Contains("2 seconds", session.Result.Message);
            Assert.Equal(30L, Convert.ToInt64(session.Result.Outputs.Single(output => output.Name == "p_moved").Value));
            Assert.Equal("70.00", await Balance(1));
            Assert.Equal(before, await RecordAsync());
            Assert.Equal("0", await Server.ScalarAsync($"SELECT COUNT(*) FROM {Server.EngineSchema}.dbg_journal WHERE restored_at IS NULL"));
            Assert.Equal("0", await Server.ScalarAsync($"SELECT COUNT(*) FROM {Server.EngineSchema}.dbg_session"));
        });
    }

    [SandboxFact]
    public async Task A_connection_has_one_session_at_a_time()
    {
        await WithDemoAsync(async () =>
        {
            await using var host = await PluginHost.ConnectAsync(Server);
            var first = await host.UntilAsync(await host.StartAsync(arguments: Transfer(30), breakpoints: Lines(10)), "paused");

            var refused = await host.FailureAsync("debug/start", PluginHost.StartCall(arguments: Transfer(30)));
            Assert.Equal(ErrorKinds.SessionActive, refused.Kind);

            await host.StopAsync(first);
            var second = await host.UntilAsync(await host.StartAsync(arguments: Transfer(30), breakpoints: Lines(10)), "paused");
            Assert.NotEqual(Snapshots.SessionId(first), Snapshots.SessionId(second));
            Assert.Equal(10, Snapshots.Line(second));
            await host.StopAsync(second);
        });
    }

    [SandboxFact]
    public async Task Closing_the_connection_ends_its_session()
    {
        await WithDemoAsync(async () =>
        {
            var before = await RecordAsync();
            await using var host = await PluginHost.ConnectAsync(Server);
            var start = await host.StartAsync(arguments: Transfer(30), breakpoints: Lines(10));
            await host.UntilAsync(start, "paused");

            // The host closes the connection. The routine is put back before the host is told.
            var closed = await host.OkAsync("connection/disconnect", Server.Lifecycle(PluginHost.ConnectionId));
            Assert.True(closed["success"]!.GetValue<bool>());

            var end = await host.OkAsync("debug/state", new JsonObject { ["connectionId"] = PluginHost.ConnectionId });
            Assert.Equal(("ended", "stopped"), (Snapshots.Status(end), Snapshots.Outcome(end)));
            Assert.Equal(SessionReasons.ConnectionClosed, end["result"]!["reason"]!.GetValue<string>());
            Assert.Contains("connection was closed", Snapshots.Text(end["result"]!["message"]));
            Assert.Equal("100.00", await Balance(1));
            await AssertRestoredAsync(before, start);
            var gone = await host.FailureAsync("debug/serverInfo", new JsonObject { ["connectionId"] = PluginHost.ConnectionId });
            Assert.Equal(ErrorKinds.ConnectionInactive, gone.Kind);
        });
    }

    [SandboxFact]
    public async Task A_session_the_workbench_stops_asking_about_is_ended()
    {
        var lease = Plugin.SessionLease;
        Plugin.SessionLease = TimeSpan.FromSeconds(1);
        try
        {
            await WithDemoAsync(async () =>
            {
                var before = await RecordAsync();
                await using var host = await PluginHost.ConnectAsync(Server);
                var start = await host.StartAsync(arguments: Transfer(30), breakpoints: Lines(10));
                await host.UntilAsync(start, "paused");

                // Nobody asks from here on, as when the workbench was closed.
                await Task.Delay(TimeSpan.FromSeconds(4));

                var end = await host.StateAsync(start);
                Assert.Equal(("ended", "stopped"), (Snapshots.Status(end), Snapshots.Outcome(end)));
                Assert.Equal(SessionReasons.WorkbenchGone, end["result"]!["reason"]!.GetValue<string>());
                Assert.Equal("100.00", await Balance(1));
                await AssertRestoredAsync(before, start);
            });
        }
        finally
        {
            Plugin.SessionLease = lease;
        }
    }

    // ------------------------------------------------------------ breakpoints and arguments

    [SandboxFact]
    public async Task Breakpoints_set_while_the_routine_is_stopped_apply_when_it_goes_on()
    {
        await WithDemoAsync(async () =>
        {
            await using var host = await PluginHost.ConnectAsync(Server);

            // An amount that takes the IF branch: the statements on lines 5, 6 and 8 run.
            var paused = await host.UntilAsync(await host.StartAsync(arguments: Transfer(500), breakpoints: Lines(6)), "paused");
            Assert.Equal(6, Snapshots.Line(paused));

            // The lines sent replace what was set: the breakpoint on line 6 is gone.
            var changed = await host.OkAsync("debug/setBreakpoints", Session(paused, "breakpoints", Lines(8)));
            Assert.Equal(new[] { 8 }, Snapshots.BreakpointLines(changed));
            paused = await host.UntilAsync(await host.ContinueAsync(paused), "paused");
            Assert.Equal(8, Snapshots.Line(paused));
            var end = await host.UntilAsync(await host.ContinueAsync(paused), "ended");
            Assert.Equal("finished", Snapshots.Outcome(end));

            // Disabled breakpoints are kept but do not stop the routine.
            paused = await host.UntilAsync(await host.StartAsync(arguments: Transfer(500), breakpoints: Lines(6)), "paused");
            await host.OkAsync("debug/setBreakpoints", Session(paused, "breakpoints", Lines(8)));
            var disabled = await host.OkAsync("debug/enableBreakpoints", Session(paused, "enabled", false));
            Assert.Equal(new[] { 8 }, Snapshots.BreakpointLines(disabled));
            end = await host.UntilAsync(await host.ContinueAsync(paused), "ended");
            Assert.Equal("finished", Snapshots.Outcome(end));
        });
    }

    [SandboxFact]
    public async Task Arguments_are_checked_before_they_reach_the_server()
    {
        await WithDemoAsync(async () =>
        {
            await using var host = await PluginHost.ConnectAsync(Server);

            var refused = await host.FailureAsync("debug/start", PluginHost.StartCall(arguments: new JsonObject { ["p_from"] = "abc" }));
            Assert.Equal(ErrorKinds.InvalidInput, refused.Kind);
            Assert.Contains("p_from", refused.Detail);
            refused = await host.FailureAsync("debug/start", PluginHost.StartCall(arguments: new JsonObject { ["p_from"] = "1.5" }));
            Assert.Equal(ErrorKinds.InvalidInput, refused.Kind);
            refused = await host.FailureAsync("debug/start", PluginHost.StartCall(arguments: new JsonObject { ["nosuch"] = 1 }));
            Assert.Equal(ErrorKinds.InvalidInput, refused.Kind);
            Assert.Contains("nosuch", refused.Detail);

            // Text and numbers are both taken.
            var end = await host.UntilAsync(
                await host.StartAsync(arguments: new JsonObject { ["p_from"] = "1", ["p_to"] = 2, ["p_amount"] = 30 }), "ended");
            Assert.Equal("finished", Snapshots.Outcome(end));
            Assert.Equal(new (string Name, string? Value)[] { ("p_moved", "30") }, Snapshots.Outputs(end));
            Assert.Equal("70.00", await Balance(1));
        });
    }

    [SandboxFact]
    public async Task An_error_the_routine_raises_stops_it_and_letting_it_go_ends_the_session_with_it()
    {
        await WithDemoAsync(async () =>
        {
            var before = await RecordAsync();
            await using var host = await PluginHost.ConnectAsync(Server);

            // An amount that is NULL makes the first UPDATE fail on the NOT NULL column.
            var start = await host.StartAsync(arguments: new JsonObject { ["p_from"] = 1, ["p_to"] = 2 });
            var paused = await host.UntilAsync(start, "paused");
            var top = Snapshots.Top(paused);
            Assert.Equal((10, true, 1048, "23000"), (
                Snapshots.Line(paused), top["isError"]!.GetValue<bool>(),
                top["errorCode"]!.GetValue<int>(), top["sqlState"]!.GetValue<string>()));
            Assert.Contains("cannot be null", top["message"]!.GetValue<string>());
            Assert.Null(Snapshots.Variables(paused)["p_amount"]);

            // The statement that failed did not run; let go, the error ends the routine.
            var end = await host.UntilAsync(await host.ContinueAsync(paused), "ended");
            Assert.Equal(("failed", 1048, "23000"), (
                Snapshots.Outcome(end), end["result"]!["errorCode"]!.GetValue<int>(), end["result"]!["sqlState"]!.GetValue<string>()));
            Assert.Null(end["result"]!["errorKind"]!);
            Assert.Contains("cannot be null", end["result"]!["message"]!.GetValue<string>());
            Assert.Equal("100.00", await Balance(1));
            await AssertRestoredAsync(before, start);
        });
    }

    [SandboxFact]
    public async Task Waiting_for_a_change_waits_when_nothing_changed_and_returns_at_once_otherwise()
    {
        await WithDemoAsync(async () =>
        {
            await using var host = await PluginHost.ConnectAsync(Server);
            var paused = await host.UntilAsync(await host.StartAsync(arguments: Transfer(30), breakpoints: Lines(10)), "paused");
            var call = Session(paused, "after", paused["seq"]!.DeepClone(), "waitMs", 400);

            var clock = Stopwatch.StartNew();
            var same = await host.OkAsync("debug/waitEvent", call);
            Assert.Equal(Snapshots.Seq(paused), Snapshots.Seq(same));
            Assert.Equal("paused", Snapshots.Status(same));
            Assert.True(clock.ElapsedMilliseconds >= 300, $"The call came back after {clock.ElapsedMilliseconds} ms");

            // What changed after a number older than the caller's is told at once.
            call["after"] = Snapshots.Seq(paused) - 1;
            clock.Restart();
            var older = await host.OkAsync("debug/waitEvent", call);
            Assert.Equal(Snapshots.Seq(paused), Snapshots.Seq(older));
            Assert.True(clock.ElapsedMilliseconds < 2000, $"The call took {clock.ElapsedMilliseconds} ms");

            // A session there is none of is an error, which tells the UI to drop what it holds.
            call["sessionId"] = "no-such-session";
            var missing = await host.FailureAsync("debug/waitEvent", call);
            Assert.Equal(ErrorKinds.SessionNotFound, missing.Kind);
            await host.StopAsync(paused);
        });
    }

    // ------------------------------------------------------------ the engine

    private Task<string?> EngineVersionAsync() => Server.ScalarAsync($"SELECT version FROM {Server.EngineSchema}.dbg_version");

    [SandboxFact]
    public async Task A_server_without_the_engine_gets_it_before_the_routine_runs()
    {
        await WithDemoAsync(async () =>
        {
            var before = await RecordAsync();
            await Server.ExecuteAsync($"DROP DATABASE IF EXISTS {Server.EngineSchema}");
            try
            {
                await using var host = await PluginHost.ConnectAsync(Server);
                var start = await host.StartAsync(arguments: Transfer(30), breakpoints: Lines(10));
                var paused = await host.UntilAsync(start, "paused");
                Assert.Equal(10, Snapshots.Line(paused));
                var end = await host.UntilAsync(await host.ContinueAsync(paused), "ended");
                Assert.Equal("finished", Snapshots.Outcome(end));
                Assert.Equal("70.00", await Balance(1));

                var status = await host.OkAsync("debug/engineStatus", new JsonObject { ["connectionId"] = PluginHost.ConnectionId });
                Assert.Equal((true, true, EngineInfo.LatestVersion), (
                    status["installed"]!.GetValue<bool>(), status["upToDate"]!.GetValue<bool>(), status["version"]!.GetValue<string>()));
                await AssertRestoredAsync(before, start);
            }
            finally
            {
                await Server.EnsureEngineAsync();
            }
        });
    }

    [SandboxFact]
    public async Task An_older_engine_is_replaced_once_no_session_runs_on_the_server()
    {
        await WithDemoAsync(async () =>
        {
            await using var host = await PluginHost.ConnectAsync(Server);
            await host.CallAsync("connection/connect", Server.Lifecycle("test-2"));
            var first = await host.UntilAsync(await host.StartAsync(arguments: Transfer(30), breakpoints: Lines(10)), "paused");
            // An older engine is on the server from here on, as another session would find it.
            await Server.ExecuteAsync($"UPDATE {Server.EngineSchema}.dbg_version SET version = '0.0.1'");

            // While a session runs on this server, the hooks it may be about to call are left alone.
            var second = await host.UntilAsync(await host.OkAsync("debug/start", Routine("insert_then_rollback", ("connectionId", "test-2"))), "ended");
            Assert.Equal("finished", Snapshots.Outcome(second));
            Assert.Equal("0.0.1", await EngineVersionAsync());

            // With no session left, the next one brings the engine up to date before it runs.
            await host.StopAsync(first);
            var third = await host.UntilAsync(await host.StartAsync(arguments: Transfer(30)), "ended");
            Assert.Equal("finished", Snapshots.Outcome(third));
            Assert.Equal(EngineInfo.LatestVersion, await EngineVersionAsync());
        });
    }

    /// <summary>
    /// Runs the test connected as an account of its own, which has every privilege on
    /// the demo schema and what <paramref name="grants"/> adds. The account is dropped
    /// afterwards.
    /// </summary>
    private async Task WithAccountAsync(string grants, Func<PluginHost, Task> test)
    {
        const string user = "dbg_limited";
        await Server.ExecuteAsync(
            $"DROP USER IF EXISTS '{user}'@'%';\nCREATE USER '{user}'@'%' IDENTIFIED WITH mysql_native_password BY 'sandbox';\nGRANT ALL ON {SessionDemo.Schema}.* TO '{user}'@'%';\n{grants}");
        try
        {
            await using var host = await PluginHost.ConnectAsync(Server, Server.Lifecycle(PluginHost.ConnectionId, user, "sandbox"));
            await test(host);
        }
        finally
        {
            await Server.ExecuteAsync($"DROP USER IF EXISTS '{user}'@'%'");
        }
    }

    /// <summary>What lets an account other than a routine's definer read the routine; it is not the same on both servers.</summary>
    private string ReadRoutinesGrant => Server.IsVersion8
        ? "GRANT SHOW_ROUTINE ON *.* TO 'dbg_limited'@'%'"
        : "GRANT SELECT ON mysql.proc TO 'dbg_limited'@'%'";

    [SandboxFact]
    public async Task An_account_that_may_not_create_the_engine_cannot_debug()
    {
        try
        {
            await WithDemoAsync(() => WithAccountAsync(ReadRoutinesGrant, async host =>
            {
                var before = await RecordAsync();
                await Server.ExecuteAsync($"DROP DATABASE IF EXISTS {Server.EngineSchema}");

                var end = await host.UntilAsync(await host.StartAsync(arguments: Transfer(30), breakpoints: Lines(10)), "ended");

                // The server's refusal is what is shown, with what it is about: the engine
                // this account may not create. The routine was never replaced.
                Assert.Equal("notStarted", Snapshots.Outcome(end));
                var result = end["result"]!.AsObject();
                Assert.Equal(ErrorKinds.EngineMissing, result["errorKind"]!.GetValue<string>());
                Assert.Contains("could not be installed", result["message"]!.GetValue<string>());
                Assert.Contains(Server.EngineSchema, result["message"]!.GetValue<string>());
                Assert.Contains("Access denied", result["message"]!.GetValue<string>());
                Assert.Equal(before, await RecordAsync());
                Assert.Equal("100.00", await Balance(1));
            }));
        }
        finally
        {
            await Server.EnsureEngineAsync();
        }
    }

    [SandboxFact]
    public async Task An_account_that_may_not_read_a_routine_is_told_so_instead_of_being_shown_a_parse_error()
    {
        // Every privilege on the schema is not enough to read its routines: the server
        // lists them, and answers SHOW CREATE with a definition that is NULL.
        await WithDemoAsync(() => WithAccountAsync("", async host =>
        {
            var objects = await host.OkAsync("debug/listObjects", new JsonObject { ["connectionId"] = PluginHost.ConnectionId });
            Assert.Contains(objects["routines"]![SessionDemo.Schema]!.AsArray(),
                routine => routine!["name"]!.GetValue<string>() == SessionDemo.Name);

            var hidden = await host.FailureAsync("debug/prepare", Routine());
            Assert.Equal(ErrorKinds.RoutineHidden, hidden.Kind);
            Assert.Contains("does not show the definition", hidden.Detail);
            Assert.Contains(SessionDemo.Name, hidden.Detail);

            hidden = await host.FailureAsync("debug/start", PluginHost.StartCall(arguments: Transfer(30)));
            Assert.Equal(ErrorKinds.RoutineHidden, hidden.Kind);
            Assert.Equal("0", await Server.ScalarAsync($"SELECT COUNT(*) FROM {Server.EngineSchema}.dbg_journal WHERE restored_at IS NULL"));
        }));
    }

    [SandboxFact]
    public async Task A_routine_that_another_session_debugs_is_not_started_again()
    {
        await WithDemoAsync(async () =>
        {
            await using var host = await PluginHost.ConnectAsync(Server);
            await host.CallAsync("connection/connect", Server.Lifecycle("test-2"));
            var first = await host.UntilAsync(await host.StartAsync(arguments: Transfer(30), breakpoints: Lines(10)), "paused");

            // On the server the routine is its instrumented form now, which is not a routine of the user's.
            var refused = await host.FailureAsync("debug/start", Routine(SessionDemo.Name, ("connectionId", "test-2")));
            Assert.Equal(ErrorKinds.SessionActive, refused.Kind);
            Assert.Contains("being debugged in another session", refused.Detail);

            await host.StopAsync(first);
            var again = await host.UntilAsync(await host.StartAsync(arguments: Transfer(30)), "ended");
            Assert.Equal("finished", Snapshots.Outcome(again));
        });
    }

    /// <summary>The parameters of a session call, followed by what else the call names: a name and its value, alternating.</summary>
    private static JsonObject Session(JsonObject snapshot, params JsonNode?[] nameAndValue)
    {
        var call = new JsonObject { ["sessionId"] = snapshot["sessionId"]!.DeepClone() };
        for (var index = 0; index < nameAndValue.Length; index += 2)
        {
            var value = nameAndValue[index + 1];
            // A node that belongs to another object cannot be attached to a second one.
            call[(string)nameAndValue[index]!] = value?.Parent is null ? value : value.DeepClone();
        }
        return call;
    }
}
