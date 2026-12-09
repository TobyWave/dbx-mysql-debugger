namespace DbxMySqlDebugger.Sql;

/// <summary>A parameter of the routine being analyzed.</summary>
/// <param name="IsInputOutput">Declared INOUT: it takes a value in and hands one back. OUT parameters hand one back only.</param>
public sealed record ParameterInfo(string Name, string TypeName, bool IsOutput, bool IsInputOutput = false);

/// <summary>A variable or parameter that a statement can refer to.</summary>
public sealed record VisibleVariable(string Name, string TypeName, bool IsParameter);

/// <summary>A MySQL user-defined session variable (<c>@name</c>) referenced in a routine body.</summary>
/// <param name="Name">Canonical display name, always starting with <c>@</c> (without quotes around the identifier when plain).</param>
/// <param name="SqlExpression">Exact SQL token text used to read or assign the variable (e.g. <c>@total</c> or <c>@`my var`</c>).</param>
public sealed record UserVariableRef(string Name, string SqlExpression);

/// <summary>What kind of debuggable point a <see cref="StatementInfo"/> represents.</summary>
public enum StatementKind
{
    Simple,
    IfBranch,
    WhileCondition,
    RepeatCondition,
    CaseHeader,
    ForHeader,
    RoutineExit,
}

/// <summary>A compound block whose statements share one block-level EXIT HANDLER FOR SQLEXCEPTION.</summary>
public sealed record BlockScopeInfo(
    BlockNode Block,
    int Depth,
    IReadOnlyList<VisibleVariable> Variables,
    bool IsSqlExceptionCaught);

/// <summary>One debuggable statement or control-flow condition of a routine, with what is in scope where it stands.</summary>
public sealed record StatementInfo(
    int Id,
    Node Node,
    IReadOnlyList<VisibleVariable> Variables,
    IReadOnlyList<HandlerDeclaration> Handlers,
    bool IsHandlerBody = false,
    bool IsSqlExceptionCaught = false,
    StatementKind Kind = StatementKind.Simple,
    int Line = 0,
    int EndLine = 0,
    int Start = 0,
    int End = 0,
    int BranchIndex = -1,
    bool UseBlockErrorHandler = false);

/// <summary>The structure of one routine body, ready to be instrumented.</summary>
public sealed class RoutineAnalysis
{
    public required RoutineBody Body { get; init; }
    public required IReadOnlyList<StatementInfo> Statements { get; init; }
    public required IReadOnlyList<VisibleVariable> TopLevelVariables { get; init; }

    /// <summary>Every variable of the routine, parameters first, wherever it is declared.</summary>
    public required IReadOnlyList<string> AllVariables { get; init; }

    /// <summary>Every non-reserved user variable (<c>@var</c>) referenced in the routine body, in order of first appearance.</summary>
    public IReadOnlyList<UserVariableRef> UserVariables { get; init; } = [];

    /// <summary>Compound blocks whose regular statements share a single block-level SQLEXCEPTION EXIT handler.</summary>
    public IReadOnlyList<BlockScopeInfo> ErrorBlocks { get; init; } = [];

    /// <summary>Non-block compound statements used directly as a handler body (must be wrapped in BEGIN..END).</summary>
    public IReadOnlyList<Node> CompoundHandlerBodies { get; init; } = [];

    /// <summary>The statement that starts on the given line, if any.</summary>
    public StatementInfo? FindByLine(int line) => Statements.FirstOrDefault(statement => statement.Line == line);
}

public static class RoutineAnalyzer
{
    /// <summary>
    /// Walks the parsed body and numbers its simple statements in source order, recording
    /// for each one the variables in scope (parameters first, an inner declaration hiding
    /// an outer one of the same name) and the handlers it sits in.
    /// </summary>
    public static RoutineAnalysis Analyze(RoutineBody body, IReadOnlyList<ParameterInfo> parameters, bool includeExitStop = false)
    {
        var statements = new List<StatementInfo>();
        var errorBlocks = new List<BlockScopeInfo>();
        var compoundHandlerBodies = new List<Node>();
        var scope = new List<VisibleVariable>();
        var declared = new List<string>(parameters.Select(parameter => parameter.Name));
        foreach (var parameter in parameters) Declare(scope, new VisibleVariable(parameter.Name, parameter.TypeName, true));

        List<VisibleVariable>? rootBlockScope = null;
        switch (body.Root)
        {
            case BlockNode block:
                rootBlockScope = WalkBlock(block, 0, scope, [], [], statements, errorBlocks, compoundHandlerBodies, declared);
                if (includeExitStop && block.Statements.Count > 0 && block.EndKeywordStart > 0 && block.EndLine > 0)
                {
                    AddControl(
                        block, StatementKind.RoutineExit,
                        block.EndLine, block.EndLine, block.EndKeywordStart, block.End, -1,
                        rootBlockScope, [], [], statements, useBlockErrorHandler: false);
                }
                break;
            case SimpleStatement single:
                Add(single, scope, [], [], statements, isHandlerBody: false, useBlockErrorHandler: false);
                break;
            default:
                throw new InvalidOperationException($"A routine body cannot be a {body.Root.GetType().Name}.");
        }

        return new RoutineAnalysis
        {
            Body = body,
            Statements = statements,
            TopLevelVariables = rootBlockScope ?? scope,
            AllVariables = declared.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            UserVariables = CollectUserVariables(body.Tokens),
            ErrorBlocks = errorBlocks,
            CompoundHandlerBodies = compoundHandlerBodies,
        };
    }

    private static IReadOnlyList<UserVariableRef> CollectUserVariables(IReadOnlyList<Token> tokens)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<UserVariableRef>();
        foreach (var token in tokens)
        {
            if (token.Kind != TokenKind.UserVariable || token.Text.Length <= 1) continue;
            var rawBody = token.Text[1..];
            var normalized = UnquoteUserVarBody(rawBody);
            if (string.IsNullOrEmpty(normalized)) continue;
            if (normalized.StartsWith(Instrumenter.ReservedPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            var name = "@" + normalized;
            if (seen.Add(name))
                result.Add(new UserVariableRef(name, token.Text));
        }
        return result;
    }

    private static string UnquoteUserVarBody(string body)
    {
        if (body.Length >= 2 && (body[0] is '`' or '\'' or '"') && body[^1] == body[0])
        {
            var q = body[0].ToString();
            return body[1..^1].Replace(q + q, q);
        }
        return body;
    }

    private static void Declare(List<VisibleVariable> scope, VisibleVariable variable)
    {
        // MySQL variable names are case-insensitive; the innermost declaration wins.
        scope.RemoveAll(existing => string.Equals(existing.Name, variable.Name, StringComparison.OrdinalIgnoreCase));
        scope.Add(variable);
    }

    private static bool IsSqlExceptionCaught(IReadOnlyList<HandlerDeclaration> activeHandlers) =>
        activeHandlers.Any(handler => handler.Conditions.Any(condition =>
            string.Equals(condition.Trim(), "SQLEXCEPTION", StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Whether an active CONTINUE handler could catch a runtime SQL error and resume execution
    /// on the very next statement of the same block. In that case each statement needs its own
    /// CONTINUE handler wrapper rather than a shared block-level EXIT handler.
    /// </summary>
    private static bool HasContinueErrorHandler(IReadOnlyList<HandlerDeclaration> activeHandlers) =>
        activeHandlers.Any(handler => !handler.IsExit && handler.Conditions.Any(condition =>
        {
            var normalized = condition.Trim();
            return !string.Equals(normalized, "NOT FOUND", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(normalized, "SQLWARNING", StringComparison.OrdinalIgnoreCase);
        }));

    private static List<VisibleVariable> WalkBlock(
        BlockNode block,
        int depth,
        List<VisibleVariable> outer,
        List<HandlerDeclaration> enclosingHandlers,
        List<HandlerDeclaration> activeHandlers,
        List<StatementInfo> statements,
        List<BlockScopeInfo> errorBlocks,
        List<Node> compoundHandlerBodies,
        List<string> declared)
    {
        var scope = new List<VisibleVariable>(outer);
        foreach (var variable in block.Variables)
        {
            Declare(scope, new VisibleVariable(variable.Name, variable.TypeName, false));
            declared.Add(variable.Name);
        }

        // Handlers come before the block's statements in the source, so their bodies are
        // visited first to keep statement ids in source order. In MySQL, a handler declared
        // in a block does NOT catch errors raised inside any handler of that same block,
        // only errors from outer active handlers; whereas the block's regular statements
        // ARE covered by this block's handlers plus all outer active handlers.
        foreach (var handler in block.Handlers)
        {
            var nestedEnclosing = new List<HandlerDeclaration>(enclosingHandlers) { handler };
            if (handler.Body is BlockNode handlerBlock)
            {
                WalkBlock(handlerBlock, depth + 1, scope, nestedEnclosing, activeHandlers, statements, errorBlocks, compoundHandlerBodies, declared);
            }
            else if (handler.Body is SimpleStatement simpleHandler)
            {
                Add(simpleHandler, scope, nestedEnclosing, activeHandlers, statements, isHandlerBody: true, useBlockErrorHandler: false);
            }
            else
            {
                compoundHandlerBodies.Add(handler.Body);
                WalkStatement(handler.Body, depth + 1, scope, nestedEnclosing, activeHandlers, statements, errorBlocks, compoundHandlerBodies, declared, useBlockErrorHandler: false);
            }
        }

        var bodyActive = block.Handlers.Count == 0
            ? activeHandlers
            : [.. activeHandlers, .. block.Handlers];
        var useBlockErrorHandler = block.Statements.Count > 0 && !HasContinueErrorHandler(bodyActive);
        if (useBlockErrorHandler)
        {
            errorBlocks.Add(new BlockScopeInfo(block, depth, scope.ToArray(), IsSqlExceptionCaught(bodyActive)));
        }

        foreach (var statement in block.Statements)
            WalkStatement(statement, depth, scope, enclosingHandlers, bodyActive, statements, errorBlocks, compoundHandlerBodies, declared, useBlockErrorHandler);

        return scope;
    }

    private static void WalkStatement(
        Node node,
        int depth,
        List<VisibleVariable> scope,
        List<HandlerDeclaration> enclosingHandlers,
        List<HandlerDeclaration> activeHandlers,
        List<StatementInfo> statements,
        List<BlockScopeInfo> errorBlocks,
        List<Node> compoundHandlerBodies,
        List<string> declared,
        bool useBlockErrorHandler)
    {
        switch (node)
        {
            case SimpleStatement simple:
                Add(simple, scope, enclosingHandlers, activeHandlers, statements, isHandlerBody: false, useBlockErrorHandler);
                break;
            case BlockNode block:
                WalkBlock(block, depth + 1, scope, enclosingHandlers, activeHandlers, statements, errorBlocks, compoundHandlerBodies, declared);
                break;
            case IfNode ifNode:
                for (var i = 0; i < ifNode.Branches.Count; i++)
                {
                    var branch = ifNode.Branches[i];
                    AddControl(
                        ifNode, StatementKind.IfBranch,
                        branch.Keyword.Line, branch.ThenToken.Line, branch.Keyword.Start, branch.ThenToken.End, i,
                        scope, enclosingHandlers, activeHandlers, statements, useBlockErrorHandler);
                    WalkList(branch.Body, depth, scope, enclosingHandlers, activeHandlers, statements, errorBlocks, compoundHandlerBodies, declared, useBlockErrorHandler);
                }
                if (ifNode.ElseBody is { } elseBody)
                    WalkList(elseBody, depth, scope, enclosingHandlers, activeHandlers, statements, errorBlocks, compoundHandlerBodies, declared, useBlockErrorHandler);
                break;
            case CaseNode caseNode:
                AddControl(
                    caseNode, StatementKind.CaseHeader,
                    caseNode.CaseToken.Line, caseNode.Selector?.Last.Line ?? caseNode.CaseToken.Line,
                    caseNode.Start, caseNode.Selector?.End ?? caseNode.CaseToken.End, -1,
                    scope, enclosingHandlers, activeHandlers, statements, useBlockErrorHandler);
                foreach (var when in caseNode.Whens)
                    WalkList(when.Body, depth, scope, enclosingHandlers, activeHandlers, statements, errorBlocks, compoundHandlerBodies, declared, useBlockErrorHandler);
                if (caseNode.ElseBody is { } caseElse)
                    WalkList(caseElse, depth, scope, enclosingHandlers, activeHandlers, statements, errorBlocks, compoundHandlerBodies, declared, useBlockErrorHandler);
                break;
            case WhileNode whileNode:
                AddControl(
                    whileNode, StatementKind.WhileCondition,
                    whileNode.Line, whileNode.DoToken.Line, whileNode.Start, whileNode.DoToken.End, -1,
                    scope, enclosingHandlers, activeHandlers, statements, useBlockErrorHandler);
                WalkList(whileNode.Body, depth, scope, enclosingHandlers, activeHandlers, statements, errorBlocks, compoundHandlerBodies, declared, useBlockErrorHandler);
                break;
            case RepeatNode repeatNode:
                WalkList(repeatNode.Body, depth, scope, enclosingHandlers, activeHandlers, statements, errorBlocks, compoundHandlerBodies, declared, useBlockErrorHandler);
                AddControl(
                    repeatNode, StatementKind.RepeatCondition,
                    repeatNode.UntilToken.Line, repeatNode.Condition.Last.Line, repeatNode.UntilToken.Start, repeatNode.Condition.End, -1,
                    scope, enclosingHandlers, activeHandlers, statements, useBlockErrorHandler);
                break;
            case LoopNode loopNode:
                WalkList(loopNode.Body, depth, scope, enclosingHandlers, activeHandlers, statements, errorBlocks, compoundHandlerBodies, declared, useBlockErrorHandler);
                break;
            case ForNode forNode:
                AddControl(
                    forNode, StatementKind.ForHeader,
                    forNode.Line, forNode.DoToken.Line, forNode.Start, forNode.DoToken.End, -1,
                    scope, enclosingHandlers, activeHandlers, statements, useBlockErrorHandler);
                var forScope = new List<VisibleVariable>(scope);
                Declare(forScope, new VisibleVariable(forNode.LoopVariable, "FOR", false));
                declared.Add(forNode.LoopVariable);
                WalkList(forNode.Body, depth, forScope, enclosingHandlers, activeHandlers, statements, errorBlocks, compoundHandlerBodies, declared, useBlockErrorHandler);
                break;
            default:
                throw new InvalidOperationException($"Unknown node {node.GetType().Name}.");
        }
    }

    private static void WalkList(
        IReadOnlyList<Node> items,
        int depth,
        List<VisibleVariable> scope,
        List<HandlerDeclaration> enclosingHandlers,
        List<HandlerDeclaration> activeHandlers,
        List<StatementInfo> statements,
        List<BlockScopeInfo> errorBlocks,
        List<Node> compoundHandlerBodies,
        List<string> declared,
        bool useBlockErrorHandler)
    {
        foreach (var item in items)
            WalkStatement(item, depth, scope, enclosingHandlers, activeHandlers, statements, errorBlocks, compoundHandlerBodies, declared, useBlockErrorHandler);
    }

    private static void Add(
        SimpleStatement node,
        List<VisibleVariable> scope,
        List<HandlerDeclaration> enclosingHandlers,
        List<HandlerDeclaration> activeHandlers,
        List<StatementInfo> statements,
        bool isHandlerBody = false,
        bool useBlockErrorHandler = false)
    {
        var caught = IsSqlExceptionCaught(activeHandlers);
        statements.Add(new StatementInfo(
            statements.Count, node, scope.ToArray(), enclosingHandlers.ToArray(), isHandlerBody, caught,
            StatementKind.Simple, node.Line, node.EndLine, node.Start, node.End, -1, useBlockErrorHandler));
    }

    private static void AddControl(
        Node node,
        StatementKind kind,
        int line,
        int endLine,
        int start,
        int end,
        int branchIndex,
        List<VisibleVariable> scope,
        List<HandlerDeclaration> enclosingHandlers,
        List<HandlerDeclaration> activeHandlers,
        List<StatementInfo> statements,
        bool useBlockErrorHandler = false)
    {
        var caught = IsSqlExceptionCaught(activeHandlers);
        statements.Add(new StatementInfo(
            statements.Count, node, scope.ToArray(), enclosingHandlers.ToArray(), false, caught,
            kind, line, endLine, start, end, branchIndex, useBlockErrorHandler));
    }
}
