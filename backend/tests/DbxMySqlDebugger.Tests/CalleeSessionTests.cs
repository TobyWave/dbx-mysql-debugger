using System.Text.Json.Nodes;
using DbxMySqlDebugger.Connections;
using Xunit;

namespace DbxMySqlDebugger.Tests;

/// <summary>
/// A session covers the procedures the started routine calls: stepping into a call stops
/// inside the called procedure. A stored function the routine uses runs to its end: the
/// engine cannot stop inside one. All through the sidecar's own routing, the way the UI
/// drives it. Skipped when DBX_TEST_MYSQL is not set.
/// </summary>
public sealed class CalleeSessionTests : SandboxTestBase
{
    private const string Schema = "dbg_demo";
    private const string Caller = "dbg_callee_caller";
    private const string Inner = "dbg_callee_inner";
    private const string Function = "dbg_callee_fn";
    private const string Bad = "dbg_callee_bad";
    private const string CallerOfBad = "dbg_callee_caller_bad";
    private const string Missing = "dbg_callee_missing";
    private const string CallerOfMissing = "dbg_callee_caller_missing";
    private const string LabeledHandler = "dbg_callee_labeled_handler";
    private const string CallerOfLabeled = "dbg_callee_caller_labeled";
    private const string LabeledBody = "dbg_callee_labeled_body";
    private const string Recursive = "dbg_callee_recursive";
    private const string Leftover = "dbg_callee_leftover";
    private const string View = "dbg_callee_balances";

    /// <summary>Doubles its argument. Its statements are at lines 4 and 5.</summary>
    private static string InnerCreate => $"""
        CREATE PROCEDURE {Inner}(IN p INT, OUT p_double INT)
        BEGIN
          DECLARE v INT;
          SET v = p * 2;
          SET p_double = v;
        END
        """;

    /// <summary>One more than its argument. Its statements are at lines 6 and 7.</summary>
    private static string FunctionCreate => $"""
        CREATE FUNCTION {Function}(p INT) RETURNS INT
          DETERMINISTIC
          NO SQL
        BEGIN
          DECLARE v INT;
          SET v = p + 1;
          RETURN v;
        END
        """;

    /// <summary>Runs the other two. Its statements are at lines 4, 5 (the call) and 6 (the function).</summary>
    private static string CallerCreate => $"""
        CREATE PROCEDURE {Caller}(IN p INT, OUT p_out INT)
        BEGIN
          DECLARE v INT;
          SET v = p + 1;
          CALL {Inner}(v, p_out);
          SET p_out = {Function}(p_out);
        END
        """;

    /// <summary>Uses a name the instrumentation keeps for itself, so it cannot be instrumented. Its statements are at lines 4 and 5.</summary>
    private static string BadCreate => $"""
        CREATE PROCEDURE {Bad}(OUT p_out INT)
        BEGIN
          DECLARE __dbx_dbg_total INT DEFAULT 0;
          SET p_out = 1;
          SET __dbx_dbg_total = p_out;
        END
        """;

    /// <summary>Calls the routine that cannot be instrumented. Its statements are at lines 3 and 4.</summary>
    private static string CallerOfBadCreate => $"""
        CREATE PROCEDURE {CallerOfBad}(OUT p_out INT)
        BEGIN
          CALL {Bad}(p_out);
          SET p_out = p_out + 1;
        END
        """;

    /// <summary>Calls a procedure that is not on the server, when its argument is positive. Its statements are at lines 3 and 5.</summary>
    private static string CallerOfMissingCreate => $"""
        CREATE PROCEDURE {CallerOfMissing}(IN p INT, OUT p_out INT)
        BEGIN
          SET p_out = p;
          IF p > 0 THEN
            CALL {Missing}(p_out);
          END IF;
        END
        """;

    /// <summary>
    /// Handles NOT FOUND with a block that has a label of its own and is left early, as
    /// business procedures do, and has another handler after it. Its statements are at
    /// lines 6, 7, 11, 13, 14 and 15.
    /// </summary>
    private static string LabeledHandlerCreate => $"""
        CREATE PROCEDURE {LabeledHandler}(IN p INT, OUT p_out INT)
        BEGIN
          DECLARE CONTINUE HANDLER FOR NOT FOUND
          not_found:
            BEGIN
              SET p_out = -1;
              LEAVE not_found;
            END;
          DECLARE EXIT HANDLER FOR SQLEXCEPTION
            BEGIN
              SET p_out = -2;
            END;
          SET p_out = p;
          SELECT id INTO p_out FROM account WHERE 1 = 0;
          SET p_out = p_out + 1;
        END
        """;

    /// <summary>Calls it. Its statements are at lines 3 and 4.</summary>
    private static string CallerOfLabeledCreate => $"""
        CREATE PROCEDURE {CallerOfLabeled}(IN p INT, OUT p_out INT)
        BEGIN
          CALL {LabeledHandler}(p, p_out);
          SET p_out = p_out + 10;
        END
        """;

    /// <summary>Calls itself while its argument is positive. Its one statement is at line 4.</summary>
    private static string RecursiveCreate => $"""
        CREATE PROCEDURE {Recursive}(IN p INT)
        BEGIN
          IF p > 0 THEN
            CALL {Recursive}(p - 1);
          END IF;
        END
        """;

    private static string LeftoverCreate => $"""
        CREATE PROCEDURE {Leftover}(OUT p_out INT)
        BEGIN
          SET p_out = 7;
        END
        """;

    /// <summary>The debug/prepare or debug/start call of a procedure, with what else the call names.</summary>
    private static JsonObject Routine(string name, params (string Name, JsonNode? Value)[] fields)
    {
        var call = new JsonObject
        {
            ["connectionId"] = PluginHost.ConnectionId,
            ["database"] = Schema,
            ["name"] = name,
            ["type"] = "PROCEDURE",
        };
        foreach (var (key, value) in fields) call[key] = value?.Parent is null ? value : value.DeepClone();
        return call;
    }

    /// <summary>Breakpoints on lines of a routine other than the one started, as the UI sends those of its open tabs.</summary>
    private static JsonObject Breakpoints(string name, params int[] lines) => new()
    {
        ["database"] = Schema,
        ["name"] = name,
        ["type"] = "PROCEDURE",
        ["breakpoints"] = new JsonArray(lines.Select(line => (JsonNode)line).ToArray()),
    };

    private async Task DropAsync(string keyword, string name) =>
        await Server.ExecuteStatementAsync($"DROP {keyword} IF EXISTS {Schema}.`{name}`");

    /// <summary>The routines of the nest on the server; dropped afterwards.</summary>
    private async Task WithAsync(string keyword, string name, string create, Func<Task> test)
    {
        await Server.CreateRoutineAsync(keyword, name, create);
        try
        {
            await test();
        }
        finally
        {
            await DropAsync(keyword, name);
        }
    }

    private async Task WithNestAsync(Func<Task> test)
    {
        await Server.CreateRoutineAsync("PROCEDURE", Caller, CallerCreate);
        await Server.CreateRoutineAsync("PROCEDURE", Inner, InnerCreate);
        await Server.CreateRoutineAsync("FUNCTION", Function, FunctionCreate);
        try
        {
            await test();
        }
        finally
        {
            await DropAsync("PROCEDURE", Caller);
            await DropAsync("PROCEDURE", Inner);
            await DropAsync("FUNCTION", Function);
        }
    }

    /// <summary>What SHOW CREATE says of the three routines of the nest, by name.</summary>
    private async Task<Dictionary<string, RoutineRecord>> NestRecordsAsync() => new()
    {
        [Caller] = await Server.RoutineRecordAsync("PROCEDURE", Caller),
        [Inner] = await Server.RoutineRecordAsync("PROCEDURE", Inner),
        [Function] = await Server.RoutineRecordAsync("FUNCTION", Function),
    };

    private Task<string?> OpenJournalAsync() =>
        Server.ScalarAsync($"SELECT COUNT(*) FROM {Server.EngineSchema}.dbg_journal WHERE restored_at IS NULL");

    /// <summary>The frame execution stopped in: its routine's unit, name and line.</summary>
    private static (int Unit, string Name, int Line) At(JsonObject snapshot)
    {
        var top = Snapshots.Top(snapshot);
        return (top["unit"]!.GetValue<int>(), top["name"]!.GetValue<string>(), top["line"]!.GetValue<int>());
    }

    /// <summary>The call stack, innermost first: each frame's unit and line.</summary>
    private static (int Unit, int Line)[] Frames(JsonObject snapshot) => snapshot["pause"]!["stack"]!.AsArray()
        .Select(frame => (frame!["unit"]!.GetValue<int>(), frame["line"]!.GetValue<int>()))
        .ToArray();

    /// <summary>Resumes as asked and waits for the next stop, or for the end.</summary>
    private static async Task<JsonObject> StepAsync(PluginHost host, JsonObject snapshot, string step) =>
        await host.UntilAsync(await host.ContinueAsync(snapshot, step), "paused", "ended");

    /// <summary>What is on the server now, in each routine of the nest, is what there was before.</summary>
    private async Task AssertNestRestoredAsync(Dictionary<string, RoutineRecord> before)
    {
        var after = await NestRecordsAsync();
        foreach (var name in before.Keys) Assert.Equal(before[name], after[name]);
        Assert.Equal("0", await OpenJournalAsync());
    }

    // ------------------------------------------------------------ stepping into what a routine runs

    [SandboxFact]
    public async Task Stepping_into_a_call_stops_in_the_called_procedure_and_steps_into_stored_function()
    {
        await WithNestAsync(async () =>
        {
            var before = await NestRecordsAsync();
            await using var host = await PluginHost.ConnectAsync(Server);

            // The session starts with the entry procedure and the procedures it CALLs;
            // stored functions are instrumented on demand when stepping into them (or when they have breakpoints).
            var start = await host.OkAsync("debug/start", Routine(Caller,
                ("parameters", new JsonObject { ["p"] = 20 }), ("initial", "into")));
            Assert.Equal("starting", Snapshots.Status(start));
            Assert.Equal(new[] { (1, Caller, "PROCEDURE"), (2, Inner, "PROCEDURE") },
                start["units"]!.AsArray().Select(unit => (
                    unit!["id"]!.GetValue<int>(), unit["name"]!.GetValue<string>(), unit["type"]!.GetValue<string>())).ToArray());
            Assert.Empty(start["skipped"]!.AsArray());

            var snapshot = await host.UntilAsync(start, "paused");
            Assert.Equal((1, Caller, 4), At(snapshot));
            // Both procedures of the session are replaced on the server by now; the function is still untouched until stepped into.
            foreach (var name in new[] { Caller, Inner })
                Assert.Contains("__dbx_dbg_", (await Server.RoutineRecordAsync("PROCEDURE", name)).Definition);
            Assert.DoesNotContain("__dbx_dbg_", (await Server.RoutineRecordAsync("FUNCTION", Function)).Definition);

            snapshot = await StepAsync(host, snapshot, "into");
            Assert.Equal((1, Caller, 5), At(snapshot));

            // Into the call: the called procedure, with the caller above it at the call.
            snapshot = await StepAsync(host, snapshot, "into");
            Assert.Equal((2, Inner, 4), At(snapshot));
            Assert.Equal(new[] { (2, 4), (1, 5) }, Frames(snapshot));
            // It was given the caller's v, which is one more than p.
            Assert.Equal(new Dictionary<string, string?> { ["p"] = "21", ["p_double"] = null, ["v"] = null },
                Snapshots.Variables(snapshot));

            // Out of it: the statement after the call, in the caller, with the call's result.
            snapshot = await StepAsync(host, snapshot, "out");
            Assert.Equal((1, Caller, 6), At(snapshot));
            Assert.Single(snapshot["pause"]!["stack"]!.AsArray());
            Assert.Equal("42", Snapshots.Variables(snapshot)["p_out"]);

            // Stepping into the statement that calls the stored function dynamically instruments
            // the function with lockless hooks and stops inside it with a merged call stack.
            snapshot = await StepAsync(host, snapshot, "into");
            Assert.Equal("paused", Snapshots.Status(snapshot));
            Assert.Equal((3, Function, 6), At(snapshot));
            Assert.Equal(new[] { (3, 6), (1, 6) }, Frames(snapshot));
            Assert.Equal("42", Snapshots.Variables(snapshot)["p"]);

            snapshot = await StepAsync(host, snapshot, "over");
            Assert.Equal("paused", Snapshots.Status(snapshot));
            Assert.Equal((3, Function, 7), At(snapshot));
            Assert.Equal("43", Snapshots.Variables(snapshot)["v"]);

            snapshot = await StepAsync(host, snapshot, "out");
            Assert.Equal("ended", Snapshots.Status(snapshot));
            Assert.Equal("finished", Snapshots.Outcome(snapshot));
            Assert.Equal(new (string Name, string? Value)[] { ("p_out", "43") }, Snapshots.Outputs(snapshot));

            await AssertNestRestoredAsync(before);
        });
    }

    [SandboxFact]
    public async Task A_breakpoint_set_in_a_called_routine_before_the_start_stops_there()
    {
        await WithNestAsync(async () =>
        {
            var before = await NestRecordsAsync();
            await using var host = await PluginHost.ConnectAsync(Server);

            // Nothing stops before the call: the started routine has no breakpoint.
            var snapshot = await host.UntilAsync(await host.OkAsync("debug/start", Routine(Caller,
                ("parameters", new JsonObject { ["p"] = 20 }),
                ("unitBreakpoints", new JsonArray(Breakpoints(Inner, 5))))), "paused");
            Assert.Equal((2, Inner, 5), At(snapshot));
            Assert.Equal(new[] { (2, 5) }, snapshot["breakpoints"]!.AsArray()
                .Select(breakpoint => (breakpoint!["unit"]!.GetValue<int>(), breakpoint["line"]!.GetValue<int>())).ToArray());
            // The first statement of the called routine ran: v is twice what it was given.
            Assert.Equal("42", Snapshots.Variables(snapshot)["v"]);

            snapshot = await host.UntilAsync(await host.ContinueAsync(snapshot), "ended");
            Assert.Equal("finished", Snapshots.Outcome(snapshot));
            Assert.Equal(new (string Name, string? Value)[] { ("p_out", "43") }, Snapshots.Outputs(snapshot));
            await AssertNestRestoredAsync(before);
        });
    }

    [SandboxFact]
    public async Task A_routine_that_runs_itself_is_in_the_session_once()
    {
        await WithAsync("PROCEDURE", Recursive, RecursiveCreate, async () =>
        {
            var before = await Server.RoutineRecordAsync("PROCEDURE", Recursive);
            await using var host = await PluginHost.ConnectAsync(Server);

            var start = await host.OkAsync("debug/start", Routine(Recursive,
                ("parameters", new JsonObject { ["p"] = 2 }), ("initial", "into")));
            // A call to itself is a frame of the same routine, and not another routine of the session.
            Assert.Equal(new[] { Recursive }, start["units"]!.AsArray().Select(unit => unit!["name"]!.GetValue<string>()));
            var snapshot = await host.UntilAsync(start, "paused");
            Assert.Equal((1, Recursive, 3), At(snapshot));
            Assert.Equal("2", Snapshots.Variables(snapshot)["p"]);

            // The answer to the stop is the session as it ended.
            var stopped = await host.StopAsync(snapshot);
            Assert.Equal("ended", Snapshots.Status(stopped));
            Assert.Equal("stopped", Snapshots.Outcome(stopped));
            Assert.Equal(before, await Server.RoutineRecordAsync("PROCEDURE", Recursive));
            Assert.Equal("0", await OpenJournalAsync());
        });
    }

    [SandboxFact]
    public async Task A_recursive_call_the_server_refuses_stops_as_an_error_in_the_frame_that_makes_it()
    {
        // The server lets a procedure call itself only up to max_sp_recursion_depth, which
        // is 0 unless a session says otherwise. The call fails as it would outside the
        // debugger, and the failure is where execution stops.
        await WithAsync("PROCEDURE", Recursive, RecursiveCreate, async () =>
        {
            await using var host = await PluginHost.ConnectAsync(Server);

            var snapshot = await host.UntilAsync(await host.OkAsync("debug/start", Routine(Recursive,
                ("parameters", new JsonObject { ["p"] = 2 }), ("initial", "into"))), "paused");
            Assert.Equal((1, Recursive, 3), At(snapshot));

            snapshot = await StepAsync(host, snapshot, "into");
            Assert.Equal((1, Recursive, 4), At(snapshot));

            snapshot = await StepAsync(host, snapshot, "into");
            Assert.Equal((1, Recursive, 4), At(snapshot));
            Assert.Single(snapshot["pause"]!["stack"]!.AsArray());
            Assert.True(Snapshots.Top(snapshot)["isError"]!.GetValue<bool>());
            Assert.Equal(1456, Snapshots.Top(snapshot)["errorCode"]!.GetValue<int>());

            // Let go of, the error ends the routine as it would have without the debugger.
            snapshot = await StepAsync(host, snapshot, "into");
            Assert.Equal("ended", Snapshots.Status(snapshot));
            Assert.Equal("failed", Snapshots.Outcome(snapshot));
            Assert.Equal(1456, snapshot["result"]!["errorCode"]!.GetValue<int>());
            Assert.Equal("0", await OpenJournalAsync());
        });
    }

    // ------------------------------------------------------------ what cannot be instrumented

    [SandboxFact]
    public async Task A_called_routine_that_cannot_be_instrumented_is_left_as_it_is_and_said_so()
    {
        await Server.CreateRoutineAsync("PROCEDURE", Bad, BadCreate);
        try
        {
            await WithAsync("PROCEDURE", CallerOfBad, CallerOfBadCreate, async () =>
            {
                var badBefore = await Server.RoutineRecordAsync("PROCEDURE", Bad);
                await using var host = await PluginHost.ConnectAsync(Server);

                var start = await host.OkAsync("debug/start", Routine(CallerOfBad, ("initial", "into")));
                Assert.Equal(new[] { CallerOfBad }, start["units"]!.AsArray().Select(unit => unit!["name"]!.GetValue<string>()));
                var skipped = Assert.Single(start["skipped"]!.AsArray());
                Assert.Equal((Bad, "PROCEDURE", Schema), (
                    skipped!["name"]!.GetValue<string>(), skipped["type"]!.GetValue<string>(), skipped["database"]!.GetValue<string>()));
                Assert.Contains("reserved name __dbx_dbg_total", skipped["message"]!.GetValue<string>());
                // The debugger cannot instrument it: that is its own doing, and the UI says so.
                Assert.Equal("unsupported", skipped["reason"]!.GetValue<string>());

                // The session has the one routine: the other was never touched.
                var snapshot = await host.UntilAsync(start, "paused");
                Assert.Equal((1, CallerOfBad, 3), At(snapshot));
                Assert.Equal(badBefore, await Server.RoutineRecordAsync("PROCEDURE", Bad));

                // Stepping into the call runs it to its end: the next stop is the statement after it.
                snapshot = await StepAsync(host, snapshot, "into");
                Assert.Equal((1, CallerOfBad, 4), At(snapshot));
                Assert.Equal("1", Snapshots.Variables(snapshot)["p_out"]);
                snapshot = await StepAsync(host, snapshot, "into");
                Assert.Equal("ended", Snapshots.Status(snapshot));
                Assert.Equal(new (string Name, string? Value)[] { ("p_out", "2") }, Snapshots.Outputs(snapshot));
                Assert.Equal(badBefore, await Server.RoutineRecordAsync("PROCEDURE", Bad));
                Assert.Equal("0", await OpenJournalAsync());
            });
        }
        finally
        {
            await DropAsync("PROCEDURE", Bad);
        }
    }

    [SandboxFact]
    public async Task A_called_procedure_whose_handler_runs_a_labeled_block_is_in_the_session()
    {
        // The handler's block has a label of its own and is left early, and another handler
        // follows it. Until the parser read that block as a block, the routine could not be
        // instrumented, and stepping into its call ran it to the end.
        await Server.CreateRoutineAsync("PROCEDURE", LabeledHandler, LabeledHandlerCreate);
        try
        {
            await WithAsync("PROCEDURE", CallerOfLabeled, CallerOfLabeledCreate, async () =>
            {
                var handlerBefore = await Server.RoutineRecordAsync("PROCEDURE", LabeledHandler);
                await using var host = await PluginHost.ConnectAsync(Server);

                var start = await host.OkAsync("debug/start", Routine(CallerOfLabeled,
                    ("parameters", new JsonObject { ["p"] = 5 }), ("initial", "into")));
                Assert.Equal(new[] { CallerOfLabeled, LabeledHandler },
                    start["units"]!.AsArray().Select(unit => unit!["name"]!.GetValue<string>()));
                Assert.Empty(start["skipped"]!.AsArray());

                var snapshot = await host.UntilAsync(start, "paused");
                Assert.Equal((1, CallerOfLabeled, 3), At(snapshot));

                // Into the call: the called procedure is stepped through, starting where it begins.
                snapshot = await StepAsync(host, snapshot, "into");
                Assert.Equal((2, LabeledHandler, 13), At(snapshot));
                snapshot = await StepAsync(host, snapshot, "into");
                Assert.Equal((2, LabeledHandler, 14), At(snapshot));

                // The SELECT finds nothing: the handler runs, in its labeled block, and leaves it.
                snapshot = await StepAsync(host, snapshot, "into");
                Assert.Equal((2, LabeledHandler, 6), At(snapshot));
                Assert.Equal("5", Snapshots.Variables(snapshot)["p_out"]);
                snapshot = await StepAsync(host, snapshot, "into");
                Assert.Equal((2, LabeledHandler, 7), At(snapshot));
                Assert.Equal("-1", Snapshots.Variables(snapshot)["p_out"]);

                // On with the statement after the one that found nothing, then back in the caller.
                snapshot = await StepAsync(host, snapshot, "into");
                Assert.Equal((2, LabeledHandler, 15), At(snapshot));
                snapshot = await StepAsync(host, snapshot, "into");
                Assert.Equal((1, CallerOfLabeled, 4), At(snapshot));
                Assert.Equal("0", Snapshots.Variables(snapshot)["p_out"]);
                snapshot = await StepAsync(host, snapshot, "into");
                Assert.Equal("ended", Snapshots.Status(snapshot));
                Assert.Equal("finished", Snapshots.Outcome(snapshot));
                Assert.Equal(new (string Name, string? Value)[] { ("p_out", "10") }, Snapshots.Outputs(snapshot));
                Assert.Equal(handlerBefore, await Server.RoutineRecordAsync("PROCEDURE", LabeledHandler));
                Assert.Equal("0", await OpenJournalAsync());
            });
        }
        finally
        {
            await DropAsync("PROCEDURE", LabeledHandler);
        }
    }

    /// <summary>
    /// A body with a label of its own, and an EXIT handler that runs a block with a label
    /// of its own and leaves that: the shape of the business procedures that could not be
    /// instrumented at all. (MySQL does not let a handler leave the block that declares it,
    /// which is why such handlers give their own block a label.) Its statements are at
    /// lines 7, 8, 10, 11 and 12.
    /// </summary>
    private static string LabeledBodyCreate => $"""
        CREATE PROCEDURE {LabeledBody}(IN p INT, OUT p_out INT)
        main:
        BEGIN
          DECLARE EXIT HANDLER FOR SQLEXCEPTION
          failure:
            BEGIN
              SET p_out = -1;
              LEAVE failure;
            END;
          SET p_out = p;
          SELECT no_such_column INTO p_out FROM account;
          SET p_out = p_out + 1;
        END main
        """;

    [SandboxFact]
    public async Task A_routine_whose_body_has_a_label_is_debugged_and_left_as_written()
    {
        // Until the label was read as part of the body, the END that closes it was taken for
        // text after the routine, and the routine could not be instrumented at all.
        await WithAsync("PROCEDURE", LabeledBody, LabeledBodyCreate, async () =>
        {
            var before = await Server.RoutineRecordAsync("PROCEDURE", LabeledBody);
            await using var host = await PluginHost.ConnectAsync(Server);

            var prepared = await host.OkAsync("debug/prepare", Routine(LabeledBody));
            Assert.False(Snapshots.IsNull(prepared["unit"]));
            Assert.True(Snapshots.IsNull(prepared["issue"]));

            var start = await host.OkAsync("debug/start", Routine(LabeledBody,
                ("parameters", new JsonObject { ["p"] = 5 }), ("initial", "into")));
            Assert.Empty(start["skipped"]!.AsArray());

            var snapshot = await host.UntilAsync(start, "paused");
            Assert.Equal((1, LabeledBody, 10), At(snapshot));

            // The SELECT fails on a column that is not there: the failure is where execution stops first.
            snapshot = await StepAsync(host, snapshot, "into");
            Assert.Equal((1, LabeledBody, 11), At(snapshot));
            Assert.Equal("5", Snapshots.Variables(snapshot)["p_out"]);
            snapshot = await StepAsync(host, snapshot, "into");
            Assert.Equal((1, LabeledBody, 11), At(snapshot));
            Assert.True(Snapshots.Top(snapshot)["isError"]!.GetValue<bool>());
            Assert.Equal(1054, Snapshots.Top(snapshot)["errorCode"]!.GetValue<int>());

            // Then the handler runs, in its labeled block, and leaves it.
            snapshot = await StepAsync(host, snapshot, "into");
            Assert.Equal((1, LabeledBody, 7), At(snapshot));
            snapshot = await StepAsync(host, snapshot, "into");
            Assert.Equal((1, LabeledBody, 8), At(snapshot));
            Assert.Equal("-1", Snapshots.Variables(snapshot)["p_out"]);

            // An EXIT handler ends the block that declared it: the routine is over, as it would be outside the debugger.
            snapshot = await StepAsync(host, snapshot, "into");
            Assert.Equal("ended", Snapshots.Status(snapshot));
            Assert.Equal("finished", Snapshots.Outcome(snapshot));
            Assert.Equal(new (string Name, string? Value)[] { ("p_out", "-1") }, Snapshots.Outputs(snapshot));
            Assert.Equal(before, await Server.RoutineRecordAsync("PROCEDURE", LabeledBody));
            Assert.Equal("0", await OpenJournalAsync());
        });
    }

    [SandboxFact]
    public async Task A_called_procedure_that_is_not_on_the_server_is_left_out_and_said_so()
    {
        // The server does not look at what a CALL names until the call runs, so a routine
        // can call one that is not there. That does not keep the routine from being debugged.
        await WithAsync("PROCEDURE", CallerOfMissing, CallerOfMissingCreate, async () =>
        {
            var before = await Server.RoutineRecordAsync("PROCEDURE", CallerOfMissing);
            await using var host = await PluginHost.ConnectAsync(Server);

            var start = await host.OkAsync("debug/start", Routine(CallerOfMissing,
                ("parameters", new JsonObject { ["p"] = 0 }), ("initial", "into")));
            Assert.Equal(new[] { CallerOfMissing }, start["units"]!.AsArray().Select(unit => unit!["name"]!.GetValue<string>()));
            var skipped = Assert.Single(start["skipped"]!.AsArray());
            Assert.Equal((Missing, "PROCEDURE", Schema), (
                skipped!["name"]!.GetValue<string>(), skipped["type"]!.GetValue<string>(), skipped["database"]!.GetValue<string>()));
            Assert.Contains($"{Schema}.{Missing}", skipped["message"]!.GetValue<string>());
            // There is no such procedure on the server: not the debugger's doing, and the UI says so.
            Assert.Equal("missing", skipped["reason"]!.GetValue<string>());

            // The branch with the call is not taken: steps onto SET p_out = 0, then IF p > 0, then ends.
            var snapshot = await host.UntilAsync(start, "paused");
            Assert.Equal((1, CallerOfMissing, 3), At(snapshot));
            snapshot = await StepAsync(host, snapshot, "into");
            Assert.Equal((1, CallerOfMissing, 4), At(snapshot));
            snapshot = await StepAsync(host, snapshot, "into");
            Assert.Equal("ended", Snapshots.Status(snapshot));
            Assert.Equal("finished", Snapshots.Outcome(snapshot));
            Assert.Equal(new (string Name, string? Value)[] { ("p_out", "0") }, Snapshots.Outputs(snapshot));
            Assert.Equal(before, await Server.RoutineRecordAsync("PROCEDURE", CallerOfMissing));
            Assert.Equal("0", await OpenJournalAsync());

            // Taken, the call fails as it would outside the debugger, and the failure is where execution stops.
            snapshot = await host.UntilAsync(await host.OkAsync("debug/start", Routine(CallerOfMissing,
                ("parameters", new JsonObject { ["p"] = 1 }), ("initial", "into"))), "paused");
            Assert.Equal((1, CallerOfMissing, 3), At(snapshot));

            // Step onto IF p > 0, then onto the call itself.
            snapshot = await StepAsync(host, snapshot, "into");
            Assert.Equal((1, CallerOfMissing, 4), At(snapshot));
            snapshot = await StepAsync(host, snapshot, "into");
            Assert.Equal((1, CallerOfMissing, 5), At(snapshot));
            Assert.False(Snapshots.Top(snapshot)["isError"]!.GetValue<bool>());
            snapshot = await StepAsync(host, snapshot, "into");
            Assert.Equal((1, CallerOfMissing, 5), At(snapshot));
            Assert.True(Snapshots.Top(snapshot)["isError"]!.GetValue<bool>());
            Assert.Equal(1305, Snapshots.Top(snapshot)["errorCode"]!.GetValue<int>());
            // Let go of, the error ends the routine as it would have without the debugger.
            snapshot = await StepAsync(host, snapshot, "into");
            Assert.Equal("ended", Snapshots.Status(snapshot));
            Assert.Equal("failed", Snapshots.Outcome(snapshot));
            Assert.Equal(1305, snapshot["result"]!["errorCode"]!.GetValue<int>());
            Assert.Equal(before, await Server.RoutineRecordAsync("PROCEDURE", CallerOfMissing));
            Assert.Equal("0", await OpenJournalAsync());
        });
    }

    [SandboxFact]
    public async Task A_routine_or_trigger_that_is_not_on_the_server_is_not_found_and_not_an_error_of_the_server()
    {
        // What the workbench asks for can have been dropped since it was listed.
        await using var host = await PluginHost.ConnectAsync(Server);

        var procedure = await host.FailureAsync("debug/getRoutine", Routine(Missing));
        Assert.Equal(ErrorKinds.NotFound, procedure.Kind);
        var function = await host.FailureAsync("debug/getRoutine", Routine(Missing, ("type", "FUNCTION")));
        Assert.Equal(ErrorKinds.NotFound, function.Kind);
        var trigger = await host.FailureAsync("debug/getTrigger", Object("dbg_callee_no_such_trigger"));
        Assert.Equal(ErrorKinds.NotFound, trigger.Kind);
        var prepared = await host.FailureAsync("debug/prepare", Routine(Missing));
        Assert.Equal(ErrorKinds.NotFound, prepared.Kind);
        var started = await host.FailureAsync("debug/start", Routine(Missing));
        Assert.Equal(ErrorKinds.NotFound, started.Kind);
    }

    [SandboxFact]
    public async Task A_called_routine_that_another_session_debugs_is_not_replaced_a_second_time()
    {
        await WithNestAsync(async () =>
        {
            await using var host = await PluginHost.ConnectAsync(Server);
            await host.CallAsync("connection/connect", Server.Lifecycle("test-2"));

            // The called routine is debugged from another connection: on the server it is that session's instrumented form.
            var first = await host.UntilAsync(await host.OkAsync("debug/start", Routine(Inner,
                ("parameters", new JsonObject { ["p"] = 1 }), ("initial", "into"))), "paused");
            var callerBefore = await Server.RoutineRecordAsync("PROCEDURE", Caller);

            var refused = await host.FailureAsync("debug/start", Routine(Caller, ("connectionId", "test-2")));
            Assert.Equal(ErrorKinds.SessionActive, refused.Kind);
            Assert.Contains($"{Inner} is being debugged in another session", refused.Detail);
            // The caller was not replaced, and the other session goes on.
            Assert.Equal(callerBefore, await Server.RoutineRecordAsync("PROCEDURE", Caller));
            Assert.Equal("paused", Snapshots.Status(await host.StateAsync(first)));

            await host.StopAsync(first);
        });
    }

    // ------------------------------------------------------------ what an interrupted session left

    [SandboxFact]
    public async Task A_routine_an_interrupted_session_left_replaced_is_shown_and_debugged_as_the_user_wrote_it()
    {
        // What an interrupted session leaves: the journal says the routine was replaced
        // and its entry was never closed, nothing holds that session's lock any more, and
        // on the server the routine is the instrumented form.
        await Server.CreateRoutineAsync("PROCEDURE", Leftover, LeftoverCreate);
        var original = await Server.RoutineRecordAsync("PROCEDURE", Leftover);
        var instrumented = LeftoverCreate.Replace("SET p_out = 7;", "SET @__dbx_dbg_w = 0;\n  SET p_out = 7;");
        await Server.CreateRoutineAsync("PROCEDURE", Leftover, instrumented);
        Assert.Contains("__dbx_dbg_w", (await Server.RoutineRecordAsync("PROCEDURE", Leftover)).Definition);
        var statement = "'" + original.Definition.Replace("\\", "\\\\").Replace("'", "''") + "'";
        await Server.ExecuteStatementAsync(
            $"INSERT INTO {Server.EngineSchema}.dbg_journal (sid, unit, object_type, object_schema, object_name, create_statement, sql_mode, character_set_client, collation_connection) "
            + $"VALUES ('00000000000000FF', 1, 'PROCEDURE', '{Schema}', '{Leftover}', {statement}, '{original.SqlMode}', '{original.CharacterSet}', '{original.Collation}')");
        try
        {
            await using var host = await PluginHost.ConnectAsync(Server);

            // Told of as the user wrote it, with what is needed to debug it, and not
            // refused for a name the debugger itself put there.
            var prepared = await host.OkAsync("debug/prepare", Routine(Leftover));
            Assert.Equal(original.Definition, prepared["source"]!.GetValue<string>());
            Assert.False(Snapshots.IsNull(prepared["unit"]));
            Assert.True(Snapshots.IsNull(prepared["issue"]));

            var snapshot = await host.UntilAsync(await host.OkAsync("debug/start", Routine(Leftover, ("initial", "into"))), "paused");
            Assert.Equal((1, Leftover, 3), At(snapshot));
            snapshot = await StepAsync(host, snapshot, "into");
            Assert.Equal("ended", Snapshots.Status(snapshot));
            Assert.Equal(new (string Name, string? Value)[] { ("p_out", "7") }, Snapshots.Outputs(snapshot));

            // Put back from the journal: what it was before the interrupted session.
            Assert.Equal(original, await Server.RoutineRecordAsync("PROCEDURE", Leftover));
            Assert.Equal("0", await OpenJournalAsync());
        }
        finally
        {
            await Server.ExecuteAsync($"DELETE FROM {Server.EngineSchema}.dbg_journal WHERE object_name = '{Leftover}'");
            await DropAsync("PROCEDURE", Leftover);
        }
    }

    // ------------------------------------------------------------ tables and views

    [SandboxFact]
    public async Task Tables_and_views_are_listed_and_their_definitions_can_be_read()
    {
        await Server.ExecuteStatementAsync($"CREATE OR REPLACE VIEW {Schema}.`{View}` AS SELECT id, balance FROM account");
        try
        {
            await using var host = await PluginHost.ConnectAsync(Server);

            var listed = await host.OkAsync("debug/listObjects", new JsonObject { ["connectionId"] = PluginHost.ConnectionId });
            var tables = listed["tables"]![Schema]!.AsArray();
            Assert.Contains(tables, table => table!["name"]!.GetValue<string>() == "account" && table!["type"]!.GetValue<string>() == "TABLE");
            Assert.Contains(tables, table => table!["name"]!.GetValue<string>() == View && table!["type"]!.GetValue<string>() == "VIEW");
            Assert.DoesNotContain(listed["databases"]!.AsArray(), database => database!.GetValue<string>() == "information_schema");

            var table = await host.OkAsync("debug/getTable", Object("account"));
            Assert.Equal("TABLE", table["type"]!.GetValue<string>());
            Assert.Contains("CREATE TABLE `account`", table["source"]!.GetValue<string>());
            Assert.Contains("`balance` decimal(12,2)", table["source"]!.GetValue<string>());

            var view = await host.OkAsync("debug/getTable", Object(View));
            Assert.Equal("VIEW", view["type"]!.GetValue<string>());
            Assert.Contains($"VIEW `{View}` AS select", view["source"]!.GetValue<string>());

            // A name that is neither is not found, which is not an error of the server's.
            var missing = await host.FailureAsync("debug/getTable", Object("dbg_callee_no_such_table"));
            Assert.Equal(ErrorKinds.NotFound, missing.Kind);
        }
        finally
        {
            await Server.ExecuteStatementAsync($"DROP VIEW IF EXISTS {Schema}.`{View}`");
        }
    }

    private static JsonObject Object(string name) => new()
    {
        ["connectionId"] = PluginHost.ConnectionId,
        ["database"] = Schema,
        ["name"] = name,
    };
}
