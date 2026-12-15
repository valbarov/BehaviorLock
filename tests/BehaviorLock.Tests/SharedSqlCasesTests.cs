using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace BehaviorLock.Tests;

/// <summary>
/// Runs the cases of <c>spec/cases/sql-shapes.json</c>. Every implementation of BehaviorLock runs the same
/// file, so they all give the same SQL shapes. See <c>spec/sql-shapes.md</c> for the format of a case.
/// A case with a <c>style</c> is for the parameter style of a driver of another stack, so it does not run here.
/// </summary>
public sealed class SharedSqlCasesTests
{
    private const int KnownFormat = 1;

    // The parameter styles of the drivers of other stacks. A case for one of them does not run here.
    private static readonly string[] OtherStyles = ["qmark", "pyformat", "numeric_dollar", "named"];

    private static readonly SharedCase[] Cases = Load();

    private readonly SqlNormalizer _normalizer = new();

    public static TheoryData<int, string> All
    {
        get
        {
            var data = new TheoryData<int, string>();
            for (var i = 0; i < Cases.Length; i++)
            {
                if (!IsForThisStack(Cases[i]))
                {
                    continue;
                }

                data.Add(i, $"{Cases[i].Name} [{string.Join(", ", Cases[i].Dialects)}]");
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(All))]
    public void A_shared_case_gives_its_statements(int index, string name)
    {
        _ = name; // Only for the name of the test.
        var item = Cases[index];
        Assert.NotEmpty(item.Dialects);
        Assert.NotEmpty(item.Statements);

        foreach (var dialect in item.Dialects.Select(Dialect))
        {
            var shapes = Shapes(item.Sql, dialect, item.Parameters);

            Assert.Equal(item.Statements, shapes.Statements.Select(access => access.Key));
            if (item.Parameters is null)
            {
                // Without parameters the case is also a case for the public interface.
                Assert.Equal(item.Statements, ((ISqlNormalizer)_normalizer).Normalize(item.Sql, dialect));
            }

            // One statement is a sql access. Each statement of several is a sql-batch access.
            var kind = item.Statements.Length == 1 ? ResourceAccess.SqlKind : ResourceAccess.SqlBatchKind;
            Assert.All(shapes.Statements, access => Assert.Equal(kind, access.Kind));

            // The limits of a command have one key for all its statements.
            Assert.Equal(item.Statements.Length > 1, item.LimitKey is not null);
            var limitKey = $"from {item.LimitKey ?? item.Statements[0]}";
            Assert.Equal(limitKey, shapes.Rows.Key);
            Assert.Equal(limitKey, shapes.Affected.Key);

            if (item.DiffersFrom is not null)
            {
                Assert.NotEqual(item.Statements, Shapes(item.DiffersFrom, dialect, item.Parameters).Statements.Select(access => access.Key));
            }

            if (item.SameAs is not null)
            {
                Assert.Equal(item.Statements, Shapes(item.SameAs, dialect, item.Parameters).Statements.Select(access => access.Key));
            }
        }
    }

    [Fact]
    public void The_file_has_cases_for_each_dialect()
    {
        var used = Cases.Where(IsForThisStack).SelectMany(item => item.Dialects).Select(Dialect).ToHashSet();

        Assert.Equal(Enum.GetValues<SqlDialect>().ToHashSet(), used);
    }

    [Fact]
    public void Each_case_is_for_a_known_parameter_style()
    {
        Assert.All(Cases, item => Assert.True(item.Style is null or "ado" || OtherStyles.Contains(item.Style), $"The shared cases name a style that is not known: '{item.Style}'."));
        Assert.Contains(Cases, item => !IsForThisStack(item));
    }

    // Without a style a case has the style of the .NET drivers.
    private static bool IsForThisStack(SharedCase item) => item.Style is null or "ado";

    private CommandShapes Shapes(string sql, SqlDialect dialect, string[]? parameters)
    {
        var shapes = CommandShapes.Create(_normalizer, sql, dialect);
        return parameters is null ? shapes : shapes.For(sql, Parameters(parameters));
    }

    private static DbParameterCollection Parameters(string[] names)
    {
        var command = new SqliteCommand();
        foreach (var name in names)
        {
            command.Parameters.Add(new SqliteParameter { ParameterName = name, Value = 1 });
        }

        return command.Parameters;
    }

    private static SqlDialect Dialect(string name) => name switch
    {
        "unknown" => SqlDialect.Unknown,
        "standard" => SqlDialect.Standard,
        "sqlserver" => SqlDialect.SqlServer,
        "postgresql" => SqlDialect.PostgreSql,
        "mysql" => SqlDialect.MySql,
        _ => throw new InvalidOperationException($"The shared cases name a dialect that is not known: '{name}'."),
    };

    private static SharedCase[] Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "spec", "cases", "sql-shapes.json");
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, // A field with a wrong name must not pass.
        };

        var file = JsonSerializer.Deserialize<SharedCaseFile>(File.ReadAllText(path), options)
            ?? throw new InvalidOperationException($"The file '{path}' is empty.");

        if (file.Format != KnownFormat)
        {
            throw new InvalidOperationException($"The file '{path}' has the format {file.Format}, and this test knows the format {KnownFormat}.");
        }

        return file.Cases;
    }

    private sealed record SharedCaseFile(int Format, string About, SharedCase[] Cases);

    private sealed record SharedCase(
        string Group,
        string Name,
        string[] Dialects,
        string? Style,
        string Sql,
        string[]? Parameters,
        string[] Statements,
        string? LimitKey,
        string? DiffersFrom,
        string? SameAs);
}
