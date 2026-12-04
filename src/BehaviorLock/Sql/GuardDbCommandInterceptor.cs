using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace BehaviorLock;

/// <summary>
/// Checks every EF Core command before it runs. When the reader of a command closes, it checks the number
/// of rows that the command returned. The checks themselves are in <see cref="SqlCommandGuard"/>.
/// </summary>
internal sealed class GuardDbCommandInterceptor(
    SqlCommandGuard commands,
    DatabaseCheck? databaseCheck = null) : DbCommandInterceptor
{
    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        Check(command, eventData);
        return result;
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Check(command, eventData);
        return new(result);
    }

    public override InterceptionResult<int> NonQueryExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
    {
        Check(command, eventData);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Check(command, eventData);
        return new(result);
    }

    public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        CheckAffected(command, eventData, result);
        return result;
    }

    public override ValueTask<int> NonQueryExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        CheckAffected(command, eventData, result);
        return new(result);
    }

    public override InterceptionResult<object> ScalarExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
    {
        Check(command, eventData);
        return result;
    }

    public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result,
        CancellationToken cancellationToken = default)
    {
        Check(command, eventData);
        return new(result);
    }

    public override InterceptionResult DataReaderClosing(
        DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
    {
        CheckRows(command, eventData);
        return result;
    }

    public override ValueTask<InterceptionResult> DataReaderClosingAsync(
        DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
    {
        CheckRows(command, eventData);
        return new(result);
    }

    private void Check(DbCommand command, CommandEventData? eventData)
    {
        // Normalizing costs time and memory, so skip it when the guard would ignore the result.
        if (commands.IsActive)
        {
            commands.Check(command.CommandText, DialectOf(eventData?.Context), command.Parameters);
        }
    }

    /// <summary>
    /// The rows are known only now, after the app has read them. EF Core has no event for one row, and a
    /// reader of our own in place of the reader of the provider is not safe: some providers need their own type.
    /// So a blocked command has already run, and its rows are in memory. The exception stops the code that
    /// wanted to use them. EF Core closes the reader and the connection after this call, also when it throws.
    /// </summary>
    private void CheckRows(DbCommand command, DataReaderClosingEventData eventData)
    {
        if (commands.ChecksLimits && commands.IsActive)
        {
            var shapes = commands.ShapesOf(command.CommandText, DialectOf(eventData.Context), command.Parameters);
            commands.CheckRows(shapes, eventData.ReadCount);
            commands.CheckAffected(shapes, eventData.RecordsAffected);
        }
    }

    /// <summary>
    /// The number of changed rows is known only after the command ran. Inside a transaction the exception makes
    /// EF Core or the app roll back. A command without a transaction is already committed.
    /// </summary>
    private void CheckAffected(DbCommand command, CommandEventData eventData, int affected)
    {
        if (affected >= 0 && commands.ChecksLimits && commands.IsActive)
        {
            var shapes = commands.ShapesOf(command.CommandText, DialectOf(eventData.Context), command.Parameters);
            commands.CheckAffected(shapes, affected);
        }
    }

    // Learn mode records the database provider. The other modes report a provider that the profile does not know.
    // The provider also gives the dialect. Without a context the dialect is not known, and the normalizer is careful.
    private SqlDialect DialectOf(DbContext? context) =>
        context is null ? SqlDialect.Unknown : databaseCheck?.Observe(context).Dialect ?? SqlDialect.Unknown;
}
