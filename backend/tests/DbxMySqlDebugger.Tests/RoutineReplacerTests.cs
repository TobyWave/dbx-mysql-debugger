using System.Text;
using DbxMySqlDebugger.Connections;
using DbxMySqlDebugger.Engine;
using DbxMySqlDebugger.Logging;
using DbxMySqlDebugger.Tests;
using MySqlConnector;
using Xunit;

namespace DbxMySqlDebugger.Tests;

/// <summary>Replaces a routine and puts it back, watched from connections of its own.</summary>
public sealed class RoutineReplacerTests : SandboxTestBase
{
    private const string Routine = """
        CREATE PROCEDURE dbg_replacer_demo()
        BEGIN
          SELECT 1;
        END
        """;

    [SandboxFact]
    public async Task Replaces_and_restores_a_routine()
    {
        var server = Server;
        await server.CreateRoutineAsync("PROCEDURE", "dbg_replacer_demo", Routine);
        try
        {
            var unit = UnitFactory.Create(1, "PROCEDURE", "dbg_demo", "dbg_replacer_demo", Routine, server.EngineSchema);

            await RoutineReplacer.ReplaceAsync(server.Endpoint(), unit, "REPLACERTEST0001", CancellationToken.None);
            var replaced = await server.ShowCreateAsync("PROCEDURE", "dbg_demo", "dbg_replacer_demo");
            Assert.Contains("__dbx_dbg_", replaced);

            await RoutineReplacer.RestoreAsync(server.Endpoint(), unit, "REPLACERTEST0001", CancellationToken.None);
            var restored = await server.ShowCreateAsync("PROCEDURE", "dbg_demo", "dbg_replacer_demo");
            Assert.NotNull(restored);
            Assert.DoesNotContain("__dbx_dbg_", restored);
            Assert.Equal("0", await server.ScalarAsync($"SELECT COUNT(*) FROM {server.EngineSchema}.dbg_journal WHERE restored_at IS NULL"));
        }
        finally
        {
            await server.ExecuteStatementAsync("DROP PROCEDURE IF EXISTS dbg_demo.dbg_replacer_demo");
        }
    }
}
