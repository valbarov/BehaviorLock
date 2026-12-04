using Microsoft.Data.Sqlite;

namespace BehaviorLock.Tests;

/// <summary>
/// The normalizer must find the end of each string where the database finds it.
/// If it finds another end, it replaces code by a placeholder, and an injection keeps the legal shape.
/// </summary>
public sealed class SqlDialectTests
{
    private const string TwoValues = "SELECT * FROM Users WHERE Name = '{0}' AND City = '{1}'";
    private const string OneValue = "SELECT * FROM Users WHERE Name = '{0}'";

    // A number that the app puts into the text without quotes.
    private const string Numeric = "SELECT * FROM Users WHERE Id = {0}";

    private readonly SqlNormalizer _normalizer = new();

    public static TheoryData<SqlDialect> BackslashDialects => [SqlDialect.MySql, SqlDialect.PostgreSql, SqlDialect.Unknown];

    public static TheoryData<SqlDialect> AllDialects => [.. Enum.GetValues<SqlDialect>()];

    [Theory]
    [MemberData(nameof(BackslashDialects))]
    public void A_backslash_that_hides_code_in_two_values_changes_the_shape(SqlDialect dialect)
    {
        // With backslash escapes the database reads '\' AND City = ' as one string, and then runs OR 1=1.
        var attack = string.Format(TwoValues, @"\", " OR 1=1 -- ");

        Assert.NotEqual(Shape(TwoValues, dialect, "alice", "Paris"), _normalizer.Normalize(attack, dialect));
        Assert.Equal([attack], _normalizer.Normalize(attack, dialect));
    }

    [Theory]
    [MemberData(nameof(BackslashDialects))]
    public void A_backslash_that_hides_code_in_one_value_changes_the_shape(SqlDialect dialect)
    {
        // Without backslash escapes the database reads 'a\' as one string, and then runs OR 1=1.
        var attack = string.Format(OneValue, @"a\' OR 1=1 -- ");

        Assert.NotEqual(Shape(OneValue, dialect, "alice"), _normalizer.Normalize(attack, dialect));
        Assert.Equal([attack], _normalizer.Normalize(attack, dialect));
    }

    [Theory]
    [InlineData(SqlDialect.Standard)]
    [InlineData(SqlDialect.SqlServer)]
    public void A_backslash_is_a_normal_character_without_backslash_escapes(SqlDialect dialect)
    {
        // These databases read '\' as a complete string, so the text below is no injection for them.
        var sql = string.Format(TwoValues, @"\", " OR 1=1 -- ");

        Assert.Equal(Shape(TwoValues, dialect, "alice", "Paris"), _normalizer.Normalize(sql, dialect));
    }

    [Theory]
    [InlineData(SqlDialect.MySql, @"C:\temp\file")]
    [InlineData(SqlDialect.MySql, @"ends with an escaped backslash \\")]
    [InlineData(SqlDialect.PostgreSql, @"100\% sure")]
    [InlineData(SqlDialect.Unknown, @"line\nbreak")]
    public void A_backslash_that_does_not_move_the_end_of_the_string_is_normalized(SqlDialect dialect, string value)
    {
        Assert.Equal(Shape(OneValue, dialect, "alice"), Shape(OneValue, dialect, value));
    }

    [Fact]
    public void A_double_quoted_text_with_a_doubtful_end_is_not_normalized_in_mysql()
    {
        // MySQL reads "..." as a string by default, with backslash escapes.
        const string attack = "SELECT * FROM Users WHERE Name = \"a\\\" OR 1=1 -- \"";

        Assert.Equal([attack], _normalizer.Normalize(attack, SqlDialect.MySql));
    }

    [Fact]
    public void A_hash_starts_a_comment_in_mysql()
    {
        var statements = _normalizer.Normalize("SELECT 1 # it's a comment\nFROM T WHERE a = 'x'", SqlDialect.MySql);

        Assert.Equal(["SELECT ? # it's a comment FROM T WHERE a = ?"], statements);
    }

    [Fact]
    public void A_hash_is_a_normal_character_in_other_databases()
    {
        Assert.Equal(["SELECT * FROM #tmp WHERE a = ?"], _normalizer.Normalize("SELECT * FROM #tmp WHERE a = 'x'", SqlDialect.SqlServer));
        Assert.Equal(["SELECT data #> ? FROM T"], _normalizer.Normalize("SELECT data #> '{a}' FROM T", SqlDialect.PostgreSql));
    }

    [Fact]
    public void A_dollar_quoted_string_is_a_literal_in_postgresql()
    {
        var statements = _normalizer.Normalize("SELECT $$it's$$, $tag$ a $$ b $tag$ FROM T", SqlDialect.PostgreSql);

        Assert.Equal(["SELECT ?, ? FROM T"], statements);
    }

    [Fact]
    public void Code_after_a_dollar_quoted_string_changes_the_shape_in_postgresql()
    {
        const string query = "SELECT * FROM T WHERE a = $${0}$$";

        // The database ends the string at the second $$ and runs OR 1=1.
        var attack = _normalizer.Normalize(string.Format(query, "' $$ OR 1=1 -- '"), SqlDialect.PostgreSql);

        Assert.NotEqual(_normalizer.Normalize(string.Format(query, "5"), SqlDialect.PostgreSql), attack);
        Assert.Contains("OR ?=?", Assert.Single(attack));
    }

    [Fact]
    public void A_dollar_inside_a_name_starts_no_string_in_postgresql()
    {
        var statements = _normalizer.Normalize("SELECT a$b$c FROM T WHERE x = 'y'", SqlDialect.PostgreSql);

        Assert.Equal(["SELECT a$b$c FROM T WHERE x = ?"], statements);
    }

    [Theory]
    [InlineData(SqlDialect.PostgreSql)]
    [InlineData(SqlDialect.SqlServer)]
    public void A_comment_inside_a_comment_ends_with_the_outer_comment(SqlDialect dialect)
    {
        var statements = _normalizer.Normalize("SELECT 1 /* a /* b */ it's */ FROM T WHERE x = 'y'", dialect);

        Assert.Equal(["SELECT ? /* a /* b */ it's */ FROM T WHERE x = ?"], statements);
    }

    [Theory]
    [InlineData(SqlDialect.MySql)]
    [InlineData(SqlDialect.Standard)]
    public void A_comment_ends_at_the_first_end_mark_without_nested_comments(SqlDialect dialect)
    {
        var statements = _normalizer.Normalize("SELECT 1 /* a /* b */ + 2 FROM T", dialect);

        Assert.Equal(["SELECT ? /* a /* b */ + ? FROM T"], statements);
    }

    [Theory]
    [InlineData("SELECT * FROM T WHERE a = $$x$$")]
    [InlineData("SELECT 1 # a comment, or not")]
    [InlineData("SELECT 1 /* a /* b */ c */ FROM T")]
    [InlineData(@"SELECT * FROM T WHERE a = 'x\' OR 1=1 -- '")]
    public void An_unknown_database_keeps_a_command_that_databases_read_in_different_ways(string sql)
    {
        Assert.Equal([sql], _normalizer.Normalize(sql, SqlDialect.Unknown));
    }

    [Fact]
    public void A_command_that_is_not_normalized_is_one_statement()
    {
        const string sql = @"UPDATE T SET a = 1; SELECT * FROM T WHERE b = 'x\' OR c = 'y'";

        Assert.Equal([sql], _normalizer.Normalize(sql, SqlDialect.MySql));
    }

    [Fact]
    public void A_row_of_literals_that_an_injection_adds_changes_the_shape()
    {
        const string insert = "INSERT INTO Users (Name, IsAdmin) VALUES ('{0}', 0)";

        // The value closes its row and adds a second row with IsAdmin = 1.
        var attack = _normalizer.Normalize(string.Format(insert, "a', 1), ('b"), SqlDialect.Standard);

        Assert.NotEqual(_normalizer.Normalize(string.Format(insert, "alice"), SqlDialect.Standard), attack);
        Assert.Equal(["INSERT INTO Users (Name, IsAdmin) VALUES (?, ?), (?, ?)"], attack);
    }

    [Fact]
    public void A_list_with_a_literal_keeps_its_length()
    {
        Assert.Equal(["SELECT * FROM T WHERE Id IN (?, ?, ?)"], _normalizer.Normalize("SELECT * FROM T WHERE Id IN (@a, @b, 3)"));
        Assert.Equal(["SELECT * FROM T WHERE Id IN (?, ?)"], _normalizer.Normalize("SELECT * FROM T WHERE Id IN ('a', 'b')"));
    }

    [Fact]
    public void The_internal_parameter_mark_in_the_input_is_no_parameter()
    {
        var statements = _normalizer.Normalize("SELECT * FROM T WHERE Id IN (\u0001, \u0001)");

        Assert.DoesNotContain("(?)", Assert.Single(statements));
    }

    [Theory]
    [InlineData("12")]
    [InlineData("1.5")]
    [InlineData("1e5")]
    [InlineData("1.5E-3")]
    [InlineData("0x1F")]
    public void A_number_becomes_one_placeholder(string number)
    {
        Assert.Equal(["SELECT * FROM T WHERE a = ?"], _normalizer.Normalize($"SELECT * FROM T WHERE a = {number}"));
    }

    [Fact]
    public void Letters_directly_after_a_number_stay_in_the_shape()
    {
        Assert.Equal(["SELECT * FROM T WHERE a = ?OR b"], _normalizer.Normalize("SELECT * FROM T WHERE a = 1OR b"));
    }

    [Theory]
    [InlineData(SqlDialect.SqlServer, "$IDENTITY")]
    [InlineData(SqlDialect.SqlServer, "$ROWGUID")]
    [InlineData(SqlDialect.SqlServer, "$node_id")]
    [InlineData(SqlDialect.Unknown, "$IDENTITY")]
    [InlineData(SqlDialect.MySql, "$x")]
    [InlineData(SqlDialect.PostgreSql, "$x")]
    public void A_dollar_name_that_the_database_reads_as_a_column_changes_the_shape(SqlDialect dialect, string input)
    {
        // In SQL Server "Id = $IDENTITY" compares the column with itself, so it is true for each row.
        var attack = string.Format(Numeric, input);

        Assert.NotEqual(Shape(Numeric, dialect, 5), _normalizer.Normalize(attack, dialect));
        Assert.Equal([attack], _normalizer.Normalize(attack, dialect));
    }

    [Theory]
    [InlineData(SqlDialect.SqlServer)]
    [InlineData(SqlDialect.Unknown)]
    public void Money_in_sql_server_is_a_value_and_not_a_parameter(SqlDialect dialect)
    {
        // A list of parameters becomes one placeholder. Money is a literal, so the added row must stay visible.
        const string insert = "INSERT INTO Logins (UserId) VALUES ({0})";

        var attack = _normalizer.Normalize(string.Format(insert, "$5), ($6"), dialect);

        Assert.NotEqual(Shape(insert, dialect, 5), attack);
        Assert.Equal(["INSERT INTO Logins (UserId) VALUES (?), (?)"], attack);
        Assert.Equal(["SELECT * FROM T WHERE Id IN (?, ?)"], _normalizer.Normalize("SELECT * FROM T WHERE Id IN ($1, $2)", dialect));
    }

    [Theory]
    [InlineData(SqlDialect.SqlServer)]
    [InlineData(SqlDialect.MySql)]
    public void A_colon_name_is_no_parameter_where_the_drivers_do_not_use_it(SqlDialect dialect)
    {
        Assert.Equal(["SELECT * FROM T WHERE Id = :Id"], _normalizer.Normalize("SELECT * FROM T WHERE Id = :Id", dialect));
    }

    [Theory]
    [MemberData(nameof(AllDialects))]
    public void A_dollar_inside_a_name_is_part_of_the_name(SqlDialect dialect)
    {
        Assert.Equal(["SELECT a$b, V$SESSION.x FROM T WHERE c = ?"], _normalizer.Normalize("SELECT a$b, V$SESSION.x FROM T WHERE c = 1", dialect));
    }

    [Theory]
    [InlineData(SqlDialect.SqlServer)]
    [InlineData(SqlDialect.Standard)]
    public void A_quote_inside_a_name_in_brackets_starts_no_string(SqlDialect dialect)
    {
        // Before, the scanner read "'s] FROM ..." as a string, so it hid everything after it, also an injection.
        const string query = "SELECT Name AS [Customer's Name] FROM T WHERE Id = {0}";

        var attack = _normalizer.Normalize(string.Format(query, "5 OR 1=1"), dialect);

        Assert.NotEqual(Shape(query, dialect, 5), attack);
        Assert.Equal(["SELECT Name AS [Customer's Name] FROM T WHERE Id = ? OR ?=?"], attack);
    }

    [Theory]
    [InlineData(SqlDialect.SqlServer)]
    [InlineData(SqlDialect.Standard)]
    public void A_name_in_brackets_is_kept_as_it_is(SqlDialect dialect)
    {
        Assert.Equal(
            ["SELECT [Address 2], [it''s -- /* @x], [p].[Id] FROM [Order  Lines] AS [p] WHERE [p].[Id] = ?"],
            _normalizer.Normalize("SELECT [Address 2], [it''s -- /* @x], [p].[Id] FROM [Order  Lines] AS [p] WHERE [p].[Id] = @p0", dialect));
    }

    [Theory]
    [InlineData(SqlDialect.SqlServer)]
    [InlineData(SqlDialect.Standard)]
    public void A_double_end_mark_in_brackets_is_not_normalized(SqlDialect dialect)
    {
        // SQL Server reads "a]'b" as one name. SQLite ends the name at the first ']' and starts a string.
        const string sql = "SELECT [a]]' OR 1=1 --] FROM T WHERE Id = 5";

        Assert.Equal([sql], _normalizer.Normalize(sql, dialect));
    }

    [Theory]
    [InlineData("SELECT [it's] FROM T WHERE Id = 5")]
    [InlineData("SELECT data['key'] FROM T WHERE Id = 5")]
    [InlineData("SELECT [a -- b] FROM T WHERE Id = 5")]
    public void An_unknown_database_keeps_brackets_that_databases_read_in_different_ways(string sql)
    {
        Assert.Equal([sql], _normalizer.Normalize(sql, SqlDialect.Unknown));
    }

    [Theory]
    [InlineData(SqlDialect.Unknown)]
    [InlineData(SqlDialect.PostgreSql)]
    [InlineData(SqlDialect.MySql)]
    public void Brackets_without_quotes_are_read_as_usual_where_they_are_no_names(SqlDialect dialect)
    {
        Assert.Equal(["SELECT a[?] FROM T WHERE Id = ?"], _normalizer.Normalize("SELECT a[1] FROM T WHERE Id = 5", dialect));
    }

    [Fact]
    public void A_name_in_brackets_is_read_by_sqlite_as_a_name()
    {
        // SQLite itself shows that the quote in the brackets starts no string: the injection runs.
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        Execute(connection, "CREATE TABLE T (Id INTEGER PRIMARY KEY, a$b INTEGER); INSERT INTO T VALUES (1, 10), (2, 20), (3, 30)");
        const string query = "SELECT a$b AS [it's] FROM T WHERE Id = {0}";

        Assert.Equal(1, Execute(connection, string.Format(query, "1")));
        Assert.Equal(3, Execute(connection, string.Format(query, "1 OR 1=1")));

        Assert.NotEqual(Shape(query, SqlDialect.Standard, "1"), Shape(query, SqlDialect.Standard, "1 OR 1=1"));
    }

    [Theory]
    [InlineData(SqlDialect.SqlServer, "SELECT [p].[Id], [p].[Name] FROM [Products] AS [p] WHERE [p].[Id] = @__id_0 AND [p].[Price] > @p1", "SELECT [p].[Id], [p].[Name] FROM [Products] AS [p] WHERE [p].[Id] = ? AND [p].[Price] > ?")]
    [InlineData(SqlDialect.SqlServer, "SELECT @@ROWCOUNT; SELECT * FROM T WHERE Id IN (@p0, @p1, @p2) AND Name = N'x'", "SELECT @@ROWCOUNT|SELECT * FROM T WHERE Id IN (?) AND Name = N?")]
    [InlineData(SqlDialect.SqlServer, "DECLARE @inserted0 TABLE ([Id] int); INSERT INTO [T] ([A]) OUTPUT INSERTED.[Id] INTO @inserted0 VALUES (@p0)", "DECLARE ? TABLE ([Id] int)|INSERT INTO [T] ([A]) OUTPUT INSERTED.[Id] INTO ? VALUES (?)")]
    [InlineData(SqlDialect.PostgreSql, "SELECT p.\"Id\" FROM \"Products\" AS p WHERE p.\"Id\" = @__id_0 AND p.\"Tags\" @> @tags", "SELECT p.\"Id\" FROM \"Products\" AS p WHERE p.\"Id\" = ? AND p.\"Tags\" @> ?")]
    [InlineData(SqlDialect.PostgreSql, "SELECT * FROM T WHERE Id = ANY(@ids) AND a = $1 AND b = :name AND c::int = $2", "SELECT * FROM T WHERE Id = ANY(?) AND a = ? AND b = ? AND c::int = ?")]
    [InlineData(SqlDialect.PostgreSql, "INSERT INTO t (a) VALUES ($1), ($2), ($3)", "INSERT INTO t (a) VALUES (?)")]
    [InlineData(SqlDialect.MySql, "SELECT `p`.`Id` FROM `Products` AS `p` WHERE `p`.`Id` = @__id_0 AND @@session.sql_mode IS NOT NULL", "SELECT `p`.`Id` FROM `Products` AS `p` WHERE `p`.`Id` = ? AND @@session.sql_mode IS NOT NULL")]
    [InlineData(SqlDialect.MySql, "INSERT INTO t (a, b) VALUES (@p0, @p1), (@p2, @p3)", "INSERT INTO t (a, b) VALUES (?)")]
    [InlineData(SqlDialect.Standard, "SELECT \"p\".\"Id\" FROM \"Products\" AS \"p\" WHERE \"p\".\"Id\" = @__id_0 AND a = $name AND b = :name AND c = $1", "SELECT \"p\".\"Id\" FROM \"Products\" AS \"p\" WHERE \"p\".\"Id\" = ? AND a = ? AND b = ? AND c = ?")]
    [InlineData(SqlDialect.Standard, "SELECT * FROM EMP WHERE ID = :1 AND NAME = :name", "SELECT * FROM EMP WHERE ID = ? AND NAME = ?")]
    [InlineData(SqlDialect.Unknown, "SELECT * FROM T WHERE Id = @p0 AND Name = :name AND x IN (@a, @b)", "SELECT * FROM T WHERE Id = ? AND Name = ? AND x IN (?)")]
    public void The_parameters_of_the_drivers_still_become_placeholders(SqlDialect dialect, string sql, string expected)
    {
        Assert.Equal(expected.Split('|'), _normalizer.Normalize(sql, dialect));
    }

    [Theory]
    [InlineData("Microsoft.EntityFrameworkCore.Sqlite 11.0.0", SqlDialect.Standard)]
    [InlineData("Oracle.EntityFrameworkCore", SqlDialect.Standard)]
    [InlineData("Microsoft.EntityFrameworkCore.SqlServer 11.0.0", SqlDialect.SqlServer)]
    [InlineData("Npgsql.EntityFrameworkCore.PostgreSQL 11.0.0", SqlDialect.PostgreSql)]
    [InlineData("Pomelo.EntityFrameworkCore.MySql 9.0.0", SqlDialect.MySql)]
    [InlineData("MySql.EntityFrameworkCore", SqlDialect.MySql)]
    [InlineData("FirebirdSql.EntityFrameworkCore.Firebird", SqlDialect.Unknown)]
    [InlineData(null, SqlDialect.Unknown)]
    public void The_dialect_comes_from_the_provider(string? provider, SqlDialect expected)
    {
        Assert.Equal(expected, SqlDialects.FromProvider(provider));
    }

    private IReadOnlyList<string> Shape(string query, SqlDialect dialect, params object[] values) =>
        _normalizer.Normalize(string.Format(query, values), dialect);

    // Returns the number of rows.
    private static int Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = 0;
        while (reader.Read())
        {
            rows++;
        }

        return rows;
    }
}
