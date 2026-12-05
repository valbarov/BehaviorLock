# Known limits

Back to the [overview](../README.md#documentation).

- **Attacks inside the profile pass.** Business logic errors, XSS and most DoS attacks do not change what an
  endpoint touches. Broken authorization passes when the attacker is a legal kind of caller, for example
  one user who reads the data of another user.
- **Callers and limits are only as good as the recording.** They come from the users and the data of your
  tests. See [Callers](checks.md#callers) and [Limits](checks.md#limits).
- **A row limit works after the command has run.** With EF Core it also works only after the app has read
  all the rows. See [Limits](checks.md#limits).
- **A limit for changed rows cannot undo a write without a transaction.** The database gives the number only
  after the command ran. In a transaction the exception makes the app or EF Core roll back. A command in
  auto-commit mode is committed already: the guard stops the request and reports it, but the rows stay
  changed. `ExecuteUpdate`, `ExecuteDelete`, `ExecuteSqlRaw`, plain ADO.NET and Dapper use a transaction only when
  the app opens one. EF Core `SaveChanges` uses none when it sends one command with one statement that changes
  rows, also when this statement inserts many rows. See [Limits](checks.md#limits).
- **Some writes give no count of changed rows.** SQL Server gives none with `SET NOCOUNT ON`, which EF Core
  uses for `SaveChanges`. When the app itself sends `SET NOCOUNT ON` on a connection, the later writes on that
  connection give -1 too, so they get no `affected:` limit. A command that EF Core runs with `ExecuteScalar`
  gives none either. Such a write has no limit. A write inside a stored procedure counts only as far as the
  database reports it.
- **A profile from one major version of EF Core does not match the other one for some commands.** With SQL
  Server, EF Core 11 starts `ExecuteUpdate` and `ExecuteDelete` with `SET NOCOUNT OFF;`. So these commands
  have `sql-batch:` entries with EF Core 11 and a `sql:` entry with EF Core 10. Record the profile again after
  you change the major version, and record with the version of production. See
  [Check the profile in CI](profile.md#check-the-profile-in-ci).
- **Only EF Core, guarded ADO.NET connections and `HttpClient` are covered.** Raw sockets, file access and
  process start are not checked. A few HTTP clients are not covered either; see [Outbound calls](checks.md#outbound-calls).
- **Dapper and plain ADO.NET are checked only on a guarded connection.** A connection that the app creates
  from the driver by itself is not seen. A bulk copy, a `DbBatch` and every other feature that needs the
  connection type of the driver are not checked. See [Dapper and ADO.NET](checks.md#dapper-and-adonet).
- **A stored procedure is one name for the guard.** What it does inside the database is not seen.
- **Redis is covered only with an extra package, and only for StackExchange.Redis.** The guard then checks
  the command and the shape of each key, but not the values. A key part without a digit looks like a name,
  so some apps need their own key rule. See [Redis](redis.md).
- **The guard checks nothing when it runs before routing.** It needs the endpoint of the request, and routing
  chooses it. When the app calls `UseBehaviorLock` before `UseRouting`, every request runs without a check, also
  in `Enforce` mode. The guard cannot see this when the app starts. It logs an error once, after the first
  request that has an endpoint, and it does not stop the app. Middleware after the guard that runs the request
  again, like `UseStatusCodePagesWithReExecute`, gives the same error for the endpoint that it runs. In
  `Learn` mode the guard records no endpoint with the wrong order.
- **An endpoint without a route pattern is not checked.** Such an endpoint comes from other middleware, not
  from routing, and it has no key in the profile. The guard logs a warning once for each such endpoint. A
  request that no endpoint takes, like a 404 or a wrong HTTP method, is normal and gives no log.
- **Code outside a request is checked only inside a scope.** Startup code and a background job without a
  scope are not checked. See [Background jobs](checks.md#background-jobs).
- **No request-wide rollback.** A blocked access never runs, but earlier writes of the same request stay,
  unless the app uses its own transaction.
- **The profile records what the code does, not what it should do.** If a legal request triggers a harmful
  path during recording, that path becomes legal. Review the profile diff.
- **Missing test coverage blocks legal traffic.** A legal path that no test covers gets a 403 in `Enforce` mode.
  Run `Audit` mode with a pending file first; see [Find the gaps in production](profile.md#find-the-gaps-in-production).
- **The startup warning does not see each method of an endpoint that takes every method.** Such an endpoint,
  for example one from `app.Map`, counts as covered when the profile has it with one method. A request with
  another method still has no entry. See [Record the profile from tests](profile.md#record-the-profile-from-tests).
- **Endpoints with the same method and route pattern share one profile entry.** The actions of a conventional
  MVC route each get their own key, but other endpoints do not. For example, two minimal APIs with the same
  pattern and different host rules share one entry, so each may do what the other one records. See
  [The key of an endpoint](profile.md#the-key-of-an-endpoint).
- **The approved file and the mode of an endpoint weaken the guard when they are used without care.**
  An approved attack is legal from then on, and an endpoint with the mode `Off` or `Audit` is not protected.
  Review both in the pull request.
- **One pending file for all instances needs a volume with file locks.** The instances of an app can share
  one pending file; see [Several instances of the app](profile.md#several-instances-of-the-app). Instances
  without such a volume need one file each, or an `IPendingStore` of your own: the package has no store for
  a database or a cache. The shared file was tested with several processes on one machine, not on a
  network share.
- **No tool copies entries from the pending file to the approved file.** This step is done by hand.
- **The limit of an endpoint in the pending file counts per endpoint key.** An endpoint that takes every
  HTTP method, for example one from `app.Map`, gets the key of the method of each request. A client that
  sends many made-up methods gets one limit per method. `PendingLimit` still holds for the whole file, and
  `$dropped` shows each such key. See [Accesses that the file did not keep](profile.md#accesses-that-the-file-did-not-keep).
- **The guard runs inside the app process.** An attacker with full code execution can turn it off.
- **The network can block what the guard cannot see.** The tool `behaviorlock egress` turns the outbound hosts
  of the profile into an allowlist for the network. It covers raw sockets, native code and code execution,
  but only per app and not per endpoint. See [An egress allowlist for the network](egress.md).
- **The SQL normalizer is a small scanner, not a parser.** It has rules for SQLite, SQL Server, PostgreSQL and
  MySQL; see [SQL dialects](checks.md#sql-dialects). CI compares the rules for MySQL 8.4, PostgreSQL 17 and
  SQL Server 2022 with real servers, with random commands. A random test finds many errors, but it does not
  prove that there are none. The rules for parameters, `$` and names in brackets come from the documentation of
  the databases and from Npgsql 10. For SQL Server, CI also runs them on the real server with SqlClient:
  `$IDENTITY`, money such as `$5`, `:name`, `@name`, and names in brackets with a quote or `]]`. For PostgreSQL
  and MySQL they were tested with SQLite, but not yet with real servers.
- **MySQL text in double quotes is never normalized.** MySQL reads `"..."` as a string or as a name, and that
  depends on a setting. The guard keeps it as it is, so each value gives its own shape. Use single quotes.
- **An injection can name a parameter of the command.** `@p0` or `$1` becomes `?` also when an attacker wrote
  it, if the command has that parameter. The value comes from the app, but it can be the value of another
  place. In SQL Server and MySQL, `@x` becomes `?` also without such a parameter: there it is a variable,
  so a value and not code. See [SQL dialects](checks.md#sql-dialects). The rows of a multi-row insert of
  EF Core, which the guard joins into one row, are stricter: each name must be a parameter of the command and
  be in the command only once. So an injection into such a row cannot repeat a parameter. It can still add a
  row with a parameter that the app sends but does not use in its own text. Dapper sends a parameter for each
  property of the parameter object that the text names, also for a name that an injection wrote.
- **The check of `@name` against the parameters needs the normalizer of the package.** An `ISqlNormalizer` of
  your own does not get it. With PostgreSQL or a database that is not known, a command in which such a name
  is not a parameter is kept as it is. This also happens for an array slice like `a[1:n]` in PostgreSQL. For
  a database that is not known, it also happens for a variable that a batch declares, or for an Oracle
  driver that binds by position: give the dialect yourself.
- **A `?` in the text stays `?`.** In PostgreSQL `?`, `?|` and `?&` are JSON operators, and in the shape they
  look like a placeholder. One `?` alone in the place of a value is not valid SQL there.
- **An injection into a command with several statements can add a statement of the same kind.** A statement
  that the endpoint runs only as a command of its own cannot be added to a command; see
  [Commands with several statements](checks.md#commands-with-several-statements). But when the endpoint has
  a legal command with several statements and an injection weakness in it, the injection can add any
  statement that has a `sql-batch:` entry of the endpoint, with its own values. It can also repeat a statement
  of the command. Use parameters, and keep such commands free of text from users.
- **A command that is not normalized contains its values.** They can appear in the log and in the pending file.
- **Each length of a list with literals is its own shape.** Use parameters for lists. Only the rows that
  EF Core sends for several new rows, with the position of each row at its end, become one row.
- **The database check compares the provider and its version only.** It does not see the version of the
  database server or its settings, and both can change the SQL too. For a guarded ADO.NET connection it
  compares only the name of the driver, and only when the first command runs.
