using System.Text;
using DbxMySqlDebugger.Sql;

namespace DbxMySqlDebugger.Tests;

public class SqlLexerTests
{
    private static string[] Lexemes(string sql, bool noBackslashEscapes = false) =>
        SqlLexer.Tokenize(sql, noBackslashEscapes).Where(token => token.Kind != TokenKind.End).Select(token => token.Text).ToArray();

    private static TokenKind KindOf(string sql, int position) =>
        SqlLexer.Tokenize(sql).Where(token => token.Kind != TokenKind.End).ElementAt(position).Kind;

    [Fact]
    public void Splits_a_statement_into_words_symbols_and_strings()
    {
        Assert.Equal(
            new[] { "SET", "v", ":=", "'it''s'", "+", "1.5", ";" },
            Lexemes("SET v := 'it''s' + 1.5;"));
    }

    [Theory]
    [InlineData("-- line comment\nSELECT 1")]
    [InlineData("# hash comment\r\nSELECT 1")]
    [InlineData("/* block ; comment */ SELECT 1")]
    [InlineData("/*! executable comment */ SELECT 1")]
    [InlineData("SELECT 1 -- trailing comment with ; and END")]
    public void Treats_every_comment_style_as_trivia(string sql)
    {
        Assert.Equal(new[] { "SELECT", "1" }, Lexemes(sql));
    }

    [Fact]
    public void An_unterminated_block_comment_swallows_the_rest_of_the_text()
    {
        Assert.Empty(Lexemes("/* unterminated comment\nSELECT 1"));
    }

    [Fact]
    public void Double_dash_without_a_space_is_two_minus_signs()
    {
        Assert.Equal(new[] { "SET", "a", "=", "1", "-", "-", "2", ";" }, Lexemes("SET a = 1--2;"));
    }

    [Fact]
    public void A_backslash_escapes_the_next_character_inside_a_string()
    {
        Assert.Equal(new[] { "SET", "a", "=", @"'it\'s'", ";" }, Lexemes(@"SET a = 'it\'s';"));
    }

    [Fact]
    public void No_backslash_escapes_leaves_the_backslash_ordinary()
    {
        const string sql = @"SET a = 'a\' , 'b'";
        Assert.Equal(new[] { "SET", "a", "=", @"'a\'", ",", "'b'" }, Lexemes(sql, noBackslashEscapes: true));
        // With escapes on, \' does not close the string, so it only ends at the quote before b.
        Assert.Equal(new[] { "SET", "a", "=", @"'a\' , '", "b", "'" }, Lexemes(sql));
    }

    [Fact]
    public void Reads_backtick_identifiers_with_doubled_backticks()
    {
        Assert.Equal(
            new[] { "SELECT", "`a``b`", ",", "`select`", "FROM", "t" },
            Lexemes("SELECT `a``b`, `select` FROM t"));
    }

    [Fact]
    public void Ansi_quotes_makes_a_double_quoted_name_an_identifier()
    {
        // The server writes the header of a routine with double quotes when the sql_mode
        // it was created with has ANSI_QUOTES.
        const string sql = "CREATE DEFINER=\"root\"@\"localhost\" PROCEDURE \"p\"() DEFAULT \"a\"\"b\"";
        Assert.Equal(
            new[]
            {
                TokenKind.Word, TokenKind.Word, TokenKind.Symbol, TokenKind.QuotedWord, TokenKind.UserVariable,
                TokenKind.Word, TokenKind.QuotedWord, TokenKind.Symbol, TokenKind.Symbol, TokenKind.Word, TokenKind.QuotedWord
            },
            SqlLexer.Tokenize(sql, ansiQuotes: true).Where(token => token.Kind != TokenKind.End).Select(token => token.Kind));
        Assert.Equal("a\"b", SqlLexer.Tokenize(sql, ansiQuotes: true).Last(token => token.Kind == TokenKind.QuotedWord).IdentifierText);
        Assert.Equal("p", SqlLexer.Tokenize(sql, ansiQuotes: true).ElementAt(6).IdentifierText);
        // Without the mode a double-quoted text is a string.
        Assert.Equal(TokenKind.String, KindOf(sql, 3));
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("1e5")]
    [InlineData("12.5E-3")]
    [InlineData(".5")]
    [InlineData("0x1F")]
    [InlineData("0b1010")]
    [InlineData("7")]
    public void Classifies_numeric_literals(string literal)
    {
        Assert.Equal(TokenKind.Number, KindOf($"SET v = {literal};", 3));
    }

    [Theory]
    [InlineData("1e")]
    [InlineData("2day")]
    [InlineData("123abc")]
    [InlineData("0xzz")]
    public void Classifies_names_that_start_with_digits_as_words(string name)
    {
        Assert.Equal(TokenKind.Word, KindOf($"SET {name} = 1;", 1));
    }

    [Fact]
    public void Reads_variables()
    {
        Assert.Equal(
            new[] { "SET", "@count", "=", "@@sql_mode", "+", "@@global", ".", "max_sp_recursion_depth", "+", "@`odd name`", ";" },
            Lexemes("SET @count = @@sql_mode + @@global.max_sp_recursion_depth + @`odd name`;"));
        Assert.Equal(TokenKind.UserVariable, KindOf("SET @x = 1;", 1));
        Assert.Equal(TokenKind.SystemVariable, KindOf("SELECT @@x", 1));
    }

    [Fact]
    public void Reads_multi_character_operators()
    {
        Assert.Equal(new[] { "a", "<=>", "b", "||", "c", "->", ">", "d" }, Lexemes("a <=> b || c -> > d"));
        Assert.Equal(new[] { "a", "<", "=", "b" }, Lexemes("a < = b"));
    }

    [Fact]
    public void Counts_lines_across_newlines_and_trivia()
    {
        var tokens = SqlLexer.Tokenize("a\r\n-- comment\nb # trailing\nc\n");
        Assert.Equal(new[] { 1, 3, 4 }, tokens.Where(token => token.Kind != TokenKind.End).Select(token => token.Line));
    }

    [Theory]
    [InlineData("BEGIN\n  SET a = 'x; -- not a comment'; # comment\n  SELECT `b``c` FROM t;\nEND")]
    [InlineData("SET @a = @@global.x, b = 0x1F + .5e3;")]
    [InlineData("")]
    [InlineData("   \n-- only a comment")]
    public void Trivia_lets_the_original_text_be_rebuilt_exactly(string sql)
    {
        var rebuilt = new StringBuilder();
        foreach (var token in SqlLexer.Tokenize(sql)) rebuilt.Append(sql[token.TriviaStart..token.End]);
        Assert.Equal(sql, rebuilt.ToString());
    }

    [Fact]
    public void An_unterminated_string_does_not_throw()
    {
        Assert.Equal(new[] { "SET", "a", "=", "'abc" }, Lexemes("SET a = 'abc"));
    }
}
