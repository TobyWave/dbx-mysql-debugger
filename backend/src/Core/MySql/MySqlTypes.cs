using System.Data;
using MySqlConnector;

namespace DbxMySqlDebugger.MySql;

/// <summary>MySQL data types as they are written in routine signatures, mapped to driver types.</summary>
public static class MySqlTypes
{
    /// <summary>
    /// The driver type for a data type as declared in a routine, such as
    /// <c>INT</c>, <c>DECIMAL(12, 2)</c> or <c>VARCHAR(50) CHARACTER SET utf8mb4</c>.
    /// Types that are not recognised are passed as strings.
    /// </summary>
    public static MySqlDbType Of(string declaration)
    {
        // The type name is the first word; options such as UNSIGNED or CHARACTER SET follow.
        var parts = declaration.Split([' ', '(', ')', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        var name = parts.FirstOrDefault()?.ToUpperInvariant() ?? "";
        var unsigned = parts.Any(part => string.Equals(part, "UNSIGNED", StringComparison.OrdinalIgnoreCase));

        if (name is "BIGINT" or "INT8") return unsigned ? MySqlDbType.UInt64 : MySqlDbType.Int64;
        if (name is "TINYINT" or "SMALLINT" or "MEDIUMINT" or "INT" or "INTEGER" or "MIDDLEINT"
            or "INT1" or "INT2" or "INT3" or "INT4" or "BOOL" or "BOOLEAN")
            return MySqlDbType.Int64;
        if (name.StartsWith("DEC", StringComparison.Ordinal) || name is "NUMERIC" or "FIXED") return MySqlDbType.Decimal;
        if (name is "FLOAT" or "DOUBLE" or "REAL") return MySqlDbType.Double;
        if (name is "DATE") return MySqlDbType.Date;
        if (name is "DATETIME" or "TIMESTAMP") return MySqlDbType.DateTime;
        if (name is "TIME") return MySqlDbType.Time;
        if (name is "YEAR") return MySqlDbType.Int16;
        if (name is "BIT") return MySqlDbType.Bit;
        if (name is "BLOB" or "TINYBLOB" or "MEDIUMBLOB" or "LONGBLOB" or "BINARY" or "VARBINARY" or "RAW") return MySqlDbType.Blob;
        if (name is "JSON") return MySqlDbType.JSON;
        if (name is "NUMBER" or "PLS_INTEGER" or "BINARY_INTEGER") return MySqlDbType.Decimal;
        // MySQL 9.0 VECTOR, MariaDB UUID / INET4 / INET6, Oracle VARCHAR2 / CLOB: transmitted as text.
        return MySqlDbType.VarChar;
    }
}
