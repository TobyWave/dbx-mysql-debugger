using System.Text;
using DbxMySqlDebugger.Engine;
using DbxMySqlDebugger.Logging;
using DbxMySqlDebugger.Sql;
using Xunit;

namespace DbxMySqlDebugger.Tests;

/// <summary>
/// Real debug sessions on the sandbox server, through the sidecar's own session class and
/// no user interface: the lock handover between the target and the control connection,
/// stopping at breakpoints and stepping. Skipped when DBX_TEST_MYSQL is not set.
/// </summary>
public sealed class DebugSessionTests : SandboxTestBase
{
    private const string Routine = """
        CREATE PROCEDURE dbg_session_demo(IN p_from INT, IN p_to INT, IN p_amount INT, OUT p_moved INT)
        BEGIN
          DECLARE v_from_balance INT;
          DECLARE v_to_balance INT;
          SELECT balance INTO v_from_balance FROM account WHERE id = p_from;
          SELECT balance INTO v_to_balance FROM account WHERE id = p_to;
          IF v_from_balance < p_amount THEN
            SET p_moved = 0;
          ELSE
            UPDATE account SET balance = balance - p_amount WHERE id = p_from;
            UPDATE account SET balance = balance + p_amount WHERE id = p_to;
            SET p_moved = p_amount;
          END IF;
        END
        """;

    private static string Describe(SessionResult? result) => result is null
        ? "The session has no result."
        : $"The routine ended as {result.Outcome}: {result.ErrorCode} {result.SqlState} {result.Message}";

    private const string ResetAccounts = "UPDATE dbg_demo.account SET balance = CASE id WHEN 1 THEN 100.00 WHEN 2 THEN 250.50 ELSE 0 END WHERE id IN (1, 2, 3)";

    private readonly Log _log = Log.Open();

    [SandboxFact]
    public async Task Stops_at_a_breakpoint_then_runs_to_the_end()
    {
        var server = Server;
        await server.ExecuteAsync(ResetAccounts);
        await server.CreateRoutineAsync("PROCEDURE", "dbg_session_demo", Routine);
        try
        {
            var unit = UnitFactory.Create(1, "PROCEDURE", "dbg_demo", "dbg_session_demo", Routine, server.EngineSchema);
            // The statements in source order: two SELECTs, IF, SET p_moved = 0, two UPDATEs, SET p_moved = p_amount.
            // Lines refer to the whole statement, as the user sees it.
            Assert.Equal([5, 6, 7, 8, 10, 11, 12], unit.Statements.Select(statement => statement.Line));
            // The first UPDATE is the fifth statement.
            var update = unit.Statements[4];
            Assert.Equal(10, update.Line);
            await using var session = DebugSession.Open(server.Endpoint(), _log);
            session.AddUnit(unit);
            session.SetBreakpoint(1, update.Id);
            session.SetParameter("p_from", 1);
            session.SetParameter("p_to", 2);
            session.SetParameter("p_amount", 30);

            var pause = await session.StartAsync(unit, StepRequest.Continue, CancellationToken.None);

            Assert.True(pause is not null, $"The routine did not stop. {Describe(session.Result)}");
            Assert.Equal(update.Id, pause!.Top.StatementId);
            Assert.Equal(1, pause.Top.Depth);
            Assert.False(pause.Top.IsError);
            Assert.Equal(["p_from", "p_to", "p_amount", "p_moved", "v_from_balance", "v_to_balance"],
                pause.Variables.Select(variable => variable.Name));
            Assert.Equal("100", Encoding.UTF8.GetString(pause.Variables[4].Value!));
            // The column is DECIMAL(12,2) and the variable INT: MySQL rounds 250.50 to 251.
            Assert.Equal("251", Encoding.UTF8.GetString(pause.Variables[5].Value!));
            // While the routine is stopped nothing of it is visible from another connection.
            Assert.Equal("100.00", await server.ScalarAsync("SELECT balance FROM dbg_demo.account WHERE id = 1"));

            var end = await session.ContinueAsync(StepRequest.Continue, CancellationToken.None);

            Assert.Null(end);
            Assert.True(session.Result!.Finished);
            Assert.Equal(30, Convert.ToInt32(session.Result.Outputs.Single(value => value.Name == "p_moved").Value));
            Assert.Equal("70.00", await server.ScalarAsync("SELECT balance FROM dbg_demo.account WHERE id = 1"));
            Assert.Equal("280.50", await server.ScalarAsync("SELECT balance FROM dbg_demo.account WHERE id = 2"));
            // By the time the end is reported, the routine is the user's again and nothing
            // of the session is left on the server.
            Assert.Equal(1, await server.CountRoutineAsync("dbg_session_demo"));
            Assert.Equal("0", await server.ScalarAsync(
                "SELECT COUNT(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = 'dbg_demo' AND ROUTINE_NAME = 'dbg_session_demo' " +
                "AND ROUTINE_DEFINITION LIKE '%__dbx_dbg_%'"));
            Assert.Equal("1", await server.ScalarAsync(
                "SELECT COUNT(*) FROM information_schema.ROUTINES WHERE ROUTINE_SCHEMA = 'dbg_demo' AND ROUTINE_NAME = 'dbg_session_demo' " +
                "AND ROUTINE_DEFINITION LIKE '%UPDATE account SET balance = balance - p_amount WHERE id = p_from%'"));
            Assert.Equal("0", await server.ScalarAsync($"SELECT COUNT(*) FROM {server.EngineSchema}.dbg_journal WHERE restored_at IS NULL"));
            Assert.Equal("0", await server.ScalarAsync($"SELECT COUNT(*) FROM {server.EngineSchema}.dbg_frame"));
            Assert.Equal("0", await server.ScalarAsync($"SELECT COUNT(*) FROM {server.EngineSchema}.dbg_session"));
        }
        finally
        {
            await server.ExecuteStatementAsync("DROP PROCEDURE IF EXISTS dbg_demo.dbg_session_demo");
        }
    }

    [SandboxFact]
    public async Task Steps_into_every_statement_of_the_taken_branch()
    {
        var server = Server;
        await server.ExecuteAsync(ResetAccounts);
        await server.CreateRoutineAsync("PROCEDURE", "dbg_session_demo", Routine);
        try
        {
            var unit = UnitFactory.Create(1, "PROCEDURE", "dbg_demo", "dbg_session_demo", Routine, server.EngineSchema);
            await using var session = DebugSession.Open(server.Endpoint(), _log);
            session.AddUnit(unit);
            // An amount the first account cannot cover: the IF branch is taken and the
            // output parameter reports 0.
            session.SetParameter("p_from", 1);
            session.SetParameter("p_to", 2);
            session.SetParameter("p_amount", 500);

            var visited = new List<int>();
            var pause = await session.StartAsync(unit, StepRequest.Into, CancellationToken.None);
            while (pause is not null)
            {
                visited.Add(pause.Top.StatementId);
                pause = await session.ContinueAsync(StepRequest.Into, CancellationToken.None);
            }

            // The IF branch is taken: two SELECTs, the IF condition, and SET p_moved = 0. Nothing of the ELSE
            // branch (the two UPDATEs and the last SET) is executed.
            Assert.Equal([0, 1, 2, 3], visited);
            Assert.Equal(unit.Statements.Take(4).Select(statement => statement.Id), visited);
            Assert.True(session.Result!.Finished, Describe(session.Result));
            Assert.Equal(0L, Convert.ToInt64(session.Result.Outputs.Single(value => value.Name == "p_moved").Value));
            Assert.Equal("100.00", await server.ScalarAsync("SELECT balance FROM dbg_demo.account WHERE id = 1"));
        }
        finally
        {
            await server.ExecuteStatementAsync("DROP PROCEDURE IF EXISTS dbg_demo.dbg_session_demo");
        }
    }
}