namespace BehaviorLock;

/// <summary>
/// How a database reads strings and comments. The normalizer must find the end of each string exactly
/// where the database finds it. If it does not, an attacker can hide code in the part between the two ends.
/// </summary>
public enum SqlDialect
{
    /// <summary>
    /// The database is not known. Text that databases read in different ways is not normalized:
    /// the command is kept as it is. The same is true for <c>@name</c> and <c>:name</c> when the command
    /// has no parameter of that name, and <c>$name</c> stays in the shape.
    /// </summary>
    Unknown,

    /// <summary>Standard strings and comments, and names in brackets, for example SQLite and Oracle.</summary>
    Standard,

    /// <summary>SQL Server: standard strings, comments inside comments, and names in brackets.</summary>
    SqlServer,

    /// <summary>
    /// PostgreSQL: dollar-quoted strings, comments inside comments, and backslash escapes that depend on a setting.
    /// <c>@name</c> and <c>:name</c> are parameters only when the command has a parameter of that name.
    /// </summary>
    PostgreSql,

    /// <summary>MySQL and MariaDB: <c>#</c> comments, and backslash escapes that depend on a setting.</summary>
    MySql,
}

internal static class SqlDialects
{
    /// <summary>
    /// Returns the dialect of an EF Core provider, for example <c>Npgsql.EntityFrameworkCore.PostgreSQL</c>,
    /// or of an ADO.NET driver, for example <c>Microsoft.Data.SqlClient</c>.
    /// A provider that is not known gives <see cref="SqlDialect.Unknown"/>.
    /// </summary>
    public static SqlDialect FromProvider(string? provider)
    {
        if (provider is null)
        {
            return SqlDialect.Unknown;
        }

        if (Has("MySql") || Has("MariaDb"))
        {
            return SqlDialect.MySql;
        }

        if (Has("Npgsql") || Has("Postgre"))
        {
            return SqlDialect.PostgreSql;
        }

        if (Has("SqlServer") || Has("SqlClient"))
        {
            return SqlDialect.SqlServer;
        }

        return Has("Sqlite") || Has("Oracle") ? SqlDialect.Standard : SqlDialect.Unknown;

        bool Has(string part) => provider.Contains(part, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Whether a database reads some text in a certain way.</summary>
internal enum Reads
{
    No,
    Yes,

    /// <summary>It depends on a setting of the server, or the database is not known.</summary>
    Unsure,
}

/// <summary>What <c>$</c> with digits, for example <c>$1</c>, is in a database.</summary>
internal enum DollarDigits
{
    /// <summary>Part of a name, as in MySQL. It stays in the shape.</summary>
    Name,

    /// <summary>A parameter, as in PostgreSQL.</summary>
    Parameter,

    /// <summary>A value: a money literal in SQL Server. It becomes <c>?</c>, but it is not a parameter.</summary>
    Literal,
}

/// <summary>The points where databases differ in how they read strings, comments, names and parameters.</summary>
/// <param name="BackslashEscapes">Whether a backslash escapes the next character in a string.</param>
/// <param name="DollarQuotes">Whether <c>$$...$$</c> and <c>$tag$...$tag$</c> are strings, as in PostgreSQL.</param>
/// <param name="HashComments">Whether <c>#</c> starts a comment, as in MySQL.</param>
/// <param name="NestedComments">Whether a comment can contain a comment.</param>
/// <param name="BracketNames">Whether <c>[...]</c> is a name, as in SQL Server and SQLite.</param>
/// <param name="ParameterPrefixes">
/// The characters that start a named parameter, for example <c>@name</c>. Only the prefixes that the drivers
/// of the database use: in other places the same text can be code, for example <c>$IDENTITY</c> in SQL Server.
/// </param>
/// <param name="DollarDigits">What <c>$1</c> is, when <c>$</c> is not one of the prefixes.</param>
/// <param name="NamesNeedParameters">
/// Whether <c>@name</c> and <c>:name</c> are parameters only when the command has a parameter of that name.
/// Npgsql sends such a name to PostgreSQL as it is when the command has no parameter for it, and there
/// <c>@</c> is an operator: <c>@Id</c> is the absolute value of the column <c>Id</c>.
/// </param>
internal readonly record struct DialectRules(
    Reads BackslashEscapes,
    Reads DollarQuotes,
    Reads HashComments,
    Reads NestedComments,
    Reads BracketNames,
    string ParameterPrefixes,
    DollarDigits DollarDigits,
    bool NamesNeedParameters)
{
    public static DialectRules For(SqlDialect dialect) => dialect switch
    {
        // SQLite takes @name, :name and $name. Oracle takes :name.
        SqlDialect.Standard => new(Reads.No, Reads.No, Reads.No, Reads.No, Reads.Yes, "@:$", DollarDigits.Parameter, false),

        // $IDENTITY, $ROWGUID and $action are columns, and $12 is money. ':' is no parameter.
        SqlDialect.SqlServer => new(Reads.No, Reads.No, Reads.No, Reads.Yes, Reads.Yes, "@", DollarDigits.Literal, false),

        // Backslash escapes: on in E'...' strings, and in all strings when standard_conforming_strings is off.
        // $1 is a parameter of the database. Npgsql changes @name and :name to $1 when the command has them.
        SqlDialect.PostgreSql => new(Reads.Unsure, Reads.Yes, Reads.No, Reads.Yes, Reads.No, "@:", DollarDigits.Parameter, true),

        // Backslash escapes: on by default, off with the SQL mode NO_BACKSLASH_ESCAPES.
        // '$' is part of a name, and ':' is no parameter.
        SqlDialect.MySql => new(Reads.Unsure, Reads.No, Reads.Yes, Reads.No, Reads.No, "@", DollarDigits.Name, false),

        // The database can be any of them. So $name stays in the shape, $1 is a value and not a parameter,
        // and @name and :name must be parameters of the command.
        _ => new(Reads.Unsure, Reads.Unsure, Reads.Unsure, Reads.Unsure, Reads.Unsure, "@:", DollarDigits.Literal, true),
    };
}
