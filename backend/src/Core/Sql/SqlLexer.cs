namespace DbxMySqlDebugger.Sql;

public enum TokenKind
{
    /// <summary>An unquoted identifier or keyword.</summary>
    Word,

    /// <summary>A quoted identifier: in backticks, or in double quotes when ANSI_QUOTES is in force.</summary>
    QuotedWord,

    Number,

    /// <summary>A single- or double-quoted literal.</summary>
    String,

    /// <summary>A user-defined variable such as <c>@count</c>.</summary>
    UserVariable,

    /// <summary>A system variable such as <c>@@sql_mode</c>.</summary>
    SystemVariable,

    /// <summary>An operator or punctuation character.</summary>
    Symbol,

    /// <summary>The end of the input.</summary>
    End,
}

/// <summary>
/// One lexeme of SQL text. <see cref="Start"/> points at the lexeme itself and
/// <see cref="TriviaStart"/> at the whitespace and comments that precede it, so the
/// original text of any token range can be reproduced exactly.
/// </summary>
public sealed record Token(TokenKind Kind, string Text, int Start, int End, int Line, int TriviaStart)
{
    /// <summary>Whether this is the given unquoted keyword, ignoring case.</summary>
    public bool Is(string word) =>
        Kind == TokenKind.Word && string.Equals(Text, word, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether this is one of the given unquoted keywords, ignoring case.</summary>
    public bool IsAny(params string[] words)
    {
        if (Kind != TokenKind.Word) return false;
        foreach (var word in words)
        {
            if (string.Equals(Text, word, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>Whether this is the given operator or punctuation.</summary>
    public bool IsSymbol(string symbol) => Kind == TokenKind.Symbol && Text == symbol;

    /// <summary>Whether this is an identifier of any kind (quoted or not).</summary>
    public bool IsIdentifier => Kind is TokenKind.Word or TokenKind.QuotedWord;

    /// <summary>The identifier text without its quote characters; a doubled one inside stands for one.</summary>
    public string IdentifierText
    {
        get
        {
            if (Kind != TokenKind.QuotedWord) return Text;
            var quote = Text[0].ToString();
            return Text[1..^1].Replace(quote + quote, quote);
        }
    }

    public override string ToString() => Kind == TokenKind.End ? "<end>" : $"{Kind} '{Text}' at line {Line}";
}

public static class SqlLexer
{
    private static readonly string[] LongOperators = ["<=>", "->>", ":=", "<>", "<=", ">=", "!=", "<<", ">>", "&&", "||", "->", "=>"];

    /// <summary>
    /// Splits SQL text into tokens, ending with a single <see cref="TokenKind.End"/> token.
    /// MySQL's three comment styles, backslash escapes (unless NO_BACKSLASH_ESCAPES is on)
    /// and doubled quote characters are recognised.
    /// </summary>
    /// <param name="ansiQuotes">
    /// Whether ANSI_QUOTES is in force for the text: a double-quoted name is then an
    /// identifier, not a string. A routine's text is read under the sql_mode it was
    /// created with; the server shows its header with double quotes when that has ANSI_QUOTES.
    /// </param>
    public static IReadOnlyList<Token> Tokenize(string text, bool noBackslashEscapes = false, bool ansiQuotes = false)
    {
        var tokens = new List<Token>(text.Length / 4 + 16);
        var index = 0;
        var line = 1;
        var length = text.Length;

        while (true)
        {
            var triviaStart = index;
            while (index < length)
            {
                var character = text[index];
                if (IsSpace(character))
                {
                    if (character == '\n') line++;
                    index++;
                }
                else if (character == '#')
                {
                    SkipLine(text, ref index, ref line);
                }
                else if (character == '-'
                    && index + 1 < length && text[index + 1] == '-'
                    && (index + 2 >= length || IsSpace(text[index + 2]) || char.IsControl(text[index + 2])))
                {
                    SkipLine(text, ref index, ref line);
                }
                else if (character == '/' && index + 1 < length && text[index + 1] == '*')
                {
                    index += 2;
                    while (index < length && !(text[index] == '*' && index + 1 < length && text[index + 1] == '/'))
                    {
                        if (text[index] == '\n') line++;
                        index++;
                    }
                    index = Math.Min(index + 2, length);
                }
                else
                {
                    break;
                }
            }

            if (index >= length)
            {
                tokens.Add(new Token(TokenKind.End, string.Empty, index, index, line, triviaStart));
                break;
            }

            var start = index;
            var startLine = line;
            var kind = Scan(text, ref index, ref line, noBackslashEscapes, ansiQuotes);
            tokens.Add(new Token(kind, text[start..index], start, index, startLine, triviaStart));
        }

        return tokens;
    }

    private static TokenKind Scan(string text, ref int index, ref int line, bool noBackslashEscapes, bool ansiQuotes)
    {
        var length = text.Length;
        var character = text[index];
        switch (character)
        {
            case '`':
                ScanQuoted(text, ref index, ref line, '`');
                return TokenKind.QuotedWord;

            case '"':
                if (ansiQuotes)
                {
                    ScanQuoted(text, ref index, ref line, '"');
                    return TokenKind.QuotedWord;
                }
                ScanString(text, ref index, ref line, character, noBackslashEscapes);
                return TokenKind.String;

            case '\'':
                ScanString(text, ref index, ref line, character, noBackslashEscapes);
                return TokenKind.String;

            case '@':
                index++;
                if (index < length && text[index] == '@')
                {
                    index++;
                    ScanIdentifierBody(text, ref index, ref line, noBackslashEscapes, ansiQuotes);
                    return TokenKind.SystemVariable;
                }
                ScanIdentifierBody(text, ref index, ref line, noBackslashEscapes, ansiQuotes);
                return TokenKind.UserVariable;

            default:
                if (character is >= '0' and <= '9' || (character == '.' && index + 1 < length && text[index + 1] is >= '0' and <= '9'))
                    return ScanNumber(text, ref index);

                if (IsIdentifierCharacter(character))
                {
                    ScanWord(text, ref index);
                    return TokenKind.Word;
                }

                foreach (var candidate in LongOperators)
                {
                    if (index + candidate.Length <= length && string.CompareOrdinal(text, index, candidate, 0, candidate.Length) == 0)
                    {
                        index += candidate.Length;
                        return TokenKind.Symbol;
                    }
                }
                index++;
                return TokenKind.Symbol;
        }
    }

    /// <summary>Consumes a quoted identifier up to its closing quote; the quote character doubled inside stands for one.</summary>
    private static void ScanQuoted(string text, ref int index, ref int line, char quote)
    {
        var length = text.Length;
        index++;
        while (index < length)
        {
            var character = text[index];
            if (character == '\n') line++;
            index++;
            if (character != quote) continue;
            if (index < length && text[index] == quote) index++;
            else break;
        }
    }

    private static void ScanString(string text, ref int index, ref int line, char quote, bool noBackslashEscapes)
    {
        var length = text.Length;
        index++;
        while (index < length)
        {
            var character = text[index];
            if (character == '\\')
            {
                if (noBackslashEscapes) index++;
                else
                {
                    // The next character is escaped, whichever it is.
                    index++;
                    if (index < length)
                    {
                        if (text[index] == '\n') line++;
                        index++;
                    }
                }
                continue;
            }
            if (character == '\n') line++;
            index++;
            if (character != quote) continue;
            if (index < length && text[index] == quote)
            {
                index++;
                continue;
            }
            break;
        }
    }

    private static void ScanIdentifierBody(string text, ref int index, ref int line, bool noBackslashEscapes, bool ansiQuotes)
    {
        var length = text.Length;
        if (index >= length) return;
        if (text[index] is '`' or '\'' or '"')
        {
            Scan(text, ref index, ref line, noBackslashEscapes, ansiQuotes);
            return;
        }
        ScanWord(text, ref index);
    }

    /// <summary>Consumes a run of identifier characters without classifying it.</summary>
    private static void ScanWord(string text, ref int index)
    {
        var length = text.Length;
        while (index < length && IsIdentifierCharacter(text[index])) index++;
    }

    /// <summary>
    /// Consumes a numeric literal starting at a digit or at a dot followed by a digit.
    /// A run of digits that continues with identifier characters is an unquoted
    /// identifier instead (MySQL allows names such as <c>1e</c> or <c>2day</c>).
    /// </summary>
    private static TokenKind ScanNumber(string text, ref int index)
    {
        var length = text.Length;

        // Hexadecimal and bit literals: 0x1F, 0b1010.
        if (text[index] == '0' && index + 1 < length && text[index + 1] is 'x' or 'X' or 'b' or 'B')
        {
            var position = index + 2;
            while (position < length && Uri.IsHexDigit(text[position])) position++;
            if (position > index + 2)
            {
                index = position;
                if (index < length && IsIdentifierCharacter(text[index])) ScanWord(text, ref index);
                return TokenKind.Number;
            }
        }

        if (text[index] == '.') index++;
        while (index < length && text[index] is >= '0' and <= '9') index++;

        if (index < length && text[index] == '.' && index + 1 < length && text[index + 1] is >= '0' and <= '9')
        {
            index++;
            while (index < length && text[index] is >= '0' and <= '9') index++;
        }

        // An exponent is part of the literal only when it is well formed (1e5, 1.5E-3).
        if (index < length && text[index] is 'e' or 'E')
        {
            var probe = index + 1;
            if (probe < length && text[probe] is '+' or '-') probe++;
            if (probe < length && text[probe] is >= '0' and <= '9')
            {
                index = probe;
                while (index < length && text[index] is >= '0' and <= '9') index++;
            }
        }

        if (index < length && IsIdentifierCharacter(text[index]))
        {
            ScanWord(text, ref index);
            return TokenKind.Word;
        }

        return TokenKind.Number;
    }

    private static void SkipLine(string text, ref int index, ref int line)
    {
        var length = text.Length;
        while (index < length && text[index] != '\n') index++;
        if (index < length)
        {
            line++;
            index++;
        }
    }

    private static bool IsSpace(char character) =>
        character is ' ' or '\t' or '\r' or '\n' or '\f' or '\v' or '\u00A0' or '\uFEFF' or '\u2028' or '\u2029' or '\u3000';

    private static bool IsIdentifierCharacter(char character) =>
        char.IsLetterOrDigit(character) || character == '_' || character == '$' || character >= 0x80;
}
