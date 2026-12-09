using System.Globalization;
using System.Text;
using MySqlConnector;

namespace DbxMySqlDebugger.MySql;

/// <summary>Values as MySQL shows them: text for every kind, in a form MySQL reads back.</summary>
public static class MySqlText
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>
    /// A column value, an output parameter or a variable as text. Bytes that are not UTF-8
    /// are written in hexadecimal.
    /// </summary>
    public static string? Of(object? value) => value switch
    {
        null or DBNull => null,
        string text => text,
        byte[] bytes => Utf8(bytes),
        bool bit => bit ? "1" : "0",
        DateTime time => time.ToString(
            time.Millisecond == 0 ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm:ss.fff",
            CultureInfo.InvariantCulture),
        MySqlDateTime time => time.IsValidDateTime ? Of(time.GetDateTime()) : time.ToString(),
        TimeSpan span => Time(span),
        // The floating point formats come first: they round-trip, which "G" of a default ToString does not.
        float number => number.ToString(CultureInfo.InvariantCulture),
        double number => number.ToString(CultureInfo.InvariantCulture),
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString()
    };

    private static string Utf8(byte[] bytes)
    {
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return "0x" + Convert.ToHexString(bytes);
        }
    }

    /// <summary>A TIME value as MySQL writes it: the hours may run past a day, and the value may be negative.</summary>
    private static string Time(TimeSpan span)
    {
        var magnitude = span.Duration();
        var text = (long)magnitude.TotalHours + ":" + magnitude.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
        if (magnitude.Milliseconds != 0) text += "." + magnitude.ToString("fff", CultureInfo.InvariantCulture);
        return (span.Ticks < 0 ? "-" : "") + text;
    }
}
