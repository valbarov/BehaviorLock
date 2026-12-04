using System.Data;
using System.Data.Common;
using Microsoft.Extensions.Options;

namespace BehaviorLock;

/// <summary>
/// Checks one database command: its statements before it runs, the number of rows that the app reads
/// from it, and the number of rows that it changed. The EF Core interceptor and the guarded ADO.NET connection both use it, so a command gives the
/// same profile entries on both ways.
/// <para>
/// It keeps the shapes of the command texts that passed, so a text is normalized once and not for every
/// command. See <see cref="BehaviorLockOptions.SqlShapeCacheSize"/>.
/// </para>
/// </summary>
internal sealed class SqlCommandGuard(
    IAccessGuard guard,
    ISqlNormalizer normalizer,
    IOptions<BehaviorLockOptions>? options = null)
{
    private readonly SqlShapeCache _cache = new((options?.Value ?? new BehaviorLockOptions()).SqlShapeCacheSize);

    /// <summary>
    /// False when the guard would ignore every access. Normalizing costs time and memory, so a caller
    /// skips the check then.
    /// </summary>
    public bool IsActive => guard.IsActive;

    /// <summary>
    /// False when <see cref="BehaviorLockOptions.CheckLimits"/> turns the limits off: the rows that the app
    /// reads and the rows that a command changes.
    /// </summary>
    public bool ChecksLimits { get; } = options?.Value.CheckLimits != false;

    /// <summary>
    /// Checks each statement of a command text. Call it before the command runs.
    /// Throws <see cref="GuardViolationException"/> when a statement must be blocked.
    /// The statements of a command with several statements are <c>sql-batch</c> accesses, so each of them must
    /// be in the profile as a part of such a command; see <see cref="ResourceAccess.SqlBatch"/>.
    /// The parameters of the command say which names in the text are parameters; see <see cref="CommandShapes.For"/>.
    /// </summary>
    public CommandShapes Check(string sql, SqlDialect dialect, DbParameterCollection parameters)
    {
        var known = _cache.TryGet(sql, dialect, out var shapes);
        if (!known)
        {
            shapes = CommandShapes.Create(normalizer, sql, dialect);
        }

        // The cache keeps the shapes of the text. The parameters can differ for each command, so they are
        // compared each time.
        var checkedShapes = shapes.For(sql, parameters);
        foreach (var statement in checkedShapes.Statements)
        {
            guard.Check(statement);
        }

        // Only a command that passed is kept. In Enforce mode a blocked command throws above,
        // so the texts of an attacker never fill the cache.
        if (!known)
        {
            _cache.Add(sql, dialect, shapes);
        }

        return checkedShapes;
    }

    /// <summary>
    /// Checks a command that is a name and not SQL text: a stored procedure, or a table for
    /// <see cref="CommandType.TableDirect"/>. Call it before the command runs.
    /// </summary>
    public CommandShapes CheckName(CommandType type, string name)
    {
        var shapes = CommandShapes.ForName(type, name);
        guard.Check(shapes.Statements[0]);
        return shapes;
    }

    /// <summary>The shapes of a command text, from the cache when the text passed before.</summary>
    public CommandShapes ShapesOf(string sql, SqlDialect dialect, DbParameterCollection parameters) =>
        (_cache.TryGet(sql, dialect, out var shapes) ? shapes : CommandShapes.Create(normalizer, sql, dialect))
            .For(sql, parameters);

    /// <summary>Checks the number of rows that the app read from a command.</summary>
    public void CheckRows(CommandShapes shapes, long count) => guard.Check(shapes.Rows with { UpTo = count });

    /// <summary>
    /// Checks the number of rows that a command changed. Call it after the command ran: the database gives the
    /// number only then. A negative number means that the number is not known, for example for a <c>SELECT</c>,
    /// or in SQL Server with <c>SET NOCOUNT ON</c>. Nothing is recorded or checked then.
    /// </summary>
    public void CheckAffected(CommandShapes shapes, long count)
    {
        if (count >= 0 && ChecksLimits)
        {
            guard.Check(shapes.Affected with { UpTo = count });
        }
    }
}
