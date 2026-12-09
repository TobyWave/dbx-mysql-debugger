namespace DbxMySqlDebugger.Tests;

/// <summary>
/// The routine the session tests debug: a transfer between two accounts. Its name is
/// written once, here, and every statement starts on a line of its own, so the lines the
/// tests name stay what they are.
/// </summary>
internal static class SessionDemo
{
    public const string Schema = "dbg_demo";
    public const string Name = "dbg_session_demo";

    /// <summary>
    /// Where the statements start, in the source as SHOW CREATE returns it, in source
    /// order: two SELECTs, <c>IF</c>, <c>SET p_moved = 0</c>, two UPDATEs, <c>SET p_moved = p_amount</c>.
    /// </summary>
    public static readonly int[] Lines = [5, 6, 7, 8, 10, 11, 12];

    /// <summary>The accounts as the tests expect them: 100.00, 250.50 and nothing for the third.</summary>
    public const string ResetAccounts =
        "UPDATE dbg_demo.account SET balance = CASE id WHEN 1 THEN 100.00 WHEN 2 THEN 250.50 ELSE 0 END WHERE id IN (1, 2, 3)";

    public static string Create => $"""
        CREATE PROCEDURE {Name}(IN p_from INT, IN p_to INT, IN p_amount INT, OUT p_moved INT)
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

    public static string Drop => $"DROP PROCEDURE IF EXISTS {Schema}.`{Name}`";
}
