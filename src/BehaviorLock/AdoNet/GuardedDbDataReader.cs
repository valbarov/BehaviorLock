using System.Collections;
using System.Collections.ObjectModel;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace BehaviorLock;

/// <summary>
/// The reader of a guarded command. It counts the rows that the app reads and gives the number to the
/// guard. Everything else goes to the reader of the driver.
/// <para>
/// The number is the number of read calls, like the number that EF Core gives. The guard keeps a limit in
/// steps of 1, 10, 100 and so on, so the reader asks the guard when the number passes a step, and not for
/// every row. A command that returns too many rows is so stopped at the first row over its limit,
/// before the app has read the rest.
/// </para>
/// <para>
/// When the reader closes, it also gives the number of rows that the command changed, for example with
/// <c>INSERT ... RETURNING</c>.
/// </para>
/// </summary>
internal sealed class GuardedDbDataReader(DbDataReader inner, SqlCommandGuard commands, CommandShapes shapes)
    : DbDataReader, IDbColumnSchemaGenerator
{
    private long _count;

    // The highest number that the guard was asked for and let pass. Minus one: not asked yet.
    private long _checkedUpTo = -1;

    // True when the number of changed rows was checked, or when the command was blocked before.
    private bool _ended;

    public override int Depth => inner.Depth;

    public override int FieldCount => inner.FieldCount;

    public override bool HasRows => inner.HasRows;

    public override bool IsClosed => inner.IsClosed;

    public override int RecordsAffected => inner.RecordsAffected;

    public override int VisibleFieldCount => inner.VisibleFieldCount;

    public override object this[int ordinal] => inner[ordinal];

    public override object this[string name] => inner[name];

    public override bool Read()
    {
        var more = inner.Read();
        Count();
        return more;
    }

    public override async Task<bool> ReadAsync(CancellationToken cancellationToken)
    {
        var more = await inner.ReadAsync(cancellationToken).ConfigureAwait(false);
        Count();
        return more;
    }

    // One command has one count, also when it has several results.
    public override bool NextResult() => inner.NextResult();

    public override Task<bool> NextResultAsync(CancellationToken cancellationToken) =>
        inner.NextResultAsync(cancellationToken);

    public override void Close()
    {
        inner.Close();
        CheckAtTheEnd();
    }

    public override async Task CloseAsync()
    {
        await inner.CloseAsync().ConfigureAwait(false);
        CheckAtTheEnd();
    }

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync().ConfigureAwait(false);
        CheckAtTheEnd();
    }

    public override bool GetBoolean(int ordinal) => inner.GetBoolean(ordinal);

    public override byte GetByte(int ordinal) => inner.GetByte(ordinal);

    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) =>
        inner.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);

    public override char GetChar(int ordinal) => inner.GetChar(ordinal);

    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) =>
        inner.GetChars(ordinal, dataOffset, buffer, bufferOffset, length);

    public override string GetDataTypeName(int ordinal) => inner.GetDataTypeName(ordinal);

    public override DateTime GetDateTime(int ordinal) => inner.GetDateTime(ordinal);

    public override decimal GetDecimal(int ordinal) => inner.GetDecimal(ordinal);

    public override double GetDouble(int ordinal) => inner.GetDouble(ordinal);

    // The rows of this enumerator are read with Read of this reader, so they are counted.
    public override IEnumerator GetEnumerator() => new DbEnumerator(this, closeReader: false);

    [return: DynamicallyAccessedMembers(
        DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)]
    public override Type GetFieldType(int ordinal) => inner.GetFieldType(ordinal);

    public override T GetFieldValue<T>(int ordinal) => inner.GetFieldValue<T>(ordinal);

    public override Task<T> GetFieldValueAsync<T>(int ordinal, CancellationToken cancellationToken) =>
        inner.GetFieldValueAsync<T>(ordinal, cancellationToken);

    public override float GetFloat(int ordinal) => inner.GetFloat(ordinal);

    public override Guid GetGuid(int ordinal) => inner.GetGuid(ordinal);

    public override short GetInt16(int ordinal) => inner.GetInt16(ordinal);

    public override int GetInt32(int ordinal) => inner.GetInt32(ordinal);

    public override long GetInt64(int ordinal) => inner.GetInt64(ordinal);

    public override string GetName(int ordinal) => inner.GetName(ordinal);

    public override int GetOrdinal(string name) => inner.GetOrdinal(name);

    [return: DynamicallyAccessedMembers(
        DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)]
    public override Type GetProviderSpecificFieldType(int ordinal) => inner.GetProviderSpecificFieldType(ordinal);

    public override object GetProviderSpecificValue(int ordinal) => inner.GetProviderSpecificValue(ordinal);

    public override int GetProviderSpecificValues(object[] values) => inner.GetProviderSpecificValues(values);

    public override DataTable? GetSchemaTable() => inner.GetSchemaTable();

    public override Task<DataTable?> GetSchemaTableAsync(CancellationToken cancellationToken = default) =>
        inner.GetSchemaTableAsync(cancellationToken);

    public override Task<ReadOnlyCollection<DbColumn>> GetColumnSchemaAsync(CancellationToken cancellationToken = default) =>
        inner.GetColumnSchemaAsync(cancellationToken);

    public ReadOnlyCollection<DbColumn> GetColumnSchema() => inner.GetColumnSchema();

    public override Stream GetStream(int ordinal) => inner.GetStream(ordinal);

    public override string GetString(int ordinal) => inner.GetString(ordinal);

    public override TextReader GetTextReader(int ordinal) => inner.GetTextReader(ordinal);

    public override object GetValue(int ordinal) => inner.GetValue(ordinal);

    public override int GetValues(object[] values) => inner.GetValues(values);

    public override bool IsDBNull(int ordinal) => inner.IsDBNull(ordinal);

    public override Task<bool> IsDBNullAsync(int ordinal, CancellationToken cancellationToken) =>
        inner.IsDBNullAsync(ordinal, cancellationToken);

    protected override DbDataReader GetDbDataReader(int ordinal) => inner.GetData(ordinal);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
            CheckAtTheEnd();
        }
    }

    /// <summary>
    /// Counts one read call. The guard rounds a number up to its step, so every number up to the step of
    /// the last check gives the same answer, and the guard is asked again only above it.
    /// </summary>
    private void Count()
    {
        if (++_count > _checkedUpTo)
        {
            Check();
        }
    }

    // A reader that the app never read from still gives its number, zero, like with EF Core.
    // The number of changed rows is complete only when the reader of the driver is closed: closing runs the
    // rest of the command.
    private void CheckAtTheEnd()
    {
        if (_checkedUpTo < 0)
        {
            Check();
        }

        if (!_ended)
        {
            _ended = true;
            commands.CheckAffected(shapes, inner.RecordsAffected);
        }
    }

    private void Check()
    {
        // Set before the call: a blocked command must throw once, and not again when the reader closes.
        _checkedUpTo = (shapes.Rows with { UpTo = _count }).RoundedUp().UpTo ?? _count;
        try
        {
            commands.CheckRows(shapes, _count);
        }
        catch (GuardViolationException)
        {
            // The command is blocked already. The dispose of the reader must not throw a second time.
            _ended = true;
            throw;
        }
    }
}
