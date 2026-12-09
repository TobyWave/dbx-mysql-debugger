using DbxMySqlDebugger.Engine;
using DbxMySqlDebugger.Sql;
using MySqlConnector;
using Xunit;

namespace DbxMySqlDebugger.Tests;

/// <summary>
/// What the driver does with the instrumented definition: it must reach the server as
/// one statement. A driver that splits the text at a semicolon inside the routine body
/// would run the CREATE twice, and the second run fails with "already exists".
/// </summary>
public sealed class InstrumentedSqlTests : SandboxTestBase
{
    private const string Routine = """
        CREATE PROCEDURE dbg_install_demo(IN p_from INT, IN p_to INT, IN p_amount INT, OUT p_moved INT)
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

    private const string Nested = """
        CREATE PROCEDURE dbg_install_demo()
        BEGIN
          DECLARE done INT DEFAULT 0;
          DECLARE cur CURSOR FOR SELECT id FROM account ORDER BY id;
          DECLARE CONTINUE HANDLER FOR NOT FOUND SET done = 1;
          OPEN cur;
          lp: LOOP
            FETCH cur INTO done;
            IF done = 1 THEN LEAVE lp; END IF;
          END LOOP lp;
          CLOSE cur;
        END
        """;

    [SandboxTheory]
    [InlineData(Routine)]
    [InlineData(Nested)]
    public async Task The_instrumented_routine_is_created_once(string createStatement)
    {
        var server = Server;
        await server.CreateRoutineAsync("PROCEDURE", "dbg_install_demo", createStatement);
        try
        {
            var unit = UnitFactory.Create(1, "PROCEDURE", "dbg_demo", "dbg_install_demo", createStatement, server.EngineSchema);

            await using var connection = await server.OpenAsync();
            await using (var drop = new MySqlCommand("DROP PROCEDURE IF EXISTS dbg_demo.`dbg_install_demo`", connection))
                await drop.ExecuteNonQueryAsync();

            await using var create = new MySqlCommand(unit.InstrumentedStatement, connection);
            var failure = await Record.ExceptionAsync(() => create.ExecuteNonQueryAsync());

            Assert.Null(failure);
            // The routine is there once, and it is the instrumented one.
            Assert.Equal(1, await server.CountRoutineAsync("dbg_install_demo"));
            Assert.Contains("__dbx_dbg_", await server.ShowCreateAsync("PROCEDURE", "dbg_demo", "dbg_install_demo"));
        }
        finally
        {
            await server.ExecuteStatementAsync("DROP PROCEDURE IF EXISTS dbg_demo.dbg_install_demo");
        }
    }
}
