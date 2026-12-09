using DbxMySqlDebugger.Sql;
using Xunit;

namespace DbxMySqlDebugger.Tests;

/// <summary>
/// What procedures a routine body calls, and nothing else that looks like one.
/// </summary>
public class ReferenceAnalyzerTests
{
    private static string[] Find(string body) => ReferenceAnalyzer.Find(SqlParser.ParseBody(body))
        .Select(reference => $"{reference.Schema ?? "-"}.{reference.Name} line {reference.Line}")
        .ToArray();

    [Fact]
    public void Every_CALL_names_a_procedure_once_in_source_order()
    {
        Assert.Equal(new[]
        {
            "-.add_pct line 2",
            "Other.Add Pct line 3",
            "-.with `quote` line 5",
        }, Find("""
            BEGIN
              CALL add_pct(1, 2);
              CALL `Other`.`Add Pct`();
              call ADD_PCT(3, 4);
              CALL `with ``quote```();
            END
            """));
    }

    [Fact]
    public void Comments_and_string_literals_are_not_looked_into()
    {
        Assert.Empty(Find("""
            BEGIN
              -- CALL not_a_call();
              # CALL not_a_call_either();
              /* CALL still_not(); */
              SET @sql = 'CALL dynamic()';
            END
            """));
    }

    [Fact]
    public void A_stored_function_the_body_uses_is_not_a_called_procedure()
    {
        // The engine cannot stop inside a function; the debugger does not replace one.
        Assert.Empty(Find("BEGIN SET v = other.add_pct(1, 2) + CONCAT('a', 'b'); END"));
    }

    [Fact]
    public void A_procedure_that_calls_itself_is_named_once()
    {
        Assert.Equal(new[] { "-.itself line 2" }, Find("""
            BEGIN
              CALL itself();
              CALL ITSELF();
            END
            """));
    }
}
