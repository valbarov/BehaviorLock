# What the guard checks

Back to the [overview](../README.md#documentation).

## Dapper and ADO.NET

EF Core tells the guard about each command, so `UseBehaviorLock` on the `DbContext` is all that it needs.
ADO.NET has no such event. So Dapper and code with plain ADO.NET get a guarded connection. It is a
`DbConnection` that holds the connection of the driver and gives every command to the guard before the
command runs.

```csharp
// Register the guarded connection in the place of the connection of the driver.
builder.Services.AddScoped<DbConnection>(services =>
    new NpgsqlConnection(connectionString).WithBehaviorLock(services));

// Or guard a data source. Each of its connections and commands is then guarded.
builder.Services.AddSingleton<DbDataSource>(services =>
    NpgsqlDataSource.Create(connectionString).WithBehaviorLock(services));
```

The code that uses the connection does not change:

```csharp
app.MapGet("/products/search", (string name, DbConnection db) =>
    db.QueryAsync<Product>("SELECT * FROM Products WHERE Name LIKE @name", new { name }));
```

A command gives the same entries as a command of EF Core: one `sql:` entry, or one `sql-batch:` entry per
statement when the command has [several statements](#commands-with-several-statements), one `rows:`
entry when the command has a reader, and one `affected:` entry when the database gives the number of rows that
the command changed. The modes, the pending file, the [scopes](#background-jobs) and the
[SQL dialects](#sql-dialects) work in the same way. An app can use both ways together.

- **A stored procedure is recorded by its name**, for example `sql: procedure dbo.GetOrders`. The guard does
  not see what the procedure does inside the database.
- **The reader stops at the first row over a limit.** The app reads the rows through a reader of the guard.
  So a command that returns too many rows is stopped before the app has read the rest. With EF Core the
  guard knows the number only at the end. See [Limits](#limits).
- **The driver gives the dialect.** The profile names the driver in `$database`, for example `Npgsql`. For a
  driver that the guard does not know, give the dialect yourself:
  `connection.WithBehaviorLock(services, SqlDialect.PostgreSql)`.
- **The guarded connection owns the connection of the driver.** Dispose the guarded one. This closes both.
- **A transaction is guarded too.** A command on `transaction.Connection` is checked, like a command on the
  connection itself.
- **Dapper works as before.** With Npgsql it still sends a list as one array, for `= ANY(@ids)`. With an
  Oracle driver it still binds the parameters by name.

Things to know:

- **Only the guarded connection is checked.** Code that creates a connection of the driver by itself is not
  seen. Give every part of the app the guarded connection, for example through the services as above.
- **To use Dapper on the connection of a `DbContext`, guard that connection**:
  `db.Database.GetDbConnection().WithBehaviorLock(services)`. Do not dispose the result here, because EF Core
  owns that connection. Without this, such a command is not checked: the interceptor sees only the commands
  of EF Core itself.
- **Code that needs the connection type of the driver cannot use the guarded connection.** Examples are
  `SqlBulkCopy`, the binary import of Npgsql, and a cast such as `(SqlConnection)connection`. Such code needs
  the connection of the driver, and what it does there is not checked.
- **The reader is not the reader type of the driver** while the guard checks the rows. A cast such as
  `(SqlDataReader)reader` then fails. With `CheckLimits` set to `false` the app gets the reader of the driver.
- **There is no `DbBatch`.** `CanCreateBatch` is `false`. A batch of the driver would run without a check.
- **The driver is compared with the profile at its first command**, not when the app starts. A driver that
  the profile does not name gives an error in the log. It does not stop the start of the app.

## Outbound calls

The guard checks each outbound HTTP call before it is sent. The entry has the method, the scheme, the host
and the port, for example `http: GET https://hooks.example.com`. The path is not part of it.

- **Every `HttpClient` is covered**, also a client that a package creates by itself with `new HttpClient()`.
  A package that starts to call a new host is stopped, whatever client it uses.
- **Each redirect hop is checked.** A legal host can answer with a redirect to another host, for example to
  an internal address. The second host must be in the profile too, or the call stops there.
- **A blocked call is never sent.** The code that made the call gets a `GuardViolationException`. The
  request is marked as blocked, also when the package catches the exception: it ends with a 403, or with a
  closed connection when the answer has already started.

How it works: the HTTP handlers of .NET (`SocketsHttpHandler` and `HttpClientHandler`) write an event at the
start of each request and of each redirect hop. The guard listens to it. The clients of
`IHttpClientFactory` get a handler of the guard as well, so they are covered with every primary handler.

Things to know:

- **Not covered:** a client that `IHttpClientFactory` did not create and that has a primary handler which
  is not from .NET, for example `WinHttpHandler` or a handler of your own. Raw sockets and other protocols
  are not covered either. See [Known limits](known-limits.md). The network can block them: see
  [An egress allowlist for the network](egress.md).
- **A `traceparent` header can appear.** The event needs an activity for each request. A call inside an
  ASP.NET Core request with logging on has one already. A call without an activity around it, for example in
  a [background job](#background-jobs), now carries a `traceparent` header.
- **The .NET setting `System.Net.Http.EnableActivityPropagation` must stay on.** When an app turns it off,
  the handlers write no event. The guard then logs a warning at startup and checks only the clients of
  `IHttpClientFactory`, without redirect hops.
- A call outside a request and outside a scope is not checked.
- Set `CheckAllHttpClients` to `false` to check only the clients of `IHttpClientFactory`, and only their
  first address.

## Callers

The guard records which kind of caller uses each endpoint. In production it stops a caller of another kind
before the endpoint runs.

| Caller | Entry in the profile |
|---|---|
| Not signed in | `caller: anonymous` |
| Signed in, without a role | `caller: signed in, no role` |
| Signed in, with roles | `caller: signed in, role admin, role support` |
| Signed in, with the claims of `CallerClaims` | `caller: signed in, no role, scope orders.read, scope orders.write` |

This finds an endpoint that forgot its own check. In the sample, `GET /admin/orders` only asks for a
signed-in caller. The tests call it as an admin, so the profile has `caller: signed in, role admin`.
A normal user gets a 403 from the guard.

- **The whole list of roles must match.** A recording with a caller that has the roles `admin` and `support`
  does not allow a caller that has only `support`. Send one legal request for each legal kind of caller.
- **The roles are the role claims of the signed-in user**, sorted by name.
- **Other claims can be part of the caller.** Many APIs use the `scope` claim of a token in place of roles.
  Name such claim types in `CallerClaims`. Their values follow the roles, sorted by type and value. A value
  with spaces counts as a list, so `orders.read orders.write` gives two parts. Like the roles, the whole
  list must match.

  ```json
  "BehaviorLock": { "CallerClaims": [ "scope" ] }
  ```

  Use only claims with few values. A claim that differs for each user, such as the user id or the email,
  gives one kind of caller per user. A change of `CallerClaims` changes the entries, so record the profile again.
- **The guard does not replace authorization.** It runs after it, and it sees only the requests that the
  app lets through.
- **Add the middleware after `UseAuthentication` and `UseAuthorization`.** Before authentication, every
  caller is anonymous. Before authorization, the guard answers 403 where the app answers 401.
- **Record with the callers of production.** Tests that run without sign-in, or with one user for every
  request, record callers that do not fit production. Run `Audit` mode with a pending file first, or set
  `CheckCallers` to `false`.
- An endpoint without a `caller:` entry is not checked for its caller. This is the case for a profile from
  an older version.

## Limits

A request can keep the legal shape and still take far too much. A `%` in a search value returns the whole
table with the same statement. `UPDATE Orders SET Status = ? WHERE CustomerId = ?` with the id of another
customer, who has many orders, changes all of them with the same statement. The guard records three numbers
for this, and it stops a request that passes them.

| Limit | Entry in the profile | When it is checked |
|---|---|---|
| The rows that one command returns | `rows: up to 10 from SELECT * FROM Products WHERE Name LIKE ?` | EF Core: when the reader of the command closes. A [guarded connection](#dapper-and-adonet): while the app reads |
| The rows that one command changes | `affected: up to 1 from DELETE FROM Orders WHERE Id = ?` | Right after the command ran |
| The size of the response body | `response: up to 1000 bytes` | At each write to the body |

The `affected:` entry has the same key as the `rows:` entry of the command: `from` and the statement shapes.
The two are separate limits. A command like `INSERT ... RETURNING Id` can have both.

`Learn` mode rounds each number up to 0, 1, 10, 100, 1000 and so on, and it keeps the highest step that it
saw. So a small change of the test data does not change the profile.

**The limits come from your test data.** A test database is small, so the recorded limits are often lower
than the legal numbers of production. Do this before the limits block requests:

1. Run `Audit` mode with a pending file. See [Find the gaps in production](profile.md#find-the-gaps-in-production).
2. The pending file gets one entry per limit, with the highest step that a request needed, for example
   `rows: up to 1000 from SELECT * FROM Products WHERE Name LIKE ?`.
3. Decide what is legal and copy the entry to the approved file. You can write any number, for example
   `up to 5000`. Of two limits for the same thing, the higher one applies.

**You can enforce everything else first.** Set `EnforceLimits` to `false`. In `Enforce` mode the guard then
still blocks a new SQL shape, a new host and a new kind of caller. A number over a limit is only reported
and written to the pending file, and the request goes on. Set the option back to `true` when the pending
file gets no more limits.

```json
"BehaviorLock": {
  "Mode": "Enforce",
  "EnforceLimits": false,
  "PendingPath": "/var/lib/shop/behavior.lock.pending.json"
}
```

You can change `EnforceLimits` while the app runs, like the mode. So when a limit blocks legal requests, you
can stop that without a new deploy, and the guard still blocks everything else. Each change is logged as a
warning, for example `BehaviorLock EnforceLimits changed from True to False`.
See [Change the mode while the app runs](modes.md#change-the-mode-while-the-app-runs).

What a blocked request looks like:

- **Rows.** With EF Core the guard knows the number only when the app has read the rows, so the command has
  already run. The guard then throws, and the endpoint cannot use or send the rows. The response is 403 with
  an empty body. On a [guarded connection](#dapper-and-adonet) the guard throws at the first row over the
  limit. The command has started, but the app never reads the rest of its rows.
- **Changed rows.** The database gives the number only after the command ran, so the write has happened when
  the guard throws. What stays depends on the transaction:
  - **In a transaction, the write is undone.** The exception stops the code before the commit, and the
    transaction is rolled back. EF Core `SaveChanges` uses a transaction when it sends several commands, or
    one command with several statements that change rows, for example an `UPDATE` and an `INSERT`.
    `ExecuteUpdate`, `ExecuteDelete`, `ExecuteSqlRaw` and a command on a guarded connection run in a
    transaction only when the app opened one.
  - **Without a transaction, the write stays.** The command is committed before the guard knows the number.
    The guard stops the request and reports the number, but it cannot undo the write. This is also the case
    for EF Core `SaveChanges` when it sends one command with one statement that changes rows: EF Core then
    uses no transaction. Such a statement can change many rows. With SQL Server, the new rows of one table
    are one `MERGE`.
  - The response is 403 with an empty body, also when EF Core wraps the exception in a `DbUpdateException`.
- **Response size.** The guard stops the first write that would pass the limit. When nothing was sent yet,
  the response is 403 with an empty body. When a part was sent, the guard closes the connection. The client
  never gets more bytes than the limit.

Things to know:

- **No entry means no limit.** An approved `sql:` line has no row limit until you add a `rows:` line, and no
  limit for changed rows until you add an `affected:` line. A profile from an older version has no limits at
  all. A profile from BehaviorLock 0.3.0 or older has no `affected:` entries. It works as before, and its
  writes have no limit until you record it again.
- **The row count is the number of read calls.** It is one higher than the number of rows when the app reads
  to the end. So a query for one row gets the entry `up to 10`.
- **The count of changed rows is the number that the database gives.** It comes from `ExecuteNonQuery`, from
  `RecordsAffected` of a reader when the reader closes, and on a guarded connection from `ExecuteScalar`.
  EF Core runs `ExecuteUpdate`, `ExecuteDelete` and `ExecuteSqlRaw` with `ExecuteNonQuery`, and `SaveChanges`
  with a reader. A command that EF Core runs with `ExecuteScalar` gives no count. Databases can count in
  different ways, for example the rows that a trigger changes.
- **-1 means that the count is not known.** A `SELECT` gives -1. SQL Server gives -1 for a command with
  `SET NOCOUNT ON`, and EF Core starts the commands of `SaveChanges` for SQL Server with it. The guard then
  records and checks nothing for the command.
- **A write that changed no row in the tests gets `up to 0`.** In `Enforce` mode the same command may then
  change no row at all. Record with test data that the command changes, or approve a higher number.
- **On a guarded connection, `ExecuteScalar` reads its value from a reader of the driver** while the limits
  are checked. `ExecuteScalar` of the driver does not give the count. The value is the same: the first column
  of the first row, or null when there is no row.
- **A command with several statements has one count** of read rows and one count of changed rows. Each belongs
  to all its statements together.
- **A row limit does not protect the database.** A blocked command has run. A blocked `INSERT`, `UPDATE` or
  `DELETE` with `RETURNING` has changed the data, unless the app uses a transaction. With EF Core it does not
  protect the memory of the app either: the rows of a blocked command were in memory. The limit for changed
  rows protects the database only in a transaction: see **Changed rows** above.
- **On a guarded connection, a command far over its limit is reported once per step** when it is not blocked.
  A command with the limit 10 that returns 5000 rows gives three reports in `Audit` mode: `up to 100`,
  `up to 1000` and `up to 10000`. With EF Core it gives only the last one. The pending file keeps the highest
  number in both cases.
- **An error answer counts too.** A validation error can be larger than the legal answer of a small
  endpoint. Record that path with a test, or approve its size.
- **A streaming endpoint has no natural size.** Give it a high limit in the approved file, or its own mode.
- In `Enforce` mode, a response with a size limit starts at its first write or flush. A call to
  `Response.StartAsync` alone does not send the headers.
- Set `CheckLimits` to `false` to turn all three limits off.

## Commands with several statements

A command can have several statements, separated by `;`. EF Core sends such commands for SQL Server, for
example `SET NOCOUNT ON; INSERT ...`, and Dapper sends them for `QueryMultiple`. A stacked injection makes
them too: `5; DELETE FROM Orders WHERE Id = 7` adds a statement to a query that has only one.

So each statement of a command with several statements gets its own kind of entry, `sql-batch:`. A command
with one statement keeps the kind `sql:`.

```json
"POST /orders": [
  "sql-batch: INSERT INTO [Orders] ([Total], [UserId]) OUTPUT INSERTED.[Id] VALUES (?)",
  "sql-batch: SET IMPLICIT_TRANSACTIONS OFF",
  "sql-batch: SET NOCOUNT ON",
  "sql: SELECT [o].[Id], [o].[Total] FROM [Orders] AS [o] WHERE [o].[Id] = ?"
]
```

- **A statement with only a `sql:` entry cannot be part of a command with several statements.** An injection
  that adds a statement to a single query is blocked, also when the added statement is legal for the
  endpoint as a command of its own. The query is now one of several statements, and the profile does not
  have it as a `sql-batch:` entry.
- **A statement with only a `sql-batch:` entry cannot run alone.** It must be in the profile as a `sql:`
  entry for that.
- **The number and the order of the statements do not matter.** Each statement of the command must have a
  `sql-batch:` entry, and that is all. A batch of the data can have more or fewer statements than the
  recording: a recording with two equal `INSERT` statements also allows five of them.
- **The number of new rows of an EF Core save does not change its shape.** With SQL Server, EF Core inserts
  two or more new rows of a table with one `MERGE`, and the guard joins its rows; see
  [SQL dialects](#sql-dialects). But one new row is a plain `INSERT`, with another shape. For a table with a
  trigger, EF Core sends an `INSERT` and a `SELECT` for each of up to three new rows, and a `MERGE` from four
  rows on. So record a save of one row and a save of several rows, and for a table with a trigger also a save
  of four rows or more.
- **What counts as a statement:** the text between two `;`. A `;` inside a string, a comment or a name in
  quotes or brackets does not end a statement. An empty statement does not count, so `SELECT 1;` is one
  statement. A comment after the last `;` is a statement of its own. Equal statements count one by one, so
  three equal `INSERT` statements are a command with several statements.
- **A command that is [not normalized](#sql-dialects) is one `sql:` entry**, also when it has a `;`. The
  entry is the whole text, so only the same text matches it, and an added statement changes the text.
- **A stored procedure is one `sql:` entry.**
- **The `rows:` entry of a command does not change.** It has all the statement shapes of the command, as before.
  The `affected:` entry of the command has the same key.
- **When a `sql-batch:` access is blocked and the profile has the same statement as a `sql:` entry**, the log
  line and the exception get a hint. It says that the profile has the statement only as a command of its own.
  The cause can be an injection, or a profile that an older version recorded; see below.

**A profile from BehaviorLock 0.3.0 or older must be recorded again** when the app sends commands with several
statements. Such a profile has their statements as `sql:` entries, so `Enforce` mode blocks these commands.
With SQL Server, EF Core sends most saves as such commands. With SQLite, EF Core sends one statement per
command, so these entries do not change. An entry of such a command in the approved file needs the kind
`sql-batch:` too; change it by hand.

What is left: an injection into a command that has several statements already can add any statement with a
`sql-batch:` entry of the endpoint, or repeat one. See [Known limits](known-limits.md).

## SQL dialects

The guard replaces each string in the SQL text by `?`. It must find the end of each string exactly where
the database finds it. If it finds another end, it replaces code by `?`, and an injection keeps the legal shape.
Databases read strings and comments in different ways, so the rules come from the provider of the `DbContext`,
or from the driver of a [guarded connection](#dapper-and-adonet):

| Provider or driver | Rules |
|---|---|
| SQLite, Oracle | Standard strings and comments. `[...]` is a name |
| SQL Server | Standard strings. A comment can contain a comment. `[...]` is a name |
| PostgreSQL | `$$...$$` and `$tag$...$tag$` are strings. A comment can contain a comment. Backslash: see below |
| MySQL, MariaDB | `#` starts a comment. Backslash: see below |
| Any other provider | Not known. Every text that databases read in different ways is in doubt |

A name in quotes, backticks or brackets stays in the shape as it is. A quote or `--` inside such a name is
part of the name. A `$` inside a name, as in `a$b`, is part of the name too.

**Only the parameters of the drivers become `?`.** The same text can be code in another database. For
example, `$IDENTITY` is a column in SQL Server, so `WHERE Id = $IDENTITY` is true for each row:

| Provider or driver | Becomes `?` | Stays in the shape |
|---|---|---|
| SQLite, Oracle | `@name`, `:name`, `$name`, `$1` | |
| SQL Server | `@name`. `$12` is money: it becomes `?`, but it is a value and not a parameter | `$name`, `:name` |
| PostgreSQL | `$1`. `@name` and `:name` only when the command has a parameter of that name | `$name` |
| MySQL, MariaDB | `@name` | `$name`, `:name` |
| Any other provider | `@name` and `:name` only when the command has a parameter of that name. `$1` is a value | `$name` |

Npgsql changes `@name` and `:name` to a parameter only when the command has a parameter of that name, with
or without the `@`, in any case. Otherwise it sends the text to PostgreSQL as it is, and there `@` is an
operator: `WHERE Id = @Id` compares `Id` with its absolute value. So the guard compares these names with the
parameters of the command. When one of them is not a parameter, the command is not normalized. A `.` is
part of such a name, as for Npgsql: `@p.x` is the parameter `p.x`.

**When in doubt, the command is not normalized.** MySQL and PostgreSQL read `\'` as a quote inside the string
or as the end of the string. That depends on a setting of the server, which the guard cannot see. So the
guard reads the string both ways. When the two ways end at the same place, the string becomes `?` as usual.
When they end at different places, the guard keeps the whole command as it is, with its values.

A command that is kept as it is only matches a profile entry with the same text. So a fixed command with
parameters still works. A command that is built from user input never matches, and it is reported or blocked.

Two more rules close other ways to keep the shape:

- Only a list of parameters is reduced to one placeholder: `IN (@a, @b, @c)` becomes `IN (?)`. A list with a
  literal keeps its length, because an injection could add a value or a whole `VALUES` row. Money in SQL
  Server, like `$12`, is a literal here.
- One kind of list with literals becomes one row: the rows that EF Core sends to insert several new rows
  with one `MERGE`. Each of these rows ends with its position, so `VALUES (@p0, @p1, 0), (@p2, @p3, 1)`
  becomes `VALUES (?, ?, 0)`. The rows are joined only when all of this is true:
  - The list comes right after `VALUES` and has two rows or more.
  - Each row has the same number of parameters and then one whole number. The numbers are 0, 1, 2 and so
    on, in this order.
  - Each parameter has a plain name like `@p0`, and the command has this name only once.
  - The command has a parameter of each name. If not, the command is not normalized.

  An injection into a position cannot add a row of this form with a parameter of the command, because the
  name is then in the command twice. A literal is always `?` in a shape, so the `0` of the joined row comes
  from no other text.
- Letters directly after a number are not part of the number: `1OR` becomes `?OR`.

## Background jobs

The guard checks a request because the middleware opens a context for it. Code outside a request has no
context: a background job, a message handler, a timer. Open a scope there, and the guard checks the SQL
commands and the outbound calls of that code too.

```csharp
public sealed class NightlyCleanup(GuardScopes scopes, IServiceScopeFactory services) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        using var guarded = scopes.Begin("job nightly-cleanup");
        using var scope = services.CreateScope();

        var db = scope.ServiceProvider.GetRequiredService<ShopDb>();
        await db.Orders.Where(order => order.Total == 0).ExecuteDeleteAsync(stop);
    }
}
```

The name of the scope is its key in the profile, in the place of the endpoint key:

```json
"job nightly-cleanup": [
  "sql: DELETE FROM \"Orders\" AS \"o\" WHERE \"o\".\"Total\" = ?"
]
```

- **Record the job like an endpoint.** A test runs it once in `Learn` mode, for each legal path.
- **A blocked access throws `GuardViolationException`** in the code of the job. There is no response that
  could become a 403. The violation goes to the sinks and to the pending file as usual.
- **A scope can have its own mode**: `scopes.Begin("job nightly-cleanup", GuardMode.Audit)`. The rules are the
  rules of [Mode per endpoint](modes.md#mode-per-endpoint).
- **Use a name that no endpoint has.** A scope with the key of an endpoint shares the profile of that endpoint.
- **Call `Begin` in the method that does the work.** A context that an `async` method sets is not visible
  to its caller. Dispose the scope to end it; the context from before then applies again.
- A scope has no caller and no response, so it has no `caller:` and no `response:` entry. The limits for read
  rows and for changed rows work. A blocked write in a job without a transaction stays, as in a request.
- `EndpointCoverage.FindUnprofiled` does not know the scopes. A scope without a profile can touch nothing
  in `Enforce` mode, so a forgotten recording shows itself at the first run.
