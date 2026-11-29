using System.Data.Common;

namespace BehaviorLock;

/// <summary>
/// A data source whose connections are guarded. The commands that the data source makes by itself run on
/// such a connection, so they are checked too. It owns the data source of the driver.
/// </summary>
internal sealed class GuardedDbDataSource(
    DbDataSource inner,
    SqlCommandGuard commands,
    DatabaseCheck databaseCheck,
    SqlDialect? dialect) : DbDataSource
{
    public override string ConnectionString => inner.ConnectionString;

    protected override DbConnection CreateDbConnection() =>
        GuardedDbConnection.Wrap(inner.CreateConnection(), commands, databaseCheck, dialect);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }
    }

    protected override ValueTask DisposeAsyncCore() => inner.DisposeAsync();
}
