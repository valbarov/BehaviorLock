namespace BehaviorLock.Tests;

/// <summary>
/// Command texts that EF Core sends for SQL Server. A fake connection took them from the providers
/// Microsoft.EntityFrameworkCore.SqlServer 10.0.15 and 11.0.0: see <see cref="FakeSqlServerConnection"/>.
/// <c>SaveChanges</c> sends the same text with both versions. Only <c>ExecuteUpdate</c> and <c>ExecuteDelete</c>
/// differ. The tables are the ones of <see cref="FakeShopDb"/>. The lines of the texts end with LF, like the ones of
/// the fake connection, so <c>.gitattributes</c> keeps LF in this file on every system.
/// </summary>
internal static class EfCoreSqlServerCommands
{
    /// <summary>One new row: a plain INSERT.</summary>
    public const string Insert1 = """
        SET IMPLICIT_TRANSACTIONS OFF;
        SET NOCOUNT ON;
        INSERT INTO [Products] ([Name], [Price])
        OUTPUT INSERTED.[Id]
        VALUES (@p0, @p1);
        """;

    /// <summary>Two new rows: one MERGE, and each row ends with its position.</summary>
    public const string Insert2 = """
        SET IMPLICIT_TRANSACTIONS OFF;
        SET NOCOUNT ON;
        MERGE [Products] USING (
        VALUES (@p0, @p1, 0),
        (@p2, @p3, 1)) AS i ([Name], [Price], _Position) ON 1=0
        WHEN NOT MATCHED THEN
        INSERT ([Name], [Price])
        VALUES (i.[Name], i.[Price])
        OUTPUT INSERTED.[Id], i._Position;
        """;

    /// <summary>Three new rows.</summary>
    public const string Insert3 = """
        SET IMPLICIT_TRANSACTIONS OFF;
        SET NOCOUNT ON;
        MERGE [Products] USING (
        VALUES (@p0, @p1, 0),
        (@p2, @p3, 1),
        (@p4, @p5, 2)) AS i ([Name], [Price], _Position) ON 1=0
        WHEN NOT MATCHED THEN
        INSERT ([Name], [Price])
        VALUES (i.[Name], i.[Price])
        OUTPUT INSERTED.[Id], i._Position;
        """;

    /// <summary>Five new rows.</summary>
    public const string Insert5 = """
        SET IMPLICIT_TRANSACTIONS OFF;
        SET NOCOUNT ON;
        MERGE [Products] USING (
        VALUES (@p0, @p1, 0),
        (@p2, @p3, 1),
        (@p4, @p5, 2),
        (@p6, @p7, 3),
        (@p8, @p9, 4)) AS i ([Name], [Price], _Position) ON 1=0
        WHEN NOT MATCHED THEN
        INSERT ([Name], [Price])
        VALUES (i.[Name], i.[Price])
        OUTPUT INSERTED.[Id], i._Position;
        """;

    /// <summary>Two new rows of Products and two of Tags: two MERGE statements, in a transaction.</summary>
    public const string TwoTables = """
        SET NOCOUNT ON;
        MERGE [Products] USING (
        VALUES (@p0, @p1, 0),
        (@p2, @p3, 1)) AS i ([Name], [Price], _Position) ON 1=0
        WHEN NOT MATCHED THEN
        INSERT ([Name], [Price])
        VALUES (i.[Name], i.[Price])
        OUTPUT INSERTED.[Id], i._Position;
        MERGE [Tags] USING (
        VALUES (@p4, 0),
        (@p5, 1)) AS i ([Label], _Position) ON 1=0
        WHEN NOT MATCHED THEN
        INSERT ([Label])
        VALUES (i.[Label])
        OUTPUT INSERTED.[Id], i._Position;
        """;

    /// <summary>Three new rows, an update and a delete in one save.</summary>
    public const string InsertsUpdateDelete = """
        SET NOCOUNT ON;
        DELETE FROM [Products]
        OUTPUT 1
        WHERE [Id] = @p0;
        UPDATE [Products] SET [Price] = @p1
        OUTPUT 1
        WHERE [Id] = @p2;
        MERGE [Products] USING (
        VALUES (@p3, @p4, 0),
        (@p5, @p6, 1),
        (@p7, @p8, 2)) AS i ([Name], [Price], _Position) ON 1=0
        WHEN NOT MATCHED THEN
        INSERT ([Name], [Price])
        VALUES (i.[Name], i.[Price])
        OUTPUT INSERTED.[Id], i._Position;
        """;

    /// <summary>An update and one new row in one save.</summary>
    public const string UpdateAndInsert = """
        SET NOCOUNT ON;
        UPDATE [Products] SET [Price] = @p0
        OUTPUT 1
        WHERE [Id] = @p1;
        INSERT INTO [Products] ([Name], [Price])
        OUTPUT INSERTED.[Id]
        VALUES (@p2, @p3);
        """;

    /// <summary>Four new Items: two without a value for the column with a default, then two with one. One MERGE for each set of columns, both from 0.</summary>
    public const string TwoColumnSets = """
        SET NOCOUNT ON;
        MERGE [Items] USING (
        VALUES (@p0, 0),
        (@p1, 1)) AS i ([Name], _Position) ON 1=0
        WHEN NOT MATCHED THEN
        INSERT ([Name])
        VALUES (i.[Name])
        OUTPUT INSERTED.[Id], INSERTED.[Stock], i._Position;
        MERGE [Items] USING (
        VALUES (@p2, @p3, 0),
        (@p4, @p5, 1)) AS i ([Name], [Stock], _Position) ON 1=0
        WHEN NOT MATCHED THEN
        INSERT ([Name], [Stock])
        VALUES (i.[Name], i.[Stock])
        OUTPUT INSERTED.[Id], i._Position;
        """;

    /// <summary>The same four Items in another order: the set of columns changes at each row, so each row is an INSERT of its own.</summary>
    public const string OneInsertPerRow = """
        SET NOCOUNT ON;
        INSERT INTO [Items] ([Name])
        OUTPUT INSERTED.[Id], INSERTED.[Stock]
        VALUES (@p0);
        INSERT INTO [Items] ([Name], [Stock])
        OUTPUT INSERTED.[Id]
        VALUES (@p1, @p2);
        INSERT INTO [Items] ([Name])
        OUTPUT INSERTED.[Id], INSERTED.[Stock]
        VALUES (@p3);
        INSERT INTO [Items] ([Name], [Stock])
        OUTPUT INSERTED.[Id]
        VALUES (@p4, @p5);
        """;

    /// <summary>Three new Codes, a table with a key that the app sets: one INSERT with three rows of parameters, and no OUTPUT.</summary>
    public const string KeyWithoutGeneration = """
        SET IMPLICIT_TRANSACTIONS OFF;
        SET NOCOUNT ON;
        INSERT INTO [Codes] ([Key], [Name])
        VALUES (@p0, @p1),
        (@p2, @p3),
        (@p4, @p5);
        """;

    /// <summary>Two new rows of a table with a trigger: up to three rows, an INSERT and a SELECT for each row.</summary>
    public const string Trigger2 = """
        SET NOCOUNT ON;
        INSERT INTO [Logged] ([Name])
        VALUES (@p0);
        SELECT [Id]
        FROM [Logged]
        WHERE @@ROWCOUNT = 1 AND [Id] = scope_identity();

        INSERT INTO [Logged] ([Name])
        VALUES (@p1);
        SELECT [Id]
        FROM [Logged]
        WHERE @@ROWCOUNT = 1 AND [Id] = scope_identity();
        """;

    /// <summary>Three new rows of a table with a trigger.</summary>
    public const string Trigger3 = """
        SET NOCOUNT ON;
        INSERT INTO [Logged] ([Name])
        VALUES (@p0);
        SELECT [Id]
        FROM [Logged]
        WHERE @@ROWCOUNT = 1 AND [Id] = scope_identity();

        INSERT INTO [Logged] ([Name])
        VALUES (@p1);
        SELECT [Id]
        FROM [Logged]
        WHERE @@ROWCOUNT = 1 AND [Id] = scope_identity();

        INSERT INTO [Logged] ([Name])
        VALUES (@p2);
        SELECT [Id]
        FROM [Logged]
        WHERE @@ROWCOUNT = 1 AND [Id] = scope_identity();
        """;

    /// <summary>Five new rows of a table with a trigger: from four rows on, one MERGE that writes the new keys INTO a table variable.</summary>
    public const string Trigger5 = """
        SET NOCOUNT ON;
        DECLARE @inserted0 TABLE ([Id] int, [_Position] [int]);
        MERGE [Logged] USING (
        VALUES (@p0, 0),
        (@p1, 1),
        (@p2, 2),
        (@p3, 3),
        (@p4, 4)) AS i ([Name], _Position) ON 1=0
        WHEN NOT MATCHED THEN
        INSERT ([Name])
        VALUES (i.[Name])
        OUTPUT INSERTED.[Id], i._Position
        INTO @inserted0;

        SELECT [i].[Id] FROM @inserted0 i
        ORDER BY [i].[_Position];
        """;

    /// <summary>ExecuteUpdate with EF Core 10: one statement.</summary>
    public const string ExecuteUpdate10 = """
        UPDATE [p]
        SET [p].[Name] = [p].[Name] + N'!'
        FROM [Products] AS [p]
        WHERE [p].[Price] <= @upToPrice
        """;

    /// <summary>ExecuteUpdate with EF Core 11: it starts with SET NOCOUNT OFF.</summary>
    public const string ExecuteUpdate11 = """
        SET NOCOUNT OFF;
        UPDATE [p]
        SET [p].[Name] = [p].[Name] + N'!'
        FROM [Products] AS [p]
        WHERE [p].[Price] <= @upToPrice
        """;

    /// <summary>ExecuteDelete with EF Core 10: one statement.</summary>
    public const string ExecuteDelete10 = """
        DELETE FROM [p]
        FROM [Products] AS [p]
        WHERE [p].[Price] <= @upToPrice
        """;

    /// <summary>ExecuteDelete with EF Core 11: it starts with SET NOCOUNT OFF.</summary>
    public const string ExecuteDelete11 = """
        SET NOCOUNT OFF;
        DELETE FROM [p]
        FROM [Products] AS [p]
        WHERE [p].[Price] <= @upToPrice
        """;

    /// <summary>
    /// Fifty new rows. A command of EF Core for SQL Server has at most 42 changes by default, so the save sends
    /// two commands, with 42 and 8 rows, in a transaction.
    /// </summary>
    public static readonly string[] Insert50 =
    [
        """
        SET IMPLICIT_TRANSACTIONS OFF;
        SET NOCOUNT ON;
        MERGE [Products] USING (
        VALUES (@p0, @p1, 0),
        (@p2, @p3, 1),
        (@p4, @p5, 2),
        (@p6, @p7, 3),
        (@p8, @p9, 4),
        (@p10, @p11, 5),
        (@p12, @p13, 6),
        (@p14, @p15, 7),
        (@p16, @p17, 8),
        (@p18, @p19, 9),
        (@p20, @p21, 10),
        (@p22, @p23, 11),
        (@p24, @p25, 12),
        (@p26, @p27, 13),
        (@p28, @p29, 14),
        (@p30, @p31, 15),
        (@p32, @p33, 16),
        (@p34, @p35, 17),
        (@p36, @p37, 18),
        (@p38, @p39, 19),
        (@p40, @p41, 20),
        (@p42, @p43, 21),
        (@p44, @p45, 22),
        (@p46, @p47, 23),
        (@p48, @p49, 24),
        (@p50, @p51, 25),
        (@p52, @p53, 26),
        (@p54, @p55, 27),
        (@p56, @p57, 28),
        (@p58, @p59, 29),
        (@p60, @p61, 30),
        (@p62, @p63, 31),
        (@p64, @p65, 32),
        (@p66, @p67, 33),
        (@p68, @p69, 34),
        (@p70, @p71, 35),
        (@p72, @p73, 36),
        (@p74, @p75, 37),
        (@p76, @p77, 38),
        (@p78, @p79, 39),
        (@p80, @p81, 40),
        (@p82, @p83, 41)) AS i ([Name], [Price], _Position) ON 1=0
        WHEN NOT MATCHED THEN
        INSERT ([Name], [Price])
        VALUES (i.[Name], i.[Price])
        OUTPUT INSERTED.[Id], i._Position;
        """,
        """
        SET IMPLICIT_TRANSACTIONS OFF;
        SET NOCOUNT ON;
        MERGE [Products] USING (
        VALUES (@p0, @p1, 0),
        (@p2, @p3, 1),
        (@p4, @p5, 2),
        (@p6, @p7, 3),
        (@p8, @p9, 4),
        (@p10, @p11, 5),
        (@p12, @p13, 6),
        (@p14, @p15, 7)) AS i ([Name], [Price], _Position) ON 1=0
        WHEN NOT MATCHED THEN
        INSERT ([Name], [Price])
        VALUES (i.[Name], i.[Price])
        OUTPUT INSERTED.[Id], i._Position;
        """,
    ];
}
