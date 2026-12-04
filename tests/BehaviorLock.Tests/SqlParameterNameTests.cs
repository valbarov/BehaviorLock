using System.Data.Common;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;

namespace BehaviorLock.Tests;

/// <summary>
/// Npgsql changes <c>@name</c> and <c>:name</c> to a parameter only when the command has a parameter of that
/// name. Otherwise PostgreSQL gets the text as it is, and there <c>@</c> is an operator: <c>@Id</c> is the
/// absolute value of the column <c>Id</c>. So such a name is a placeholder only when the command has it.
/// </summary>
public sealed class SqlParameterNameTests
{
    private const string Endpoint = "GET /users";
    private const string Legal = "SELECT * FROM Users WHERE Id = 5";
    private const string LegalShape = "SELECT * FROM Users WHERE Id = ?";

    private readonly GuardContextAccessor _accessor = new() { Current = new GuardContext(Endpoint) };
    private readonly EndpointProfile _profile = new();

    [Theory]
    [InlineData("@Id")]
    [InlineData(":Id")]
    [InlineData("@Id.x")]
    public void A_name_that_is_no_parameter_of_the_command_changes_the_shape_in_postgresql(string input)
    {
        var commands = Commands();
        using var command = new NpgsqlCommand($"SELECT * FROM Users WHERE Id = {input}");
        command.Parameters.AddWithValue("x", 1);

        Assert.Equal(LegalShape, Shape(commands, new NpgsqlCommand(Legal), SqlDialect.PostgreSql));
        Assert.Equal(command.CommandText, Shape(commands, command, SqlDialect.PostgreSql));
    }

    [Fact]
    public void A_name_that_is_no_parameter_of_the_command_changes_the_shape_in_an_unknown_database()
    {
        var commands = Commands();
        using var command = new SqliteCommand("SELECT * FROM Users WHERE Id = @Id");

        Assert.Equal(command.CommandText, Shape(commands, command, SqlDialect.Unknown));
    }

    [Theory]
    [InlineData("SELECT * FROM Users WHERE Id = @Id", "Id")]
    [InlineData("SELECT * FROM Users WHERE Id = @Id", "@Id")]
    [InlineData("SELECT * FROM Users WHERE Id = @id", "@ID")]
    [InlineData("SELECT * FROM Users WHERE Id = :Id", "Id")]
    [InlineData("SELECT * FROM Users WHERE Id = @Id.x", "Id.x")]
    public void A_name_that_is_a_parameter_of_the_command_becomes_a_placeholder(string sql, string parameter)
    {
        using var command = new NpgsqlCommand(sql);
        command.Parameters.AddWithValue(parameter, 1);

        Assert.Equal(LegalShape, Shape(Commands(), command, SqlDialect.PostgreSql));
    }

    [Fact]
    public void Each_name_must_be_a_parameter()
    {
        using var command = new NpgsqlCommand("SELECT * FROM Users WHERE Id = @id AND Age > @Age");
        command.Parameters.AddWithValue("id", 1);

        Assert.Equal(command.CommandText, Shape(Commands(), command, SqlDialect.PostgreSql));
    }

    [Fact]
    public void A_positional_parameter_needs_no_name_in_postgresql()
    {
        using var command = new NpgsqlCommand("SELECT * FROM Users WHERE Id = $1");
        command.Parameters.Add(new NpgsqlParameter { Value = 1 });

        Assert.Equal(LegalShape, Shape(Commands(), command, SqlDialect.PostgreSql));
    }

    [Fact]
    public void A_variable_is_still_a_placeholder_in_sql_server_and_mysql()
    {
        // There @x is a variable or an error, never code. EF Core declares variables in its batches.
        using var sqlServer = new SqliteCommand("DECLARE @x int; SELECT * FROM Users WHERE Id = @x");
        using var mySql = new MySqlCommand("SELECT * FROM Users WHERE Id = @x");

        Assert.Equal(LegalShape, Shape(Commands(), sqlServer, SqlDialect.SqlServer, statement: 1));
        Assert.Equal(LegalShape, Shape(Commands(), mySql, SqlDialect.MySql));
    }

    [Fact]
    public void A_known_text_is_checked_again_with_the_parameters_of_each_command()
    {
        var commands = Commands();
        using var withParameter = new NpgsqlCommand("SELECT * FROM Users WHERE Id = @Id");
        withParameter.Parameters.AddWithValue("Id", 1);
        using var without = new NpgsqlCommand(withParameter.CommandText);

        // The first command puts the text into the cache. The second one has the same text, but no parameter.
        Assert.Equal(LegalShape, Shape(commands, withParameter, SqlDialect.PostgreSql));
        Assert.Equal(without.CommandText, Shape(commands, without, SqlDialect.PostgreSql));
        Assert.Equal(without.CommandText, commands.ShapesOf(without.CommandText, SqlDialect.PostgreSql, without.Parameters).Statements[0].Key);
    }

    private static string Shape(SqlCommandGuard commands, DbCommand command, SqlDialect dialect, int statement = 0) =>
        commands.Check(command.CommandText, dialect, command.Parameters).Statements[statement].Key;

    private SqlCommandGuard Commands() =>
        new(new AccessGuard(_accessor, _profile, [], new LiveSettings(GuardMode.Learn)), new SqlNormalizer());
}
