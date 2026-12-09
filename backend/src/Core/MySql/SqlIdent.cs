using System.Text.RegularExpressions;

namespace DbxMySqlDebugger.MySql;

/// <summary>
/// Quoting for MySQL identifiers. Names cannot be bound as SQL parameters, so every
/// identifier that reaches a statement goes through <see cref="Quote"/>: only characters
/// MySQL allows inside identifiers are accepted, and the name is wrapped in backticks.
/// </summary>
public static class SqlIdent
{
    public const int MaxLength = 64;

    // Unquoted MySQL identifiers may contain ASCII letters, digits, '$', '_' and U+0080..U+FFFF.
    private static readonly Regex Allowed = new(@"\A[A-Za-z0-9_$\u0080-\uFFFF]+\z", RegexOptions.Compiled);

    public static bool IsValid(string? name) =>
        !string.IsNullOrEmpty(name) && name.Length <= MaxLength && Allowed.IsMatch(name);

    public static string Quote(string name) =>
        IsValid(name) ? $"`{name}`" : throw new ArgumentException("Not a valid MySQL identifier", nameof(name));

    public static string QuoteQualified(string schema, string name) => $"{Quote(schema)}.{Quote(name)}";
}
