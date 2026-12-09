namespace DbxMySqlDebugger.Sql;

public sealed class SqlParseException : Exception
{
    public int Line { get; }
    public int Offset { get; }

    /// <summary>What went wrong, without where: the message has the line added to it.</summary>
    public string Description { get; }

    public SqlParseException(string message, int line, int offset)
        : base($"{message} (line {line})")
    {
        Line = line;
        Offset = offset;
        Description = message;
    }

    /// <summary>The same failure at another line, for when the text it was found in is part of a larger one.</summary>
    public SqlParseException At(int line) => new(Description, line, Offset);
}

/// <summary>Base of the routine body tree. Offsets are into the parsed text.</summary>
public abstract record Node
{
    /// <summary>Offset of the node's first token.</summary>
    public required int Start { get; init; }

    /// <summary>Offset just past the node's last token, before its terminating semicolon.</summary>
    public required int End { get; init; }

    public required int Line { get; init; }
}

/// <summary>A statement without nested statement lists.</summary>
public sealed record SimpleStatement : Node
{
    public required int EndLine { get; init; }

    /// <summary>Index of the statement's first token in the body's token list.</summary>
    public required int FirstToken { get; init; }

    /// <summary>Index of the statement's last token, before its semicolon.</summary>
    public required int LastToken { get; init; }
}

/// <summary>A variable declared with DECLARE.</summary>
public sealed record VariableDeclaration(string Name, string TypeName, int Line);

/// <summary>A DECLARE ... HANDLER: the conditions it covers and the statement it runs.</summary>
public sealed record HandlerDeclaration : Node
{
    public required bool IsExit { get; init; }
    public required IReadOnlyList<string> Conditions { get; init; }
    public required Node Body { get; init; }
}

/// <summary>A compound statement: declarations followed by statements.</summary>
public sealed record BlockNode : Node
{
    public required string? Label { get; init; }
    public required bool IsHandlerBody { get; init; }
    public required IReadOnlyList<VariableDeclaration> Variables { get; init; }
    public required IReadOnlyList<HandlerDeclaration> Handlers { get; init; }
    public required IReadOnlyList<Node> Statements { get; init; }
    /// <summary>1-based line number of the closing <c>END</c> keyword.</summary>
    public int EndLine { get; init; }
    /// <summary>Byte offset of the closing <c>END</c> keyword in the parsed body text.</summary>
    public int EndKeywordStart { get; init; }
}

/// <summary>One branch of an IF or CASE statement; <see cref="Condition"/> is null for ELSE.</summary>
public sealed record Branch(Token Keyword, TokenRange? Condition, Token ThenToken, IReadOnlyList<Node> Body);

public sealed record IfNode : Node
{
    public required IReadOnlyList<Branch> Branches { get; init; }
    public required IReadOnlyList<Node>? ElseBody { get; init; }
    /// <summary>Offset of the closing <c>END</c> keyword in <c>END IF</c>.</summary>
    public required int EndStart { get; init; }
}

public sealed record CaseNode : Node
{
    public required Token CaseToken { get; init; }
    public required TokenRange? Selector { get; init; }
    public required IReadOnlyList<Branch> Whens { get; init; }
    public required IReadOnlyList<Node>? ElseBody { get; init; }
}

public sealed record WhileNode : Node
{
    public required string? Label { get; init; }
    public required TokenRange Condition { get; init; }
    public required Token DoToken { get; init; }
    public required IReadOnlyList<Node> Body { get; init; }
    /// <summary>Offset of the closing <c>END</c> keyword in <c>END WHILE</c> (or <c>END LOOP</c> in Oracle mode).</summary>
    public required int EndStart { get; init; }
    /// <summary>True for MariaDB <c>SQL_MODE=ORACLE</c> syntax <c>WHILE cond LOOP ... END LOOP</c>.</summary>
    public bool UsesLoopKeyword { get; init; }
}

public sealed record RepeatNode : Node
{
    public required string? Label { get; init; }
    public required IReadOnlyList<Node> Body { get; init; }
    public required Token UntilToken { get; init; }
    public required TokenRange Condition { get; init; }
}

public sealed record LoopNode : Node
{
    public required string? Label { get; init; }
    public required IReadOnlyList<Node> Body { get; init; }
}

/// <summary>MariaDB <c>FOR var IN [REVERSE] range|cursor|(SELECT...) DO ... END FOR</c> (and Oracle-mode <c>FOR ... LOOP ... END LOOP</c>).</summary>
public sealed record ForNode : Node
{
    public required string? Label { get; init; }
    public required string LoopVariable { get; init; }
    public required TokenRange HeaderRange { get; init; }
    public required Token DoToken { get; init; }
    public required IReadOnlyList<Node> Body { get; init; }
    public required int EndStart { get; init; }
    public bool UsesLoopKeyword { get; init; }
}

/// <summary>A token range [First, Last] that holds an expression or condition.</summary>
public sealed record TokenRange(Token First, Token Last, int FirstIndex, int LastIndex)
{
    public int Start => First.Start;
    public int End => Last.End;
    public int Line => First.Line;
}

/// <summary>The parsed body of a routine, without the routine header.</summary>
/// <param name="Root">The compound statement, or the single statement, that makes up the body.</param>
/// <param name="Tokens">All tokens of <paramref name="Source"/>, ending with an end token.</param>
/// <param name="Source">The text that was parsed; node offsets point into it.</param>
public sealed record RoutineBody(Node Root, IReadOnlyList<Token> Tokens, string Source)
{
    /// <summary>Offset just past the body's last token.</summary>
    public int End => Root.End;

    /// <summary>The original text of a token range, from the start of its first token to the end of its last.</summary>
    public string Slice(int start, int end) => Source[start..end];
}

/// <summary>
/// Parses the body of a stored routine into its compound statements. It only models the
/// structure that matters for instrumentation: where the simple statements are, which
/// blocks declare which variables, and where handlers are. Expressions are kept as token
/// ranges and are not interpreted.
/// </summary>
public sealed class SqlParser
{
    private static readonly string[] LabelTargets = ["LOOP", "WHILE", "REPEAT", "BEGIN", "FOR"];

    private readonly string _text;
    private readonly IReadOnlyList<Token> _tokens;
    private readonly bool _oracleMode;
    private int _index;

    private SqlParser(string text, IReadOnlyList<Token> tokens, bool oracleMode)
    {
        _text = text;
        _tokens = tokens;
        _oracleMode = oracleMode;
    }

    /// <summary>
    /// Parses <paramref name="text"/> as a routine body, which must be either a compound
    /// statement or a single simple statement. The flags say which sql_mode the text is
    /// read under; see <see cref="SqlLexer.Tokenize"/>.
    /// </summary>
    public static RoutineBody ParseBody(string text, bool noBackslashEscapes = false, bool ansiQuotes = false, bool oracleMode = false)
    {
        var tokens = SqlLexer.Tokenize(text, noBackslashEscapes, ansiQuotes);
        var parser = new SqlParser(text, tokens, oracleMode);
        var root = parser.ParseRoutineBody();
        parser.SkipSemicolons();
        if (!parser.AtEnd) throw parser.Error("Unexpected text after the end of the routine body");
        return new RoutineBody(root, tokens, text);
    }

    // ------------------------------------------------------------ token access

    private Token Current => _tokens[_index];

    private bool AtEnd => Current.Kind == TokenKind.End;

    /// <summary>The token <paramref name="offset"/> places ahead, clamped to the end token.</summary>
    private Token Peek(int offset) => _tokens[Math.Min(_index + offset, _tokens.Count - 1)];

    private Token Take()
    {
        var token = Current;
        if (!AtEnd) _index++;
        return token;
    }

    private bool TryTakeWord(string word)
    {
        if (!Current.Is(word)) return false;
        _index++;
        return true;
    }

    private bool TryTakeSymbol(string symbol)
    {
        if (!Current.IsSymbol(symbol)) return false;
        _index++;
        return true;
    }

    private void SkipSemicolons()
    {
        while (TryTakeSymbol(";")) { }
    }

    /// <summary>
    /// Ends the current node at the last consumed token. The semicolon after a construct
    /// is left to the statement list, which owns statement terminators.
    /// </summary>
    private int EndHere() => _tokens[_index - 1].End;

    private SqlParseException Error(string message) => new(message, Current.Line, Current.Start);

    private void ExpectWord(string word)
    {
        if (!TryTakeWord(word)) throw Error($"Expected {word}");
    }

    private void ExpectSemicolon()
    {
        if (!TryTakeSymbol(";")) throw Error("Expected ';'");
    }

    /// <summary>
    /// Consumes an expression up to (not including) one of the keywords, which must appear
    /// outside parentheses and outside CASE ... END expressions.
    /// </summary>
    private TokenRange ScanUntil(params string[] terminators)
    {
        var firstIndex = _index;
        var first = Current;
        Token? last = null;
        var lastIndex = -1;
        var parentheses = 0;
        var cases = 0;
        while (true)
        {
            if (AtEnd) throw new SqlParseException($"Expected {string.Join(" or ", terminators)} before the end of the routine body", first.Line, first.Start);
            if (parentheses == 0 && cases == 0 && Current.IsAny(terminators)) break;

            if (Current.IsSymbol("(")) parentheses++;
            else if (Current.IsSymbol(")"))
            {
                if (parentheses == 0) throw Error("Unbalanced parentheses in an expression");
                parentheses--;
            }
            else if (Current.Is("CASE")) cases++;
            else if (Current.Is("END"))
            {
                if (cases == 0) throw Error("Unexpected END inside an expression");
                cases--;
            }
            lastIndex = _index;
            last = Take();
        }

        if (last is null) throw Error($"Expected an expression before {string.Join(" or ", terminators)}");
        return new TokenRange(first, last, firstIndex, lastIndex);
    }

    // ------------------------------------------------------------ routine body

    private Node ParseRoutineBody()
    {
        // MariaDB SQL_MODE=ORACLE: `IS|AS <decls> BEGIN ... [EXCEPTION ...] END [name]`
        if (_oracleMode && Current.IsAny("IS", "AS"))
        {
            Take();
            return ParseOracleHeaderAndBlock();
        }
        if (_oracleMode && Current.Is("DECLARE"))
        {
            Take();
            return ParseOracleHeaderAndBlock();
        }

        var label = TryTakeLabel();
        if (Current.Is("BEGIN") && !IsBeginTransaction()) return ParseBlock(label?.Name);
        if (label is not null) throw Error("A label can only precede BEGIN, LOOP, WHILE, REPEAT or FOR");
        if (Current.IsAny("IF", "CASE", "WHILE", "REPEAT", "LOOP", "FOR", "DECLARE"))
            throw Error("The routine body must be a compound statement (BEGIN ... END)");
        return ParseSimple(allowEnd: true);
    }

    private BlockNode ParseOracleHeaderAndBlock()
    {
        var startToken = Current;
        var variables = new List<VariableDeclaration>();
        while (!AtEnd && !Current.Is("BEGIN"))
        {
            ParseOracleDeclaration(variables);
        }
        var block = ParseBlock(label: null, predeclared: variables);
        return block with { Start = startToken.Start, Line = startToken.Line };
    }

    private void ParseOracleDeclaration(List<VariableDeclaration> variables)
    {
        if (Current.Is("CURSOR"))
        {
            // CURSOR cur_name [(params)] IS SELECT ...;
            Take();
            ParseSimple();
            ExpectSemicolon();
            return;
        }
        if (Current.IsAny("PROCEDURE", "FUNCTION"))
        {
            // Nested Oracle-mode subprogram header/body skipped up to matching END;
            Take();
            var depth = 0;
            while (!AtEnd)
            {
                if (Current.Is("BEGIN")) depth++;
                else if (Current.Is("END"))
                {
                    Take();
                    if (depth > 0) depth--;
                    if (Current.IsIdentifier) Take();
                    if (depth == 0)
                    {
                        TryTakeSymbol(";");
                        return;
                    }
                    continue;
                }
                Take();
            }
            return;
        }
        if (!Current.IsIdentifier) throw Error("Expected a declaration name before BEGIN");
        var declToken = Take();
        var name = declToken.IdentifierText;
        if (Current.Is("EXCEPTION"))
        {
            Take();
            ExpectSemicolon();
            return;
        }
        TryTakeWord("CONSTANT");

        var typeFirstIndex = _index;
        var parenDepth = 0;
        while (true)
        {
            if (AtEnd) throw Error("Expected ';' after the declaration");
            if (Current.IsSymbol(";") && parenDepth == 0) break;
            if (Current.IsSymbol("(")) parenDepth++;
            else if (Current.IsSymbol(")")) parenDepth--;
            else if (parenDepth == 0 && (Current.Is("DEFAULT") || Current.IsSymbol(":="))) break;
            Take();
        }
        if (_index == typeFirstIndex) throw Error("Expected a data type after the variable name");
        var typeName = _text[_tokens[typeFirstIndex].Start.._tokens[_index - 1].End];
        if (Current.Is("DEFAULT") || Current.IsSymbol(":=")) ParseSimple();
        ExpectSemicolon();
        variables.Add(new VariableDeclaration(name, typeName, declToken.Line));
    }

    private (string Name, Token Token)? TryTakeLabel()
    {
        if (AtEnd || !Current.IsIdentifier || !Peek(1).IsSymbol(":")) return null;
        var target = Peek(2);
        if (!target.IsAny(LabelTargets)) return null;
        var token = Current;
        var label = token.IdentifierText;
        _index += 2;
        return (label, token);
    }

    /// <summary>
    /// Consumes the label after END, if the construct was opened with one. MySQL lets the
    /// closing label be omitted; when it is written it must be the opening one.
    /// </summary>
    private void TakeMatchingLabel(string? label)
    {
        if (label is null) return;
        if (!Current.IsIdentifier) return;
        if (string.Equals(Current.IdentifierText, label, StringComparison.OrdinalIgnoreCase))
        {
            Take();
            return;
        }
        throw Error($"Expected the label {label} after END, found {Current.Text}");
    }

    // ------------------------------------------------------------ blocks and statements

    private BlockNode ParseBlock(string? label, List<VariableDeclaration>? predeclared = null)
    {
        var begin = Take();
        var variables = predeclared is not null ? new List<VariableDeclaration>(predeclared) : new List<VariableDeclaration>();
        var handlers = new List<HandlerDeclaration>();
        while (Current.Is("DECLARE")) ParseDeclaration(variables, handlers);
        var statements = ParseStatementList();
        if (_oracleMode && Current.Is("EXCEPTION"))
        {
            Take();
            while (Current.Is("WHEN"))
                handlers.Add(ParseOracleExceptionHandler());
        }
        var endToken = Current;
        ExpectWord("END");
        if (_oracleMode && label is null && Current.IsIdentifier)
        {
            // Oracle-mode routines may optionally repeat the routine name after END.
            Take();
        }
        else
        {
            TakeMatchingLabel(label);
        }
        var end = EndHere();
        return new BlockNode
        {
            Label = label,
            IsHandlerBody = false,
            Variables = variables,
            Handlers = handlers,
            Statements = statements,
            Start = begin.Start,
            End = end,
            Line = begin.Line,
            EndLine = endToken.Line,
            EndKeywordStart = endToken.Start,
        };
    }

    private HandlerDeclaration ParseOracleExceptionHandler()
    {
        var whenToken = Take();
        var conditions = new List<string>();
        do
        {
            var start = _index;
            while (!AtEnd && !Current.IsAny("OR", "THEN")) Take();
            if (_index == start) throw Error("Expected an exception name after WHEN");
            conditions.Add(_text[_tokens[start].Start.._tokens[_index - 1].End]);
        } while (TryTakeWord("OR"));

        ExpectWord("THEN");
        var bodyStmts = ParseStatementList();
        var first = bodyStmts.Count > 0 ? bodyStmts[0] : null;
        var last = bodyStmts.Count > 0 ? bodyStmts[^1] : null;
        var body = new BlockNode
        {
            Label = null,
            IsHandlerBody = true,
            Variables = [],
            Handlers = [],
            Statements = bodyStmts,
            Start = first?.Start ?? whenToken.Start,
            End = last?.End ?? whenToken.End,
            Line = first?.Line ?? whenToken.Line,
            EndLine = last?.Line ?? whenToken.Line,
            EndKeywordStart = last?.End ?? whenToken.End,
        };
        return new HandlerDeclaration
        {
            IsExit = true,
            Conditions = conditions,
            Body = body,
            Start = whenToken.Start,
            End = body.End,
            Line = whenToken.Line,
        };
    }

    private List<Node> ParseStatementList()
    {
        var items = new List<Node>();
        while (true)
        {
            SkipSemicolons();
            if (IsListEnd()) return items;
            items.Add(ParseStatement());
            if (Current.IsSymbol(";")) Take();
            else if (!IsListEnd()) throw Error("Expected ';' after the statement");
        }
    }

    private bool IsListEnd() =>
        AtEnd || Current.IsAny("END", "ELSE", "ELSEIF", "ELSIF", "WHEN", "UNTIL")
        || (_oracleMode && Current.Is("EXCEPTION"));

    private Node ParseStatement()
    {
        var label = TryTakeLabel();
        if (Current.Is("BEGIN") && !IsBeginTransaction()) return ParseBlock(label?.Name);
        if (_oracleMode && Current.Is("DECLARE"))
        {
            Take();
            return ParseOracleHeaderAndBlock();
        }
        if (label is not null && !Current.IsAny("LOOP", "WHILE", "REPEAT", "FOR"))
            throw Error("A label can only precede BEGIN, LOOP, WHILE, REPEAT or FOR");

        if (Current.Is("IF")) return ParseIf();
        if (Current.Is("CASE")) return ParseCase();
        if (Current.Is("WHILE")) return ParseWhile(label?.Name, label?.Token);
        if (Current.Is("REPEAT")) return ParseRepeat(label?.Name);
        if (Current.Is("LOOP")) return ParseLoop(label?.Name);
        if (Current.Is("FOR")) return ParseFor(label?.Name, label?.Token);
        if (Current.Is("DECLARE")) throw Error("DECLARE is only allowed at the beginning of a block");
        return ParseSimple(allowEnd: false);
    }

    /// <summary>BEGIN WORK and BEGIN TRANSACTION start a transaction; BEGIN ... END is a block.</summary>
    private bool IsBeginTransaction() => Peek(1).IsSymbol(";") || Peek(1).IsAny("WORK", "TRANSACTION");

    /// <summary>
    /// Collects the tokens of one statement up to its semicolon. A routine body that is a
    /// single statement may end without one.
    /// </summary>
    private SimpleStatement ParseSimple(bool allowEnd = false)
    {
        var firstIndex = _index;
        var first = Current;
        var parentheses = 0;
        while (true)
        {
            if (AtEnd)
            {
                if (allowEnd) break;
                throw new SqlParseException("Statement is not terminated with ';'", first.Line, first.Start);
            }
            if (Current.IsSymbol(";") && parentheses == 0) break;
            if (Current.IsSymbol("(")) parentheses++;
            else if (Current.IsSymbol(")"))
            {
                if (parentheses == 0) throw Error("Unbalanced parentheses in a statement");
                parentheses--;
            }
            Take();
        }
        var lastIndex = _index - 1;
        if (lastIndex < firstIndex) throw Error("Expected a statement");
        var last = _tokens[lastIndex];
        return new SimpleStatement
        {
            FirstToken = firstIndex,
            LastToken = lastIndex,
            Start = first.Start,
            End = last.End,
            Line = first.Line,
            EndLine = last.Line,
        };
    }

    // ------------------------------------------------------------ declarations

    private void ParseDeclaration(List<VariableDeclaration> variables, List<HandlerDeclaration> handlers)
    {
        var declaration = Take();
        if (Current.IsAny("CONTINUE", "EXIT"))
        {
            handlers.Add(ParseHandler(declaration));
            return;
        }

        if (!Current.IsIdentifier) throw Error("Expected a name after DECLARE");
        var names = new List<string> { Take().IdentifierText };

        if (TryTakeWord("CURSOR"))
        {
            ExpectWord("FOR");
            ParseSimple();
            ExpectSemicolon();
            return;
        }

        if (TryTakeWord("CONDITION"))
        {
            ExpectWord("FOR");
            ParseSimple();
            ExpectSemicolon();
            return;
        }

        while (TryTakeSymbol(","))
        {
            if (!Current.IsIdentifier) throw Error("Expected a variable name");
            names.Add(Take().IdentifierText);
        }

        var typeFirstIndex = _index;
        var depth = 0;
        while (true)
        {
            if (AtEnd) throw Error("Expected ';' after the declaration");
            if (Current.IsSymbol(";") && depth == 0) break;
            if (Current.IsSymbol("(")) depth++;
            else if (Current.IsSymbol(")")) depth--;
            else if (depth == 0 && (Current.Is("DEFAULT") || Current.IsSymbol(":="))) break;
            Take();
        }
        if (_index == typeFirstIndex) throw Error("Expected a data type after the variable name");
        var typeName = _text[_tokens[typeFirstIndex].Start.._tokens[_index - 1].End];

        if (Current.Is("DEFAULT") || Current.IsSymbol(":=")) ParseSimple();
        ExpectSemicolon();
        foreach (var name in names) variables.Add(new VariableDeclaration(name, typeName, declaration.Line));
    }

    private HandlerDeclaration ParseHandler(Token declaration)
    {
        var isExit = Take().Is("EXIT");
        ExpectWord("HANDLER");
        ExpectWord("FOR");

        var conditions = new List<string>();
        do
        {
            var conditionStart = _index;
            ParseConditionValue();
            conditions.Add(_text[_tokens[conditionStart].Start.._tokens[_index - 1].End]);
        } while (TryTakeSymbol(","));

        // A handler body can be any single MySQL statement: a BEGIN ... END block (with or
        // without label), a compound control-flow statement (IF / CASE / WHILE / REPEAT / LOOP / FOR),
        // or a single simple statement.
        var label = TryTakeLabel();
        Node body;
        if (Current.Is("BEGIN") && !IsBeginTransaction())
        {
            body = ParseBlock(label?.Name) with { IsHandlerBody = true };
            TryTakeSymbol(";");
        }
        else if (Current.Is("IF"))
        {
            if (label is not null) throw Error("A label can only precede BEGIN, LOOP, WHILE, REPEAT or FOR");
            body = ParseIf();
            ExpectSemicolon();
        }
        else if (Current.Is("CASE"))
        {
            if (label is not null) throw Error("A label can only precede BEGIN, LOOP, WHILE, REPEAT or FOR");
            body = ParseCase();
            ExpectSemicolon();
        }
        else if (Current.Is("WHILE"))
        {
            body = ParseWhile(label?.Name, label?.Token);
            ExpectSemicolon();
        }
        else if (Current.Is("REPEAT"))
        {
            body = ParseRepeat(label?.Name);
            ExpectSemicolon();
        }
        else if (Current.Is("LOOP"))
        {
            body = ParseLoop(label?.Name);
            ExpectSemicolon();
        }
        else if (Current.Is("FOR"))
        {
            body = ParseFor(label?.Name, label?.Token);
            ExpectSemicolon();
        }
        else
        {
            if (label is not null) throw Error("A label can only precede BEGIN, LOOP, WHILE, REPEAT or FOR");
            body = ParseSimple();
            ExpectSemicolon();
        }

        return new HandlerDeclaration
        {
            IsExit = isExit,
            Conditions = conditions,
            Body = body,
            Start = declaration.Start,
            End = body.End,
            Line = declaration.Line,
        };
    }

    private void ParseConditionValue()
    {
        if (TryTakeWord("SQLSTATE"))
        {
            TryTakeWord("VALUE");
            if (Current.Kind != TokenKind.String) throw Error("Expected an SQLSTATE literal");
            Take();
            return;
        }
        if (Current.IsAny("SQLWARNING", "SQLEXCEPTION", "NOT"))
        {
            Take();
            if (Current.Is("FOUND")) Take();
            return;
        }
        if (Current.Kind is TokenKind.Number || Current.IsIdentifier)
        {
            Take();
            return;
        }
        throw Error("Expected a condition after HANDLER FOR");
    }

    // ------------------------------------------------------------ control flow

    private IfNode ParseIf()
    {
        var first = Take();
        var keyword = first;
        var branches = new List<Branch>();
        while (true)
        {
            var condition = ScanUntil("THEN");
            var thenToken = Take();
            branches.Add(new Branch(keyword, condition, thenToken, ParseStatementList()));
            if (!Current.IsAny("ELSEIF", "ELSIF")) break;
            keyword = Take();
        }
        List<Node>? elseBody = TryTakeWord("ELSE") ? ParseStatementList() : null;
        var endStart = Current.Start;
        ExpectWord("END");
        ExpectWord("IF");
        var end = EndHere();
        return new IfNode
        {
            Branches = branches,
            ElseBody = elseBody,
            EndStart = endStart,
            Start = first.Start,
            End = end,
            Line = first.Line,
        };
    }

    private CaseNode ParseCase()
    {
        var first = Take();
        TokenRange? selector = Current.Is("WHEN") ? null : ScanUntil("WHEN");
        var whens = new List<Branch>();
        while (Current.Is("WHEN"))
        {
            var whenToken = Take();
            var condition = ScanUntil("THEN");
            var thenToken = Take();
            whens.Add(new Branch(whenToken, condition, thenToken, ParseStatementList()));
        }
        if (whens.Count == 0) throw Error("Expected WHEN in a CASE statement");
        List<Node>? elseBody = TryTakeWord("ELSE") ? ParseStatementList() : null;
        ExpectWord("END");
        ExpectWord("CASE");
        var end = EndHere();
        return new CaseNode
        {
            CaseToken = first,
            Selector = selector,
            Whens = whens,
            ElseBody = elseBody,
            Start = first.Start,
            End = end,
            Line = first.Line,
        };
    }

    private WhileNode ParseWhile(string? label, Token? labelToken)
    {
        var first = Take();
        var condition = _oracleMode ? ScanUntil("DO", "LOOP") : ScanUntil("DO");
        var doToken = Take();
        var usesLoop = doToken.Is("LOOP");
        var body = ParseStatementList();
        var endStart = Current.Start;
        ExpectWord("END");
        ExpectWord(usesLoop ? "LOOP" : "WHILE");
        TakeMatchingLabel(label);
        var end = EndHere();
        return new WhileNode
        {
            Label = label,
            Condition = condition,
            DoToken = doToken,
            Body = body,
            EndStart = endStart,
            UsesLoopKeyword = usesLoop,
            Start = labelToken?.Start ?? first.Start,
            End = end,
            Line = first.Line,
        };
    }

    private RepeatNode ParseRepeat(string? label)
    {
        var first = Take();
        var body = ParseStatementList();
        var untilToken = Current;
        ExpectWord("UNTIL");
        var condition = ScanUntil("END");
        ExpectWord("END");
        ExpectWord("REPEAT");
        TakeMatchingLabel(label);
        var end = EndHere();
        return new RepeatNode
        {
            Label = label,
            Body = body,
            UntilToken = untilToken,
            Condition = condition,
            Start = first.Start,
            End = end,
            Line = first.Line,
        };
    }

    private LoopNode ParseLoop(string? label)
    {
        var first = Take();
        var body = ParseStatementList();
        ExpectWord("END");
        ExpectWord("LOOP");
        TakeMatchingLabel(label);
        var end = EndHere();
        return new LoopNode { Label = label, Body = body, Start = first.Start, End = end, Line = first.Line };
    }

    private ForNode ParseFor(string? label, Token? labelToken)
    {
        var first = Take();
        if (!Current.IsIdentifier) throw Error("Expected a loop variable name after FOR");
        var loopVar = Take().IdentifierText;
        ExpectWord("IN");
        var headerRange = _oracleMode ? ScanUntil("DO", "LOOP") : ScanUntil("DO");
        var doToken = Take();
        var usesLoop = doToken.Is("LOOP");
        var body = ParseStatementList();
        var endStart = Current.Start;
        ExpectWord("END");
        ExpectWord(usesLoop ? "LOOP" : "FOR");
        TakeMatchingLabel(label);
        var end = EndHere();
        return new ForNode
        {
            Label = label,
            LoopVariable = loopVar,
            HeaderRange = headerRange,
            DoToken = doToken,
            Body = body,
            EndStart = endStart,
            UsesLoopKeyword = usesLoop,
            Start = labelToken?.Start ?? first.Start,
            End = end,
            Line = first.Line,
        };
    }
}
