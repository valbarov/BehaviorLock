using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace BehaviorLock.Tests;

/// <summary>A row of the table Products of <see cref="FakeShopDb"/>, with a key that the database makes.</summary>
public sealed class FakeProduct
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    public int Price { get; set; }
}

/// <summary>A row of the table Tags.</summary>
public sealed class FakeTag
{
    public int Id { get; set; }

    public string Label { get; set; } = "";
}

/// <summary>A row of the table Items. The column Stock has a default value in the database.</summary>
public sealed class FakeItem
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    public int Stock { get; set; }
}

/// <summary>A row of the table Codes, with a key that the app sets.</summary>
public sealed class FakeCode
{
    public string Key { get; set; } = "";

    public string Name { get; set; } = "";
}

/// <summary>A row of the table Logged, which has a trigger.</summary>
public sealed class FakeLogged
{
    public int Id { get; set; }

    public string Name { get; set; } = "";
}

/// <summary>A context for the EF Core provider of SQL Server, for a <see cref="FakeSqlServerConnection"/>.</summary>
public sealed class FakeShopDb(DbContextOptions<FakeShopDb> options) : DbContext(options)
{
    public DbSet<FakeProduct> Products => Set<FakeProduct>();

    public DbSet<FakeTag> Tags => Set<FakeTag>();

    public DbSet<FakeItem> Items => Set<FakeItem>();

    public DbSet<FakeCode> Codes => Set<FakeCode>();

    public DbSet<FakeLogged> Logged => Set<FakeLogged>();

    /// <summary>A context over a new fake connection, without the guard.</summary>
    public static FakeShopDb Create(FakeSqlServerConnection connection) =>
        new(new DbContextOptionsBuilder<FakeShopDb>().UseSqlServer(connection).Options);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<FakeProduct>().ToTable("Products");
        modelBuilder.Entity<FakeTag>().ToTable("Tags");
        modelBuilder.Entity<FakeItem>().ToTable("Items").Property(item => item.Stock).HasDefaultValue(5);
        modelBuilder.Entity<FakeCode>().ToTable("Codes").HasKey(code => code.Key);
        modelBuilder.Entity<FakeLogged>().ToTable("Logged", table => table.HasTrigger("Logged_Audit"));
    }
}

/// <summary>
/// A connection that acts like SQL Server, without a server. It keeps the text of each command and says when a
/// transaction starts. A reader gives the rows that EF Core waits for: a new key for each new row, and the
/// position of the row for a <c>MERGE</c>. Like SQL Server with <c>SET NOCOUNT ON</c>, a reader gives -1 changed
/// rows. <c>ExecuteNonQuery</c> gives 3. So the EF Core provider of SQL Server can run <c>SaveChanges</c>,
/// <c>ExecuteUpdate</c> and <c>ExecuteDelete</c> and send the SQL that it sends to a real server.
/// </summary>
public sealed partial class FakeSqlServerConnection : DbConnection
{
    private ConnectionState _state = ConnectionState.Closed;

    /// <summary>The text of each command, and <see cref="TransactionStart"/> for each transaction, in order.</summary>
    public List<string> Log { get; } = [];

    /// <summary>The text of each command, with LF line ends.</summary>
    public IEnumerable<string> Commands => Log.Where(line => line != TransactionStart);

    public const string TransactionStart = "-- BEGIN TRANSACTION";

    [AllowNull]
    public override string ConnectionString { get; set; } = "Server=fake;Database=fake;TrustServerCertificate=true";

    public override string Database => "fake";

    public override string DataSource => "fake";

    public override string ServerVersion => "16.00.1000";

    public override ConnectionState State => _state;

    public override void ChangeDatabase(string databaseName)
    {
    }

    public override void Close() => _state = ConnectionState.Closed;

    public override void Open() => _state = ConnectionState.Open;

    protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel)
    {
        Log.Add(TransactionStart);
        return new FakeTransaction(this);
    }

    protected override DbCommand CreateDbCommand() => new FakeCommand(this);

    private sealed class FakeTransaction(FakeSqlServerConnection connection) : DbTransaction
    {
        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection DbConnection => connection;

        public override void Commit()
        {
        }

        public override void Rollback()
        {
        }
    }

    private sealed partial class FakeCommand(FakeSqlServerConnection connection) : DbCommand
    {
        private static int _nextId = 1000;

        private readonly DbParameterCollection _parameters = new SqlCommand().Parameters;

        [AllowNull]
        public override string CommandText { get; set; } = "";

        public override int CommandTimeout { get; set; }

        public override CommandType CommandType { get; set; }

        public override bool DesignTimeVisible { get; set; }

        public override UpdateRowSource UpdatedRowSource { get; set; }

        protected override DbConnection? DbConnection { get; set; }

        protected override DbParameterCollection DbParameterCollection => _parameters;

        protected override DbTransaction? DbTransaction { get; set; }

        public override void Cancel()
        {
        }

        public override void Prepare()
        {
        }

        public override int ExecuteNonQuery()
        {
            Write();
            return 3;
        }

        public override object? ExecuteScalar()
        {
            Write();
            return null;
        }

        protected override DbParameter CreateDbParameter() => new SqlParameter();

        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
        {
            Write();
            var results = new DataSet();
            foreach (var part in StatementEnd().Split(CommandText))
            {
                var statement = part.Trim();
                var output = Output().Match(statement);
                if (statement.StartsWith("MERGE", StringComparison.Ordinal) || statement.StartsWith("INSERT", StringComparison.Ordinal))
                {
                    if (output.Success)
                    {
                        // One row of new values for each new row: the position for i._Position, else a new key.
                        var columns = output.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries);
                        var table = Table(results, columns);
                        var rows = Math.Max(1, Row().Matches(statement).Count);
                        for (var row = 0; row < rows; row++)
                        {
                            table.Rows.Add([.. columns.Select(column => (object)(column.EndsWith("_Position", StringComparison.Ordinal) ? row : Interlocked.Increment(ref _nextId)))]);
                        }
                    }
                }
                else if (output.Success)
                {
                    // An UPDATE or a DELETE with OUTPUT 1 gives one row when it changed the row.
                    Table(results, ["changed"]).Rows.Add(1);
                }
                else if (statement.StartsWith("SELECT", StringComparison.Ordinal) && statement.Contains("scope_identity()", StringComparison.Ordinal))
                {
                    // The key of the row that the INSERT before made, for a table with a trigger.
                    Table(results, ["Id"]).Rows.Add(Interlocked.Increment(ref _nextId));
                }
            }

            // A reader needs one table at least, also for a command without rows.
            if (results.Tables.Count == 0)
            {
                results.Tables.Add();
            }

            return new FakeReader(results.CreateDataReader());
        }

        private static DataTable Table(DataSet results, string[] columns)
        {
            var table = results.Tables.Add();
            foreach (var column in columns)
            {
                table.Columns.Add(column, typeof(int));
            }

            return table;
        }

        private void Write()
        {
            connection.Log.Add(CommandText.Replace("\r\n", "\n", StringComparison.Ordinal));
        }

        [GeneratedRegex(@";\r?\n")]
        private static partial Regex StatementEnd();

        // The OUTPUT clause that sends rows back, not the one that writes them INTO a table.
        [GeneratedRegex(@"OUTPUT (.*?)(?:\r?\n|$)", RegexOptions.Singleline)]
        private static partial Regex Output();

        // A row of parameters, with or without its position at the end.
        [GeneratedRegex(@"\((?:@p\d+, )*(?:@p\d+|\d+)\)")]
        private static partial Regex Row();
    }

    /// <summary>The reader of a data set, but with -1 changed rows, as SQL Server gives with <c>SET NOCOUNT ON</c>.</summary>
    private sealed class FakeReader(DataTableReader reader) : DbDataReader
    {
        public override int Depth => reader.Depth;

        public override int FieldCount => reader.FieldCount;

        public override bool HasRows => reader.HasRows;

        public override bool IsClosed => reader.IsClosed;

        public override int RecordsAffected => -1;

        public override object this[int ordinal] => reader[ordinal];

        public override object this[string name] => reader[name];

        public override bool GetBoolean(int ordinal) => reader.GetBoolean(ordinal);

        public override byte GetByte(int ordinal) => reader.GetByte(ordinal);

        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) =>
            reader.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);

        public override char GetChar(int ordinal) => reader.GetChar(ordinal);

        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) =>
            reader.GetChars(ordinal, dataOffset, buffer, bufferOffset, length);

        public override string GetDataTypeName(int ordinal) => reader.GetDataTypeName(ordinal);

        public override DateTime GetDateTime(int ordinal) => reader.GetDateTime(ordinal);

        public override decimal GetDecimal(int ordinal) => reader.GetDecimal(ordinal);

        public override double GetDouble(int ordinal) => reader.GetDouble(ordinal);

        public override IEnumerator GetEnumerator() => reader.GetEnumerator();

        public override Type GetFieldType(int ordinal) => reader.GetFieldType(ordinal);

        public override float GetFloat(int ordinal) => reader.GetFloat(ordinal);

        public override Guid GetGuid(int ordinal) => reader.GetGuid(ordinal);

        public override short GetInt16(int ordinal) => reader.GetInt16(ordinal);

        public override int GetInt32(int ordinal) => reader.GetInt32(ordinal);

        public override long GetInt64(int ordinal) => reader.GetInt64(ordinal);

        public override string GetName(int ordinal) => reader.GetName(ordinal);

        public override int GetOrdinal(string name) => reader.GetOrdinal(name);

        public override string GetString(int ordinal) => reader.GetString(ordinal);

        public override object GetValue(int ordinal) => reader.GetValue(ordinal);

        public override int GetValues(object[] values) => reader.GetValues(values);

        public override bool IsDBNull(int ordinal) => reader.IsDBNull(ordinal);

        public override bool NextResult() => reader.NextResult();

        public override bool Read() => reader.Read();

        public override void Close() => reader.Close();
    }
}
