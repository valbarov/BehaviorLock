using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace BehaviorLock;

/// <summary>
/// The command of a guarded connection. It gives its text to the guard before it runs, and it counts the
/// rows that the app reads. Everything else goes to the command of the driver.
/// <para>
/// Dapper sets the properties <see cref="BindByName"/>, <see cref="InitialLONGFetchSize"/> and
/// <see cref="FetchSize"/> on the command of an Oracle driver. It finds them by their names on the type of
/// the command, so this command has them too and passes them on. Without them, Dapper would bind the
/// parameters of an Oracle command by position.
/// </para>
/// </summary>
internal sealed class GuardedDbCommand : DbCommand
{
    private static readonly ConcurrentDictionary<(Type Type, string Name), PropertyInfo?> DriverProperties = new();

    private readonly DbCommand _inner;

    // The connection that made this command. It has the guard and the dialect, also when the app gives
    // the command to another connection later.
    private readonly GuardedDbConnection _owner;

    private DbConnection? _connection;
    private DbTransaction? _transaction;

    public GuardedDbCommand(DbCommand inner, GuardedDbConnection owner)
    {
        _inner = inner;
        _owner = owner;
        _connection = owner;
    }

    /// <summary>
    /// The property of the same name of an Oracle command: parameters are found by their name and not by
    /// their position. With another driver it does nothing and is false.
    /// </summary>
    public bool BindByName
    {
        get => GetDriverValue(nameof(BindByName), false);
        set => SetDriverValue(nameof(BindByName), value);
    }

    /// <summary>The property of the same name of an Oracle command. With another driver it does nothing and is 0.</summary>
    public int InitialLONGFetchSize
    {
        get => GetDriverValue(nameof(InitialLONGFetchSize), 0);
        set => SetDriverValue(nameof(InitialLONGFetchSize), value);
    }

    /// <summary>The property of the same name of an Oracle command. With another driver it does nothing and is 0.</summary>
    public long FetchSize
    {
        get => GetDriverValue(nameof(FetchSize), 0L);
        set => SetDriverValue(nameof(FetchSize), value);
    }

    [AllowNull]
    public override string CommandText
    {
        get => _inner.CommandText;
        set => _inner.CommandText = value;
    }

    public override int CommandTimeout
    {
        get => _inner.CommandTimeout;
        set => _inner.CommandTimeout = value;
    }

    public override CommandType CommandType
    {
        get => _inner.CommandType;
        set => _inner.CommandType = value;
    }

    public override bool DesignTimeVisible
    {
        get => _inner.DesignTimeVisible;
        set => _inner.DesignTimeVisible = value;
    }

    public override UpdateRowSource UpdatedRowSource
    {
        get => _inner.UpdatedRowSource;
        set => _inner.UpdatedRowSource = value;
    }

    protected override DbConnection? DbConnection
    {
        get => _connection;
        set
        {
            // The command of the driver needs the connection of the driver.
            _inner.Connection = value is GuardedDbConnection guarded ? guarded.Inner : value;
            _connection = value;
        }
    }

    protected override DbParameterCollection DbParameterCollection => _inner.Parameters;

    protected override DbTransaction? DbTransaction
    {
        get => _transaction;
        set
        {
            // The same for the transaction. A transaction of the driver itself is taken as it is.
            _inner.Transaction = value is GuardedDbTransaction guarded ? guarded.Inner : value;
            _transaction = value;
        }
    }

    public override void Cancel() => _inner.Cancel();

    public override void Prepare() => _inner.Prepare();

    public override Task PrepareAsync(CancellationToken cancellationToken = default) =>
        _inner.PrepareAsync(cancellationToken);

    public override int ExecuteNonQuery()
    {
        Check();
        return _inner.ExecuteNonQuery();
    }

    public override Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
    {
        Check();
        return _inner.ExecuteNonQueryAsync(cancellationToken);
    }

    public override object? ExecuteScalar()
    {
        Check();
        return _inner.ExecuteScalar();
    }

    public override Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
    {
        Check();
        return _inner.ExecuteScalarAsync(cancellationToken);
    }

    public override async ValueTask DisposeAsync()
    {
        await _inner.DisposeAsync().ConfigureAwait(false);

        // The command of the driver is disposed. This ends the base class, without a second dispose of it.
        base.Dispose(disposing: true);
        GC.SuppressFinalize(this);
    }

    protected override DbParameter CreateDbParameter() => _inner.CreateParameter();

    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
    {
        var shapes = Check();
        return Guarded(_inner.ExecuteReader(behavior), shapes);
    }

    protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(
        CommandBehavior behavior, CancellationToken cancellationToken)
    {
        var shapes = Check();
        return Guarded(await _inner.ExecuteReaderAsync(behavior, cancellationToken).ConfigureAwait(false), shapes);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>
    /// Gives the command to the guard before it runs. Returns null when the guard ignores the command:
    /// the mode is Off, or the code runs outside a request and outside a scope.
    /// </summary>
    private CommandShapes? Check()
    {
        var commands = _owner.Commands;
        if (!commands.IsActive)
        {
            return null;
        }

        // A stored procedure and a table are names. Only a text is SQL that the normalizer can read.
        var type = _inner.CommandType;
        return type == CommandType.Text
            ? commands.Check(_inner.CommandText, _owner.Dialect, _inner.Parameters)
            : commands.CheckName(type, _inner.CommandText);
    }

    // Without a row check the app gets the reader of the driver itself.
    private DbDataReader Guarded(DbDataReader reader, CommandShapes? shapes) =>
        shapes is null || !_owner.Commands.ChecksRows
            ? reader
            : new GuardedDbDataReader(reader, _owner.Commands, shapes);

    private T GetDriverValue<T>(string name, T missing) =>
        DriverProperty(name, typeof(T)) is { CanRead: true } property ? (T)property.GetValue(_inner)! : missing;

    private void SetDriverValue<T>(string name, T value)
    {
        if (DriverProperty(name, typeof(T)) is { CanWrite: true } property)
        {
            property.SetValue(_inner, value);
        }
    }

    // Only a public property of the same type counts: the one of the Oracle drivers.
    private PropertyInfo? DriverProperty(string name, Type type) =>
        DriverProperties.GetOrAdd((_inner.GetType(), name), static (key, type) =>
            key.Type.GetProperty(key.Name, BindingFlags.Public | BindingFlags.Instance) is { } property
            && property.PropertyType == type
            && property.GetIndexParameters().Length == 0
                ? property
                : null, type);
}
