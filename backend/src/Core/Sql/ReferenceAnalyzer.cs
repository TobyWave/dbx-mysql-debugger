namespace DbxMySqlDebugger.Sql;

/// <summary>
/// A routine as routines are told apart: by type, schema and name. Names compare as the
/// server compares them, ignoring case.
/// </summary>
public readonly record struct RoutineIdentity(string Type, string Schema, string Name)
{
    public bool Equals(RoutineIdentity other) =>
        string.Equals(Type, other.Type, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Schema, other.Schema, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode() => HashCode.Combine(
        StringComparer.OrdinalIgnoreCase.GetHashCode(Type),
        StringComparer.OrdinalIgnoreCase.GetHashCode(Schema),
        StringComparer.OrdinalIgnoreCase.GetHashCode(Name));
}

/// <summary>
/// A procedure that a routine calls with CALL. <paramref name="Schema"/> is null for a
/// name without one, which names a procedure of the schema of the routine it is written in.
/// </summary>
/// <param name="Line">The line the name is on in the body of the routine that calls it.</param>
public sealed record RoutineReference(string? Schema, string Name, int Line);

public static class ReferenceAnalyzer
{
    /// <summary>
    /// The procedures the body calls, each once, in source order: every CALL names one.
    /// A stored function the body uses is not among them. The server keeps every table a
    /// function uses locked until the statement that called the function is over, and does
    /// not let a function run dynamic SQL, so the engine's hooks could not hand control to
    /// the debugger from inside one: the debugger's connection would wait for those locks.
    /// Stepping into a function therefore runs it to its end. Comments and string literals
    /// are not looked into.
    /// </summary>
    public static IReadOnlyList<RoutineReference> Find(RoutineBody body)
    {
        var tokens = body.Tokens;
        var found = new List<RoutineReference>();
        var seen = new HashSet<RoutineIdentity>();

        // Past the last token there is the end token, which is no name.
        Token At(int index) => tokens[Math.Min(index, tokens.Count - 1)];

        for (var index = 0; index < tokens.Count - 1; index++)
        {
            var token = tokens[index];
            // CALL is reserved, so nothing else is ever that word.
            if (!token.Is("CALL") || !At(index + 1).IsIdentifier) continue;
            // CALL name(...) or CALL schema.name(...).
            if (At(index + 2).IsSymbol(".") && At(index + 3).IsIdentifier)
                Add(At(index + 1).IdentifierText, At(index + 3));
            else
                Add(null, At(index + 1));
        }
        return found;

        void Add(string? schema, Token name)
        {
            var text = name.IdentifierText;
            if (seen.Add(new RoutineIdentity("PROCEDURE", schema ?? string.Empty, text)))
                found.Add(new RoutineReference(schema, text, name.Line));
        }
    }
}
