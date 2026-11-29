using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace BehaviorLock;

/// <summary>
/// A connection that gives every command to the guard before the command runs. ADO.NET has no event for
/// this, so the connection of the driver is put inside this one. Everything else goes to the connection
/// of the driver as it is. Dapper and code with plain ADO.NET work with it like with every
/// <see cref="DbConnection"/>.
/// <para>
/// It owns the connection of the driver: closing or disposing it closes or disposes that one.
/// </para>
/// </summary>
internal class GuardedDbConnection(
    DbConnection inner,
    SqlCommandGuard commands,
    DatabaseCheck databaseCheck,
    SqlDialect? dialect) : DbConnection
{
    private SqlDialect? _dialect;
    private StateChangeEventHandler? _stateChange;

    /// <summary>The connection of the driver.</summary>
    public DbConnection Inner => inner;

    public SqlCommandGuard Commands => commands;

    /// <summary>
    /// How the database of this connection reads strings and comments. The first call also records the
    /// driver in Learn mode, and compares it with the profile in the other modes. So it is made only for a
    /// command that the guard checks.
    /// </summary>
    public SqlDialect Dialect
    {
        get
        {
            if (_dialect is not { } known)
            {
                var observed = databaseCheck.Observe(inner).Dialect;
                _dialect = known = dialect ?? observed;
            }

            return known;
        }
    }

    [AllowNull]
    public override string ConnectionString
    {
        get => inner.ConnectionString;
        set => inner.ConnectionString = value;
    }

    public override int ConnectionTimeout => inner.ConnectionTimeout;

    public override string Database => inner.Database;

    public override string DataSource => inner.DataSource;

    public override string ServerVersion => inner.ServerVersion;

    public override ConnectionState State => inner.State;

    // A batch of the driver would run its commands without a check, so this connection offers none.
    public override bool CanCreateBatch => false;

    protected override DbProviderFactory? DbProviderFactory => DbProviderFactories.GetFactory(inner);

    /// <summary>
    /// The handlers get this connection as the sender, not the connection of the driver. The connection
    /// of the driver is listened to only while there is a handler, so a guarded connection that nobody
    /// disposes is not kept alive by it.
    /// </summary>
    public override event StateChangeEventHandler? StateChange
    {
        add
        {
            if (_stateChange is null)
            {
                inner.StateChange += OnInnerStateChange;
            }

            _stateChange += value;
        }

        remove
        {
            _stateChange -= value;
            if (_stateChange is null)
            {
                inner.StateChange -= OnInnerStateChange;
            }
        }
    }

    /// <summary>
    /// Puts a connection of a driver inside a guarded one. A connection that is guarded already is
    /// returned as it is.
    /// </summary>
    public static GuardedDbConnection Wrap(
        DbConnection connection, SqlCommandGuard commands, DatabaseCheck databaseCheck, SqlDialect? dialect)
    {
        if (connection is GuardedDbConnection guarded)
        {
            return guarded;
        }

        // Dapper decides by the name of the connection type whether the database takes a list as one
        // array parameter. With another name it writes the list as (@p1, @p2), and "= ANY(@ids)" fails.
        // So the guarded connection of these two drivers keeps the name that Dapper looks for.
        var name = connection.GetType().Name;
        if (name.Equals(nameof(DapperNames.NpgsqlConnection), StringComparison.OrdinalIgnoreCase))
        {
            return new DapperNames.NpgsqlConnection(connection, commands, databaseCheck, dialect);
        }

        if (name.Equals(nameof(DapperNames.ClickHouseConnection), StringComparison.OrdinalIgnoreCase))
        {
            return new DapperNames.ClickHouseConnection(connection, commands, databaseCheck, dialect);
        }

        return new GuardedDbConnection(connection, commands, databaseCheck, dialect);
    }

    public override void Open() => inner.Open();

    public override Task OpenAsync(CancellationToken cancellationToken) => inner.OpenAsync(cancellationToken);

    public override void Close() => inner.Close();

    public override Task CloseAsync() => inner.CloseAsync();

    public override void ChangeDatabase(string databaseName) => inner.ChangeDatabase(databaseName);

    public override Task ChangeDatabaseAsync(string databaseName, CancellationToken cancellationToken = default) =>
        inner.ChangeDatabaseAsync(databaseName, cancellationToken);

    public override void EnlistTransaction(System.Transactions.Transaction? transaction) =>
        inner.EnlistTransaction(transaction);

    public override DataTable GetSchema() => inner.GetSchema();

    public override DataTable GetSchema(string collectionName) => inner.GetSchema(collectionName);

    public override DataTable GetSchema(string collectionName, string?[] restrictionValues) =>
        inner.GetSchema(collectionName, restrictionValues);

    public override Task<DataTable> GetSchemaAsync(CancellationToken cancellationToken = default) =>
        inner.GetSchemaAsync(cancellationToken);

    public override Task<DataTable> GetSchemaAsync(string collectionName, CancellationToken cancellationToken = default) =>
        inner.GetSchemaAsync(collectionName, cancellationToken);

    public override Task<DataTable> GetSchemaAsync(
        string collectionName, string?[] restrictionValues, CancellationToken cancellationToken = default) =>
        inner.GetSchemaAsync(collectionName, restrictionValues, cancellationToken);

    public override async ValueTask DisposeAsync()
    {
        // The handlers still hear that the connection closes.
        await inner.DisposeAsync().ConfigureAwait(false);
        inner.StateChange -= OnInnerStateChange;

        // The connection of the driver is disposed. This ends the base class, without a second dispose of it.
        base.Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected override DbCommand CreateDbCommand() => new GuardedDbCommand(inner.CreateCommand(), this);

    // The transaction is put inside one of the guard too. Much code with Dapper runs its commands on
    // transaction.Connection, and that must be this connection and not the one of the driver.
    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
        new GuardedDbTransaction(inner.BeginTransaction(isolationLevel), this);

    protected override async ValueTask<DbTransaction> BeginDbTransactionAsync(
        IsolationLevel isolationLevel, CancellationToken cancellationToken) =>
        new GuardedDbTransaction(
            await inner.BeginTransactionAsync(isolationLevel, cancellationToken).ConfigureAwait(false), this);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // The handlers still hear that the connection closes.
            inner.Dispose();
            inner.StateChange -= OnInnerStateChange;
        }

        base.Dispose(disposing);
    }

    private void OnInnerStateChange(object sender, StateChangeEventArgs change) => _stateChange?.Invoke(this, change);

    /// <summary>Guarded connections with the type names that Dapper knows; see <see cref="Wrap"/>.</summary>
    private static class DapperNames
    {
        public sealed class NpgsqlConnection(
            DbConnection inner, SqlCommandGuard commands, DatabaseCheck databaseCheck, SqlDialect? dialect)
            : GuardedDbConnection(inner, commands, databaseCheck, dialect);

        public sealed class ClickHouseConnection(
            DbConnection inner, SqlCommandGuard commands, DatabaseCheck databaseCheck, SqlDialect? dialect)
            : GuardedDbConnection(inner, commands, databaseCheck, dialect);
    }
}
