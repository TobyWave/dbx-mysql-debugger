using System.Text;
using DbxMySqlDebugger.Sql;

namespace DbxMySqlDebugger.Tests;

/// <summary>
/// Renders a parsed routine body as an indented outline, so tests can state the whole
/// structure of a routine in one readable string. Code that the instrumentation generated
/// is left out, which makes the outline of an instrumented routine comparable with the
/// outline of its original.
/// </summary>
internal sealed class Outline
{
    private readonly RoutineAnalysis _analysis;
    private readonly StringBuilder _text = new();

    private Outline(RoutineAnalysis analysis) => _analysis = analysis;

    public static string Of(string source, params (string Name, string Type)[] parameters)
    {
        var analysis = RoutineAnalyzer.Analyze(
            SqlParser.ParseBody(source),
            parameters.Select(parameter => new ParameterInfo(parameter.Name, parameter.Type, false)).ToArray());
        var outline = new Outline(analysis);
        outline.Walk(analysis.Body.Root, 0);
        return outline._text.ToString().TrimEnd('\n');
    }

    private void Line(int indent, string content) => _text.Append(' ', indent * 2).Append(content).Append('\n');

    private void Walk(Node node, int indent)
    {
        switch (node)
        {
            case SimpleStatement simple when IsVisible(simple):
                var statement = _analysis.Statements.First(item => item.Node == simple);
                var variables = string.Join(" ", statement.Variables.Select(variable => variable.Name));
                var handlers = statement.Handlers.Count == 0 ? "" : $" in {statement.Handlers.Count} handler(s)";
                Line(indent, $"STMT {statement.Id} [{variables}]{handlers} {Compact(Text(simple.Start, simple.End))}");
                break;

            case BlockNode wrapper when IsGeneratedBlock(wrapper):
                // Generated blocks are transparent: only what the user wrote inside matters.
                foreach (var item in Visible(wrapper.Statements)) Walk(item, indent);
                break;

            case BlockNode block:
                Line(indent, block.Label is null ? "BLOCK" : $"BLOCK {block.Label}");
                foreach (var variable in block.Variables) Line(indent + 1, $"VAR {variable.Name} {variable.TypeName}");
                foreach (var handler in block.Handlers)
                {
                    Line(indent + 1, $"HANDLER {(handler.IsExit ? "EXIT" : "CONTINUE")} {string.Join(", ", handler.Conditions)}");
                    WalkHandlerBody(handler.Body, indent + 2);
                }
                foreach (var item in Visible(block.Statements)) Walk(item, indent + 1);
                break;

            case IfNode ifNode when IsVisible(ifNode):
                Line(indent, "IF");
                foreach (var branch in ifNode.Branches)
                {
                    Line(indent + 1, Expression(branch.Condition!));
                    foreach (var item in Visible(branch.Body)) Walk(item, indent + 2);
                }
                if (ifNode.ElseBody is { } elseBody)
                {
                    Line(indent + 1, "ELSE");
                    foreach (var item in Visible(elseBody)) Walk(item, indent + 2);
                }
                break;

            case CaseNode caseNode when IsVisible(caseNode):
                Line(indent, caseNode.Selector is null ? "CASE" : $"CASE {Expression(caseNode.Selector)}");
                foreach (var when in caseNode.Whens)
                {
                    Line(indent + 1, $"WHEN {Expression(when.Condition!)}");
                    foreach (var item in Visible(when.Body)) Walk(item, indent + 2);
                }
                if (caseNode.ElseBody is { } caseElse)
                {
                    Line(indent + 1, "ELSE");
                    foreach (var item in Visible(caseElse)) Walk(item, indent + 2);
                }
                break;

            case WhileNode whileNode when IsVisible(whileNode):
                Line(indent, $"WHILE{Label(whileNode.Label)} {Expression(whileNode.Condition)}");
                foreach (var item in Visible(whileNode.Body)) Walk(item, indent + 1);
                break;

            case RepeatNode repeatNode when IsVisible(repeatNode):
                Line(indent, $"REPEAT{Label(repeatNode.Label)}");
                foreach (var item in Visible(repeatNode.Body)) Walk(item, indent + 1);
                Line(indent + 1, $"UNTIL {Expression(repeatNode.Condition)}");
                break;

            case LoopNode loopNode when IsVisible(loopNode):
                Line(indent, $"LOOP{Label(loopNode.Label)}");
                foreach (var item in Visible(loopNode.Body)) Walk(item, indent + 1);
                break;

            case ForNode forNode when IsVisible(forNode):
                Line(indent, $"FOR{Label(forNode.Label)} {forNode.LoopVariable} IN {Expression(forNode.HeaderRange)}");
                foreach (var item in Visible(forNode.Body)) Walk(item, indent + 1);
                break;
        }
    }

    /// <summary>
    /// A handler body that was a single statement is wrapped in a block by the
    /// instrumentation; that block holds nothing of the user's except the statement, so it
    /// is not printed. A block the user wrote keeps its BLOCK line.
    /// </summary>
    private void WalkHandlerBody(Node body, int indent)
    {
        if (body is BlockNode wrapper && IsHandlerWrapper(wrapper))
        {
            foreach (var item in Visible(wrapper.Statements)) Walk(item, indent);
        }
        else
        {
            Walk(body, indent);
        }
    }

    /// <summary>
    /// The instrumentation's handler wrapper has no declarations and three statements:
    /// the combined guarded check/pause, the statement error wrapper and the counter snapshot.
    /// A block the user wrote has a different shape once it is instrumented.
    /// </summary>
    private bool IsHandlerWrapper(BlockNode wrapper) =>
        wrapper.Label is null && wrapper.Variables.Count == 0 && wrapper.Handlers.Count == 0
        && wrapper.Statements.Count == 3
        && wrapper.Statements[0] is BlockNode first && IsGeneratedBlock(first) && first.Handlers.Count == 1
        && wrapper.Statements[1] is BlockNode statement && IsGeneratedBlock(statement)
        && wrapper.Statements[2] is SimpleStatement snapshot && Text(snapshot.Start, snapshot.End).StartsWith("SET @__dbx_dbg_rc := ROW_COUNT()", StringComparison.Ordinal);

    private IEnumerable<Node> Visible(IReadOnlyList<Node> items) => items.Where(IsVisible);

    private bool IsVisible(Node node) => node switch
    {
        SimpleStatement simple => !IsGenerated(simple),
        BlockNode block => Visible(block.Statements).Any(),
        IfNode ifNode => ifNode.Branches.Any(branch => Visible(branch.Body).Any()) || ifNode.ElseBody is { } elseBody && Visible(elseBody).Any(),
        CaseNode caseNode => caseNode.Whens.Any(when => Visible(when.Body).Any()) || caseNode.ElseBody is { } caseElse && Visible(caseElse).Any(),
        WhileNode whileNode => Visible(whileNode.Body).Any(),
        RepeatNode repeatNode => Visible(repeatNode.Body).Any(),
        LoopNode loopNode => Visible(loopNode.Body).Any(),
        _ => true,
    };

    private bool IsGenerated(SimpleStatement statement)
    {
        var text = Text(statement.Start, statement.End).TrimStart();
        if (text.StartsWith("CALL `", StringComparison.Ordinal)) return true;
        if (text.StartsWith("SET @__dbx_dbg_", StringComparison.Ordinal)) return true;
        if (text.StartsWith("SET `__dbx_dbg_", StringComparison.Ordinal)) return true;
        if (text.EndsWith(":= @__dbx_dbg_ovv", StringComparison.Ordinal)) return true;

        // RESIGNAL and GET DIAGNOSTICS are the instrumentation's only when they sit in its
        // own error handler; a user's handler keeps those statements.
        var enclosing = _analysis.Statements.First(item => item.Node == statement).Handlers;
        if (enclosing.Count > 0 && IsGeneratedErrorHandler(enclosing[^1]))
        {
            return text.StartsWith("RESIGNAL", StringComparison.Ordinal) || text.StartsWith("GET DIAGNOSTICS", StringComparison.Ordinal);
        }
        return false;
    }

    private bool IsGeneratedErrorHandler(HandlerDeclaration handler) =>
        handler.Conditions.Count == 1
        && handler.Conditions[0] == "SQLEXCEPTION"
        && handler.Body is BlockNode { Statements.Count: 3 } body
        && body.Statements[0] is SimpleStatement diag
        && Text(diag.Start, diag.End).TrimStart().StartsWith("GET DIAGNOSTICS", StringComparison.OrdinalIgnoreCase)
        && body.Statements[1] is IfNode ifNode
        && ifNode.Branches.Count == 1
        && ifNode.Branches[0].Condition is { } cond
        && Text(cond.Start, cond.End).Trim() == "`__dbx_dbg_err` = 0"
        && body.Statements[2] is SimpleStatement resignal
        && Text(resignal.Start, resignal.End).Trim().Equals("RESIGNAL", StringComparison.OrdinalIgnoreCase);

    private bool IsGeneratedBlock(BlockNode block) =>
        // The top-level wrapper, with the internal variables the instrumentation declares.
        block.Variables.Count > 0 && IsReserved(block.Variables[0].Name)
        // A guard block around a hook call: no variables and a single empty SQLEXCEPTION handler.
        || (block.Label is null && block.Variables.Count == 0 && block.Handlers.Count == 1
            && block.Handlers[0].Body is BlockNode { Statements.Count: 0, Variables.Count: 0, Handlers.Count: 0 })
        // A shared block-level EXIT handler wrapper or per-statement CONTINUE error wrapper.
        || (block.Label is null && block.Variables.Count == 0 && block.Handlers.Count == 1
            && IsGeneratedErrorHandler(block.Handlers[0]));

    private static bool IsReserved(string name) => name.StartsWith(Instrumenter.ReservedPrefix, StringComparison.Ordinal);

    private string Text(int start, int end) => _analysis.Body.Slice(start, end);

    private string Expression(TokenRange range) => Compact(Text(range.Start, range.End));

    private static string Label(string? label) => label is null ? "" : $" {label}";

    private static string Compact(string text) =>
        string.Join(' ', text.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
}
