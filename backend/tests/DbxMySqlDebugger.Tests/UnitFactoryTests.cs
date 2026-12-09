using DbxMySqlDebugger.Engine;
using DbxMySqlDebugger.Sql;
using Xunit;

namespace DbxMySqlDebugger.Tests;

/// <summary>What a unit says of its routine as the UI shows the whole of it.</summary>
public class UnitFactoryTests
{
    /// <summary>Each reference with its schema where it has one: a name without one is left without.</summary>
    private static string[] Describe(IReadOnlyList<RoutineReference> references) => references
        .Select(reference => $"{reference.Schema}.{reference.Name} line {reference.Line}")
        .ToArray();

    [Fact]
    public void The_unit_names_the_procedures_it_calls_on_their_lines_in_the_whole_statement()
    {
        var create = """
            CREATE PROCEDURE p()
            BEGIN
              CALL callee();
              SET @x = other.fn(1);
            END
            """;

        var unit = UnitFactory.Create(1, "PROCEDURE", "db", "p", create, "dbg");

        Assert.Equal(new[] { ".callee line 3" }, Describe(unit.References));
        Assert.Equal(new[] { 3, 4 }, unit.Statements.Select(statement => statement.Line));
        Assert.Single(unit.CallTargets);
        Assert.Equal(new RoutineReference(null, "callee", 3), unit.CallTargets[0]);
    }

    [Fact]
    public void Maps_qualified_and_unqualified_call_targets_by_statement_id()
    {
        var create = """
            CREATE PROCEDURE p()
            BEGIN
              SET @a = 1;
              CALL local_sub(@a);
              CALL `other_db`.`remote_sub`(@a);
            END
            """;

        var unit = UnitFactory.Create(1, "PROCEDURE", "db", "p", create, "dbg");

        Assert.False(unit.CallTargets.ContainsKey(0));
        Assert.Equal(new RoutineReference(null, "local_sub", 4), unit.CallTargets[1]);
        Assert.Equal(new RoutineReference("other_db", "remote_sub", 5), unit.CallTargets[2]);
    }

    [Fact]
    public void A_routine_that_cannot_be_parsed_is_refused_with_a_line_of_the_whole_statement()
    {
        // The body starts on the third line; what is wrong is on the sixth.
        var create = """
            CREATE PROCEDURE p(IN a INT,
                               IN b INT)
            BEGIN
              IF a THEN
                SET b = 1;
            END
            """;

        var failure = Assert.Throws<SqlParseException>(() => UnitFactory.Create(1, "PROCEDURE", "db", "p", create, "dbg"));

        Assert.Equal(6, failure.Line);
        Assert.Contains("Expected IF", failure.Description);
    }

    [Fact]
    public void A_routine_that_uses_a_reserved_name_is_refused_with_its_body_named_as_where()
    {
        var create = """
            CREATE PROCEDURE p(IN a INT,
                               IN b INT)
            BEGIN
              DECLARE __dbx_dbg_total INT DEFAULT 0;
              SET b = __dbx_dbg_total;
            END
            """;

        var failure = Assert.Throws<SqlParseException>(() => UnitFactory.Create(1, "PROCEDURE", "db", "p", create, "dbg"));

        Assert.Equal(3, failure.Line);
        Assert.Contains("reserved name __dbx_dbg_total", failure.Description);
    }
}
