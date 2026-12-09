using System.Text;
using DbxMySqlDebugger.Engine;
using DbxMySqlDebugger.Logging;
using Xunit;

namespace DbxMySqlDebugger.Tests;

/// <summary>
/// Stepping across routine boundaries: over a call, into the called routine, and out of
/// it, with the call stack as it is while execution is stopped in the called routine.
/// Both routines are units of the session, added by hand: that a session finds what a
/// routine calls by itself is not there yet. Skipped when DBX_TEST_MYSQL is not set.
/// </summary>
public sealed class NestedStepTests : SandboxTestBase
{
    private const string Schema = "dbg_demo";
    private const string CallerName = "dbg_nested_caller";
    private const string CalleeName = "dbg_nested_callee";

    /// <summary>Doubles its argument. Its statements are at lines 4 and 5.</summary>
    private static string Callee => $"""
        CREATE PROCEDURE {CalleeName}(IN p INT, OUT p_double INT)
        BEGIN
          DECLARE v INT;
          SET v = p * 2;
          SET p_double = v;
        END
        """;

    /// <summary>Calls the other routine. Its statements are at lines 4, 5 (the call) and 6.</summary>
    private static string Caller => $"""
        CREATE PROCEDURE {CallerName}(IN p INT, OUT p_out INT)
        BEGIN
          DECLARE v INT;
          SET v = p + 1;
          CALL {CalleeName}(v, p_out);
          SET p_out = p_out + 1;
        END
        """;

    private readonly Log _log = Log.Open();

    private static int Line(Frame frame) => frame.Unit.Statements.Single(statement => statement.Id == frame.StatementId).Line;

    private static string? Value(Pause pause, string name) =>
        pause.Variables.SingleOrDefault(variable => variable.Name == name)?.Value is { } bytes ? Encoding.UTF8.GetString(bytes) : null;

    /// <summary>Both routines on the server, as the session needs them; dropped afterwards.</summary>
    private async Task WithNestAsync(Func<Unit, Unit, Task> test)
    {
        await Server.CreateRoutineAsync("PROCEDURE", CallerName, Caller);
        await Server.CreateRoutineAsync("PROCEDURE", CalleeName, Callee);
        try
        {
            var caller = await UnitAsync(1, CallerName);
            var callee = await UnitAsync(2, CalleeName);
            var before = (Caller: await Server.RoutineRecordAsync("PROCEDURE", CallerName), Callee: await Server.RoutineRecordAsync("PROCEDURE", CalleeName));
            Assert.Equal(new[] { 4, 5, 6 }, caller.Statements.Select(statement => statement.Line));
            Assert.Equal(new[] { 4, 5 }, callee.Statements.Select(statement => statement.Line));
            await test(caller, callee);
            // Both are the user's again.
            Assert.Equal(before.Caller, await Server.RoutineRecordAsync("PROCEDURE", CallerName));
            Assert.Equal(before.Callee, await Server.RoutineRecordAsync("PROCEDURE", CalleeName));
            Assert.Equal("0", await Server.ScalarAsync($"SELECT COUNT(*) FROM {Server.EngineSchema}.dbg_journal WHERE restored_at IS NULL"));
        }
        finally
        {
            await Server.ExecuteStatementAsync($"DROP PROCEDURE IF EXISTS {Schema}.`{CallerName}`");
            await Server.ExecuteStatementAsync($"DROP PROCEDURE IF EXISTS {Schema}.`{CalleeName}`");
        }
    }

    private async Task<Unit> UnitAsync(int id, string name)
    {
        var record = await Server.RoutineRecordAsync("PROCEDURE", name);
        return UnitFactory.Create(id, "PROCEDURE", Schema, name, record.Definition, Server.EngineSchema,
            record.SqlMode, record.CharacterSet, record.Collation);
    }

    [SandboxFact]
    public async Task Stepping_into_a_call_stops_in_the_called_routine_and_the_stack_shows_where_it_was_called()
    {
        await WithNestAsync(async (caller, callee) =>
        {
            await using var session = DebugSession.Open(Server.Endpoint(), _log);
            session.AddUnit(caller);
            session.AddUnit(callee);
            session.SetParameter("p", 20);

            var pause = await session.StartAsync(caller, StepRequest.Into, CancellationToken.None);
            Assert.Equal((1, 4), (pause!.Top.Depth, Line(pause.Top)));
            // The statement after the first is the call.
            pause = await session.ContinueAsync(StepRequest.Into, CancellationToken.None);
            Assert.Equal((1, 5), (pause!.Top.Depth, Line(pause.Top)));

            // Stepping into from the call stops before the first statement of the called routine.
            pause = await session.ContinueAsync(StepRequest.Into, CancellationToken.None);
            Assert.Equal((2, callee.Id, 4), (pause!.Top.Depth, pause.Top.Unit.Id, Line(pause.Top)));
            // The caller is the frame above, at the call.
            Assert.Equal(new[] { callee.Id, caller.Id }, pause.Stack.Select(frame => frame.Unit.Id));
            Assert.Equal(new[] { 4, 5 }, pause.Stack.Select(Line));
            // The variables are those of the stopped frame: its parameters, then what it
            // declares. It was given the caller's v, which is one more than p.
            Assert.Equal(new Dictionary<string, string?> { ["p"] = "21", ["p_double"] = null, ["v"] = null },
                pause.Variables.ToDictionary(variable => variable.Name, variable => Value(pause, variable.Name)));

            // Stepping out returns to the routine that called, after the call.
            pause = await session.ContinueAsync(StepRequest.Out, CancellationToken.None);
            Assert.Equal((1, caller.Id, 6), (pause!.Top.Depth, pause.Top.Unit.Id, Line(pause.Top)));
            Assert.Single(pause.Stack);
            // The caller's own variables again: v is its 21, and the call filled p_out.
            Assert.Equal(new Dictionary<string, string?> { ["p"] = "20", ["p_out"] = "42", ["v"] = "21" },
                pause.Variables.ToDictionary(variable => variable.Name, variable => Value(pause, variable.Name)));

            var end = await session.ContinueAsync(StepRequest.Into, CancellationToken.None);
            Assert.Null(end);
            Assert.True(session.Result!.Finished);
            Assert.Equal(43L, Convert.ToInt64(session.Result.Outputs.Single(output => output.Name == "p_out").Value));
        });
    }

    [SandboxFact]
    public async Task Stepping_over_a_call_does_not_enter_the_called_routine()
    {
        await WithNestAsync(async (caller, callee) =>
        {
            await using var session = DebugSession.Open(Server.Endpoint(), _log);
            session.AddUnit(caller);
            session.AddUnit(callee);
            session.SetParameter("p", 20);

            var pause = await session.StartAsync(caller, StepRequest.Into, CancellationToken.None);
            pause = await session.ContinueAsync(StepRequest.Into, CancellationToken.None);
            Assert.Equal((1, 5), (pause!.Top.Depth, Line(pause.Top)));

            // The called routine runs, in full, and the next stop is the statement after the call.
            pause = await session.ContinueAsync(StepRequest.Over, CancellationToken.None);
            Assert.Equal((1, caller.Id, 6), (pause!.Top.Depth, pause.Top.Unit.Id, Line(pause.Top)));
            Assert.Single(pause.Stack);
            Assert.Equal("42", Value(pause, "p_out"));
        });
    }

    [SandboxFact]
    public async Task A_breakpoint_in_a_called_routine_stops_there_with_the_caller_above_it()
    {
        await WithNestAsync(async (caller, callee) =>
        {
            await using var session = DebugSession.Open(Server.Endpoint(), _log);
            session.AddUnit(caller);
            session.AddUnit(callee);
            session.SetParameter("p", 20);
            // The second statement of the called routine.
            session.SetBreakpoint(callee.Id, 1);

            // Nothing stopped before the call: the caller's frame still says where it called.
            var pause = await session.StartAsync(caller, StepRequest.Continue, CancellationToken.None);
            Assert.Equal((2, callee.Id, 5), (pause!.Top.Depth, pause.Top.Unit.Id, Line(pause.Top)));
            Assert.Equal(new[] { callee.Id, caller.Id }, pause.Stack.Select(frame => frame.Unit.Id));
            Assert.Equal(new[] { 5, 5 }, pause.Stack.Select(Line));
            // The first statement of the called routine ran: v is twice what it was given.
            Assert.Equal("42", Value(pause, "v"));

            var end = await session.ContinueAsync(StepRequest.Continue, CancellationToken.None);
            Assert.Null(end);
            Assert.Equal(43L, Convert.ToInt64(session.Result!.Outputs.Single(output => output.Name == "p_out").Value));
        });
    }
}
