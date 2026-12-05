using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;

namespace BehaviorLock;

/// <summary>The accesses of one command text, ready for the guard.</summary>
/// <param name="Statements">
/// One access per statement of the command: <c>sql</c> when the command has one statement,
/// <c>sql-batch</c> when it has several.
/// </param>
/// <param name="Rows">The <c>rows</c> limit of the command, without a real number.</param>
/// <param name="Affected">The <c>affected</c> limit of the command, with the same key, without a real number.</param>
internal sealed record CommandShapes(ResourceAccess[] Statements, ResourceAccess Rows, ResourceAccess Affected)
{
    /// <summary>
    /// The names that became <c>?</c> but are parameters only when the command has a parameter of that name.
    /// See <see cref="DialectRules.NamesNeedParameters"/>. The names in the rows of a multi-row insert that the
    /// normalizer joined into one row are here too, in every dialect. Empty for a normalizer of the app.
    /// </summary>
    public string[] ParameterNames { get; private init; } = [];

    public static CommandShapes Create(ISqlNormalizer normalizer, string sql, SqlDialect dialect)
    {
        string[] names = [];
        var statements = normalizer is SqlNormalizer
            ? SqlNormalizer.Normalize(sql, dialect, out names)
            : normalizer.Normalize(sql, dialect);

        return FromStatements(statements) with { ParameterNames = names };
    }

    /// <summary>
    /// Returns these shapes when each name in <see cref="ParameterNames"/> is a parameter of the command.
    /// Otherwise the database does not read such a name as a parameter, and it can be code, so the
    /// command is not normalized: its shape is the text as it is.
    /// </summary>
    public CommandShapes For(string sql, DbParameterCollection parameters)
    {
        if (ParameterNames.Length == 0)
        {
            return this;
        }

        // A save of many new rows has a name for each value. A set keeps the time linear then.
        if (ParameterNames.Length > 16)
        {
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (DbParameter parameter in parameters)
            {
                known.Add(WithoutPrefix(parameter.ParameterName).ToString());
            }

            return Array.TrueForAll(ParameterNames, known.Contains) ? this : FromStatements(SqlNormalizer.AsItIs(sql));
        }

        foreach (var name in ParameterNames)
        {
            if (!HasParameter(parameters, name))
            {
                return FromStatements(SqlNormalizer.AsItIs(sql));
            }
        }

        return this;
    }

    // The drivers find a parameter with or without its prefix, and Npgsql also without regard to case.
    private static bool HasParameter(DbParameterCollection parameters, string name)
    {
        foreach (DbParameter parameter in parameters)
        {
            if (WithoutPrefix(parameter.ParameterName).Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static ReadOnlySpan<char> WithoutPrefix(string? parameterName)
    {
        var name = parameterName.AsSpan();
        return name.Length > 0 && name[0] is '@' or ':' ? name[1..] : name;
    }

    private static CommandShapes FromStatements(IReadOnlyList<string> statements)
    {
        // One command has one reader and one number of changed rows, so a count belongs to all statements of
        // the command together. Equal statements, for example three INSERT statements, give the limit of that
        // one shape, so the number of statements is not part of the key.
        var shapes = statements.Count == 1 ? statements[0] : string.Join("; ", statements.Distinct());

        // A command with several statements gives a sql-batch access for each of them, also when they are
        // equal. So an injection that adds a statement to a single query, even a statement that the endpoint
        // runs as a command of its own, gives a command that the profile does not have. A command that is not
        // normalized is one statement: its entry is the whole text, and only the same text matches it.
        Func<string, ResourceAccess> access = statements.Count == 1 ? ResourceAccess.Sql : ResourceAccess.SqlBatch;

        return new CommandShapes(
            [.. statements.Select(access)], ResourceAccess.Rows(shapes, 0), ResourceAccess.Affected(shapes, 0));
    }

    /// <summary>
    /// The accesses of a command that is a name and not SQL text, for example <c>procedure dbo.GetOrders</c>.
    /// The database takes the name as it is, so nothing in it is replaced.
    /// </summary>
    public static CommandShapes ForName(CommandType type, string name)
    {
        var shape = $"{(type == CommandType.StoredProcedure ? "procedure" : "table")} {name.Trim()}";
        return new CommandShapes(
            [ResourceAccess.Sql(shape)], ResourceAccess.Rows(shape, 0), ResourceAccess.Affected(shape, 0));
    }
}

/// <summary>
/// Keeps the shapes of the command texts that the guard let pass. An app sends the same few texts again
/// and again, so most commands need no normalizing. Thread-safe.
/// <para>
/// The cache must not grow without end: a text that is built from user input is new each time. So it has
/// a limit for the number of texts and for their length together. When a limit is reached, the cache
/// starts again from empty. The texts of the app come back with the next requests.
/// </para>
/// </summary>
internal sealed class SqlShapeCache(int size)
{
    // A longer text is never kept. Such a text is rare, and it would use much of the room.
    private const int MaxTextLength = 20_000;

    // The room for all texts together, in characters: about 4 MB with the default size of 1000.
    private readonly long _maxCharacters = size * 2000L;

    private readonly ConcurrentDictionary<(string Sql, SqlDialect Dialect), CommandShapes> _commands = new();
    private int _count;
    private long _characters;

    public bool TryGet(string sql, SqlDialect dialect, out CommandShapes shapes)
    {
        if (size > 0)
        {
            return _commands.TryGetValue((sql, dialect), out shapes!);
        }

        shapes = null!;
        return false;
    }

    public void Add(string sql, SqlDialect dialect, CommandShapes shapes)
    {
        if (size <= 0 || sql.Length > MaxTextLength || !_commands.TryAdd((sql, dialect), shapes))
        {
            return;
        }

        // Two threads can pass a limit at the same time. The numbers are then a little wrong until the
        // next time, and that is fine: the limits only keep the memory small.
        if (Interlocked.Increment(ref _count) > size || Interlocked.Add(ref _characters, sql.Length) > _maxCharacters)
        {
            _commands.Clear();
            Interlocked.Exchange(ref _count, 0);
            Interlocked.Exchange(ref _characters, 0);
        }
    }
}
