# Changelog

All notable changes of the packages are listed here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the versions follow
[Semantic Versioning](https://semver.org/spec/v2.0.0.html).

While the version is below 1.0.0, a new minor version can break the public types, the options and the format
of the profile file. Each such change is listed under **Changed** or **Removed**.

## [Unreleased]

### Fixed

- **A failed save of the profile is not tried again.** `WebApplicationFactory` stops a host twice in parallel.
  When the save in `Learn` mode failed in the first stop, the second stop saved again, also after
  `DisposeAsync` had returned with the exception. So a test that then deleted its directory could fail, or find
  the directory and a new profile file there again. Now the second stop fails with the same exception and
  writes nothing.

## [0.4.0] - 2026-12-04

This version closes ways around the guard and makes the profile more exact. Record the profile again after
the update: a command with several statements now has `sql-batch:` entries, a command that changes rows has an
`affected:` limit, some SQL shapes changed, and an action of a conventional MVC route has a new key. Read
**Changed** before you update an app that runs in `Enforce` mode.

### Added

- **Build provenance for the packages.** The release workflow now attests the build provenance of each package
  and symbol package. Run `gh attestation verify <file> --repo valbarov/BehaviorLock` on a file from the GitHub
  release to check that the release workflow of this repository built it from the tagged commit. A package from
  nuget.org is not the same file, because nuget.org adds its own signature. See
  [Security policy](SECURITY.md#check-that-a-package-comes-from-this-repository).
- **The profile file says its format.** Each file that the guard writes now starts with the key `$format`, for
  example `"$format": [ "2" ]`. Before, the guard could not tell a profile of an older version from a profile
  that somebody changed. A file without the key has the format 1, the format of version 0.3.0, and it still
  loads. When the app starts with a profile of an older format, the guard logs one warning that names both
  formats and says to record the profile again. When the profile has a newer format than the guard knows,
  `Enforce` mode does not start, because an older version cannot check a newer profile safely. The other modes
  start and log a warning, and a running app does not change to `Enforce` mode. The pending file gets the key
  too. In the approved file it is optional. The guard never reads the key as an endpoint, and the tool
  `behaviorlock egress` skips it. A file without endpoints and a profile from a store of your own are not
  compared. See [Format of the profile file](docs/profile.md#format-of-the-profile-file).
- **An error for `Learn` mode in production.** `Learn` mode allows every access and adds it to the profile. So
  when an app starts in `Learn` mode in the `Production` environment, for example after a wrong configuration,
  the guard protects nothing, and the requests of an attacker become legal entries. Before, nothing said so.
  Now the guard logs an error at the start. The new option `AllowLearnInProduction`, `true` by default, makes
  such a start fail when it is `false`. A running app cannot change to `Learn` mode, so the start is the only
  place to check. See [Learn mode in production](docs/modes.md#learn-mode-in-production).

- **A limit for the rows that one command changes.** Before, an `INSERT`, `UPDATE` or `DELETE` with a legal
  shape could change any number of rows, for example `UPDATE Orders SET Status = ? WHERE CustomerId = ?` with
  the id of another customer. Now `Learn` mode records the highest number per command, like the `rows:` limit
  for read rows, for example `affected: up to 1 from DELETE FROM Orders WHERE Id = ?`. The entry has the same
  key as the `rows:` entry of the command. The number is rounded up in the same steps, and `CheckLimits`,
  `EnforceLimits`, the pending file, the approved file and the metrics work as for the other limits. The
  number comes from `ExecuteNonQuery`, from `RecordsAffected` of a reader when it closes, and on a guarded
  connection from `ExecuteScalar`. So it covers EF Core `ExecuteUpdate`, `ExecuteDelete`, `ExecuteSqlRaw` and
  `SaveChanges`, Dapper and plain ADO.NET. -1, which means that the number is not known, is ignored. The
  database gives the number only after the command ran. In a transaction the exception makes the app or
  EF Core roll back; EF Core `SaveChanges` uses a transaction only when it sends several commands, or one
  command with several statements that change rows. In
  auto-commit mode the write stays: the guard stops the request with a 403 and reports
  it, but it cannot undo the write. A profile from an older version has no `affected:` entries and works as
  before, without this limit. A new recording adds the entries. `ResourceAccess.Affected` is new. On a guarded
  connection, `ExecuteScalar` now reads its value from a reader of the driver while the limits are checked.
  See [Limits](docs/checks.md#limits).
- **The option `PendingLimitPerEndpoint`: a limit per endpoint in the pending file.** It is the largest
  number of accesses of one endpoint, of all instances together. Not set means 50, or `PendingLimit` when
  that is smaller. With the default `PendingLimit` of 1000, at least 20 endpoints fit in the file.
  `PendingLimit` stays the limit of the whole file. Accesses over a limit are counted per endpoint in the
  new key `$dropped` of the pending file, in the new counter `behaviorlock.pending.dropped` with the tags
  `behaviorlock.endpoint` and `behaviorlock.limit`, and in a warning that comes once per endpoint. The new
  members `EndpointProfile.DroppedAccesses` and `EndpointProfile.AddDroppedAccesses` let a pending store of
  your own keep the numbers. See
  [Accesses that the file did not keep](docs/profile.md#accesses-that-the-file-did-not-keep).

### Fixed

- **A save of EF Core with another number of new rows than in the recording passes with SQL Server.** EF Core
  inserts two or more new rows of a table with one `MERGE`, and each row of its `VALUES` list ends with the
  position of the row: `VALUES (@p0, @p1, 0), (@p2, @p3, 1)`. A list with a literal keeps its length, so
  each number of rows had its own shape, and `Enforce` mode blocked an order with three items when the tests
  recorded one with two. The `rows:` limit of each number of rows was a separate entry too. Now such rows
  become one row, `VALUES (?, ?, 0)`, so the statement and its limits have one entry for any number of new
  rows. Version 0.3.0 has this problem too. The rows are joined only when the list comes right after `VALUES`,
  each row has the same number of parameters and then its position, the positions are 0, 1, 2 and so on,
  and each parameter is a plain name that the command has only once. The command must have a parameter of
  each such name; if not, it is not normalized. So an injection into a position cannot add a row with the
  values of another row, and other lists with literals keep their length as before. One new row is still a
  plain `INSERT` with its own shape. See [SQL dialects](docs/checks.md#sql-dialects).
- **A profile file that cannot be read gives an error that names the file.** Before, a JSON error in the
  profile or in the approved file stopped the start with an error of the JSON reader, like
  `'}' is invalid after a value. LineNumber: 12`, without the name of the file. Now the error names the full
  path, the line and the position counted from 1, and what to do. The same holds for the pending file and for
  the tool `behaviorlock egress`. Such a file still stops the start in every mode, and the guard never uses an
  empty profile in its place. An empty file is now an error of its own. A byte order mark at the start of the
  file is allowed. See [Format of the profile file](docs/profile.md#format-of-the-profile-file).
- **The package descriptions no longer say that the guard blocks everything else.** They now name what it
  checks: SQL commands, outbound HTTP calls, the kind of caller and the limits, and Redis commands with the
  Redis package. The guard does not check file access, process start or code outside a scope; see
  [Known limits](docs/known-limits.md).
- **An attack on one endpoint no longer fills the whole pending file.** Each blocked injection attempt can
  give a new SQL shape. Before, a scanner that hit one endpoint filled all `PendingLimit` places (default
  1000) in seconds. After that, the real gaps of every other endpoint were not written, so the file did not
  show them, and most of its content came from the attacker. Now one endpoint gets at most
  `PendingLimitPerEndpoint` places (default 50), and `$dropped` says that its list is not complete. No
  entry ever pushes out another one, so an attacker cannot remove the entries that are in the file. This
  also holds for a file that several instances share: each instance adds its accesses in sorted order while
  they fit, and the numbers of dropped accesses of all instances are added up.
- **A higher number for a limit in the pending file is written also when the file is full.** A limit has
  one entry whatever its number, so a higher number takes no new place. Before, it was dropped when the file
  was full.

- **Each action of a conventional MVC route has its own profile entry.** With a route like
  `{controller=Home}/{action=Index}/{id?}`, all actions share the same route pattern. Before, they all had one
  key per HTTP method, so each action could do what any other action of the route recorded. The key now also
  names the controller and the action, and the area or page when the pattern has them as route parameters,
  for example `GET {controller=Home}/{action=Index}/{id?} (controller: Home, action: Secret)`. See
  [The key of an endpoint](docs/profile.md#the-key-of-an-endpoint).
- **The startup warning and `EndpointCoverage.FindUnprofiled` name the endpoints that take every HTTP method.**
  An endpoint from `app.Map` or `MapFallback`, or a conventional MVC action without an attribute like
  `[HttpGet]`, has no fixed method. Before, such an endpoint was never named, so the coverage looked complete
  when it was not. Now it is named when the profile does not have it with any method, with `*` as the method,
  for example `* /reports`. The key that the guard uses for a request does not change. See
  [Record the profile from tests](docs/profile.md#record-the-profile-from-tests).
- **The guard logs an error when it runs before routing.** When an app called `UseBehaviorLock` before
  `UseRouting`, the guard saw no endpoint and checked no request, also in `Enforce` mode, and nothing said so.
  Now the guard logs an error once, after the first request that routing gave an endpoint. Middleware after the
  guard that runs the request again, like `UseStatusCodePagesWithReExecute`, gives the same error. An endpoint
  without a route pattern, which other middleware can set, gets a warning once, because it is not checked.
  A 404 or a wrong HTTP method gives no log. See [Known limits](docs/known-limits.md).
- **Several hosts can record the profile at the same time.** Before, each host in `Learn` mode wrote its
  own profile over the file when it stopped. So when test classes with their own `WebApplicationFactory` ran
  in parallel, the last host won, and the entries of the other hosts were lost. A reader could also get a
  half-written file. Now a host holds a lock file next to the profile, reads the file as it is now, adds its
  own entries and keeps the higher limit, and replaces the file in one step. The result does not depend on
  the order in which the hosts stop. This also works between processes. The lock file has the name of the
  profile with `.lock` at the end; add it to `.gitignore`. When the file on disk is not valid JSON, or the
  lock file is not free within 30 seconds, the stop of the host fails with an error that names the file, and
  the file is not changed. `IProfileStore` does not change. See
  [Check the profile in CI](docs/profile.md#check-the-profile-in-ci).
- **The SQL normalizer replaces only real parameters by `?`.** Before, `@name`, `:name` and `$name` became
  `?` in every dialect. So an injection that the database reads as code kept the legal shape. In SQL Server,
  `WHERE Id = $IDENTITY` is true for each row. In PostgreSQL, `WHERE Id = @Id` compares `Id` with its absolute
  value, because Npgsql sends `@Id` as it is when the command has no parameter `Id`. Money in SQL Server, like
  `$5`, counted as a parameter, so an injection could add rows to `VALUES (5)` and keep the shape. Now each
  dialect has its own parameters, and with PostgreSQL and a database that is not known, `@name` and `:name`
  must be parameters of the command. See [SQL dialects](docs/checks.md#sql-dialects).
- **A quote inside a name in brackets starts no string.** In SQL Server and SQLite, `[Customer's Name]` is a
  name. Before, the normalizer read a string from the quote on, so it replaced the rest of the statement by
  `?`, also an injection in it. Now the name stays in the shape as it is.
- **A stacked injection can no longer add a statement that the endpoint runs elsewhere.** Before, each
  statement of a command was checked alone against all `sql:` entries of the endpoint. So an injection into a
  single query, like `5; DELETE FROM Orders WHERE Id = 7`, passed when the endpoint also ran
  `DELETE FROM Orders WHERE Id = ?` as a command of its own, with values that the attacker chose. Now each
  statement of a command with several statements is a `sql-batch:` access, and a command with one statement
  stays a `sql:` access. The query of the example is then a `sql-batch:` access that the profile does not
  have, and the command is blocked before it runs. In the same way, a statement that the profile has only as
  a part of such a command cannot run alone. An injection into a command that has several statements already
  can still add any statement with a `sql-batch:` entry of the endpoint; see [Known limits](docs/known-limits.md).
  The new method `ResourceAccess.SqlBatch` gives such an access. The new property `GuardViolation.Hint` has a
  hint for some violations, and the log line and the exception message show it. See
  [Commands with several statements](docs/checks.md#commands-with-several-statements).

### Changed

- **A profile file with a wrong shape stops the start with a clear error.** This holds for the profile, the
  approved file and the pending file. Before, an endpoint with `null` in place of its list, or `null` as an
  entry, stopped the start with a `NullReferenceException`. A key that was in the file twice gave only one of
  its two lists. An entry without a kind, like `SELECT 1` in place of `sql: SELECT 1`, was kept and matched
  nothing. Now each of them gives an `InvalidDataException` with the path, the line and the position. An entry
  of an endpoint must have the form `kind: key`. An entry of a kind that this version does not know is still
  kept, and it allows nothing. A `null` line in `$dropped` is still left out.
- **Every file that the guard writes starts with the key `$format`.** So the recorded profile of the sample and
  of each app changes by this key at the next recording. Version 0.3.0 reads the key as an endpoint that
  matches no request.
- **Some SQL shapes change, so a profile with them must be recorded again.** Shapes without the parts below
  do not change. The usual parameters of EF Core, Dapper, Npgsql, SQLite, MySqlConnector and SqlClient still
  become `?` as before.
  - `$name`, like `$IDENTITY` or `$action`, stays in the shape in SQL Server, PostgreSQL, MySQL and a database
    that is not known. It was `?`.
  - `:name` stays in the shape in SQL Server and MySQL. It was `?`.
  - Money in SQL Server, and `$1` in a database that is not known, is a literal: a list of it keeps its
    length. `IN ($1, $2)` was `IN (?)` and is now `IN (?, ?)`.
  - Letters directly after `$` and digits stay in the shape in SQL Server, PostgreSQL and a database that is
    not known: `$12abc` was `?` and is now `?abc`.
  - A `$` and the text after it inside a name stay in the shape: `a$b` and `V$SESSION` were `a?` and `V?` in
    all dialects except PostgreSQL.
  - In SQL Server and SQLite a name in brackets stays as it is: `[Address 2]` was `[Address ?]`, and two
    spaces in a name are no longer one. A name with `]]` in it is not normalized.
  - In a database that is not known, a command with `[...]` that contains a quote, `--` or `/*` is not normalized.
  - In PostgreSQL and a database that is not known, a command with `@name` or `:name` that is not a parameter
    of the command is not normalized. Examples: the array slice `a[1:n]`, an operator directly before a name
    like `a <@b`, and in a database that is not known, a variable that a batch declares. `@p.x` is now one name.
  - In all dialects, rows of parameters that end with their positions 0, 1, 2 and so on become one row:
    `VALUES (@p0, @p1, 0), (@p2, @p3, 1)` was `VALUES (?, ?, ?), (?, ?, ?)` and is now `VALUES (?, ?, 0)`.
    EF Core sends such rows for SQL Server when a save has two or more new rows of a table. So the `sql-batch:`,
    `rows:` and `affected:` entries of these saves change. Record the profile again, and change such entries
    in the approved file by hand.

- **A profile that was recorded with conventional MVC routes must be recorded again.** Its old keys match no
  endpoint now, so `Enforce` mode blocks the accesses of these actions. An entry of such an action in the
  approved file needs the new key too; change it by hand. The keys of attribute routes and minimal APIs do not change.

- **The statements of a command with several statements have the new kind `sql-batch:`, so a profile with such
  commands must be recorded again.** A profile from version 0.3.0 or older has these statements as `sql:`
  entries. `Enforce` mode now blocks such a command until the profile is recorded again, and `Audit` mode
  reports it. Examples are the saves of EF Core with SQL Server, which have `SET NOCOUNT ON;` in them, a
  `QueryMultiple` of Dapper, and `INSERT ...; SELECT changes()` with SQLite. When the blocked statement is in
  the profile as a `sql:` entry, the log line and the exception say that the profile has it only as a command
  of its own, and that the cause is an injection or an old profile, which must be recorded again. An entry of
  such a command in the approved file needs the kind `sql-batch:`; change it by hand. Commands with one
  statement keep their `sql:` entries, and the `rows:` entries do not change. EF Core with SQLite sends one
  statement per command, so its entries do not change either.

- **The pending file can have the new key `$dropped`.** It is a list of lines like
  `GET /search: 9950 accesses`, at the top of the file. A file without it, for example from version 0.3.0, is
  read as before. The guard never reads `$dropped` as an endpoint, also not in the approved file or the
  profile, so a pending file that is copied to the approved file stays safe. The tool `behaviorlock egress`
  skips it like `$database`. Version 0.3.0 reads the key as an endpoint that matches no request. An endpoint
  that has more entries than `PendingLimitPerEndpoint` in an old file keeps them all, but gets no new ones.
  See [Accesses that the file did not keep](docs/profile.md#accesses-that-the-file-did-not-keep).

- **A `PendingLimit` below 1 stops the start of the app.** So does a `PendingLimitPerEndpoint` below 1 or
  above `PendingLimit`. The error is an `OptionsValidationException` that names the option. Before, a
  `PendingLimit` of 0 or less meant that no pending access was written; to write none, leave `PendingPath`
  empty.

## [0.3.0] - 2026-11-29

The guard now also checks the commands of Dapper, of plain ADO.NET and of Redis. All instances of an app can
share one pending file. A new tool turns the profile into an egress allowlist for the network. There are two
new packages, `BehaviorLock.StackExchangeRedis` and `BehaviorLock.Tool`, with the same version as `BehaviorLock`.

### Added

- **Dapper and plain ADO.NET.** `connection.WithBehaviorLock(services)` returns a guarded `DbConnection`, and
  `dataSource.WithBehaviorLock(services)` a guarded `DbDataSource`. Every command of such a connection is
  checked before it runs, like a command of EF Core, and it gives the same `sql:` and `rows:` entries.
  An app needs no EF Core for it. A stored procedure is recorded by its name, as `sql: procedure name`.
- **A guarded connection stops a command at the first row over its limit**, before the app has read the
  rest of the rows. With EF Core the limit is still checked when the reader closes.
- The profile names the driver of a guarded connection in `$database`, without a version, for example `Npgsql`.
- The drivers `Microsoft.Data.SqlClient` and `System.Data.SqlClient` give the dialect of SQL Server.
- **One pending file for all instances.** Several instances of an app can have the same `PendingPath`, for
  example on a shared volume. Each instance holds a lock file, reads the accesses of the other instances
  and adds its own. Before, the last instance that wrote the file won, and the accesses of the others were
  lost. The file system must support file locks.
- **`IPendingStore`.** An app can keep the pending accesses in another place than a file, for example in a
  database that all its instances reach. Register the store before `AddBehaviorLock`.
- **An egress allowlist for the network.** The new .NET tool `BehaviorLock.Tool` has the command
  `behaviorlock egress`. It reads the outbound hosts of the profile and of the approved file, and writes them
  as a list, as JSON, or as a `CiliumNetworkPolicy` for Kubernetes. The network then blocks a connection that
  the guard cannot see: a raw socket, native code, or code of an attacker. See
  [An egress allowlist for the network](docs/egress.md).
- **Redis.** The new package `BehaviorLock.StackExchangeRedis` checks the Redis commands of each endpoint.
  `WithBehaviorLock` gives a guarded `IConnectionMultiplexer`. An entry of the profile has the method of the
  client and the shape of each key, for example `redis: StringGet user:?:cart`. A script has a part of its
  hash, and a raw command its name. `RedisGuardOptions.KeyShape` sets the key rule of the app.
  See [Redis](docs/redis.md).

### Changed

- An entry that a person takes out of the pending file while the app runs is no longer written back. The
  guard adds only its new accesses to the file. It writes the entry again when the access comes again.
- `PendingLimit` counts the accesses of all instances that share the file.
- The pending file is replaced in one step, so a reader never gets a half-written file. Next to it there is
  now an empty file with `.lock` at the end of its name.
- A pending file that cannot be read is no longer overwritten. The guard logs an error, keeps its accesses
  and writes them when the file is correct again.

## [0.2.0] - 2026-11-22

The first version without the preview mark. The mode and the limits can now change in a running app, and each
violation can be counted and traced to its request.

### Added

- **Mode change in a running app.** A change of `Mode` in the configuration applies without a restart, between
  `Off`, `Audit` and `Enforce`. So a false positive can be stopped without a new deploy. A change that would
  have stopped the start is refused, and each change is logged as a warning.
- **Limit change in a running app.** A change of `EnforceLimits` in the configuration applies without a restart
  too. So a limit that blocks legal requests can be turned into a report, while everything else stays blocked.
- **Metrics.** The counter `behaviorlock.violations` of the meter `BehaviorLock` counts every violation, with
  the endpoint, the kind of the access and whether it was blocked.
- **Request id.** `GuardViolation.RequestId` and the log line of a violation have the id of the request,
  `HttpContext.TraceIdentifier`. So the reason for a 403 can be found from the request.
- **Placeholders in `PendingPath`.** `{machine}` and `{pid}` give each instance of the app its own pending
  file in a shared directory.
- **Endpoints without a profile in the log.** When the app starts in `Audit` or `Enforce` mode, a warning names
  the endpoints that the profile does not have. Endpoints with the mode `Off` are left out.
- `AddBehaviorLock(configuration)` binds the options to a configuration section and follows its reloads.
  The quick start uses it now.

### Changed

- `GuardViolation` has the new property `RequestId`. It is part of the equality of the record, so two
  violations of two requests are no longer equal.
- The approved file is also read when the app starts in `Off` mode, so that it is there when the mode changes.
- The mode is worked out for each access and no longer once per request. A change of the global mode also
  reaches a request or a scope that is already running.

## [0.1.0-preview.1] - 2026-11-20

The first public preview, for .NET 10 with EF Core 10 and for .NET 11 with EF Core 11.

### Added

- **The profile.** `Learn` mode records the resource accesses of each endpoint into `behavior.lock.json`.
  `Audit` mode reports an access that is not in the profile. `Enforce` mode also blocks it with a 403.
- **SQL.** An EF Core interceptor checks the shape of each statement before the command runs. The scanner
  reads strings and comments by the rules of SQLite, SQL Server, PostgreSQL and MySQL. When the database
  could read a string in two ways, the command is kept as it is.
- **Outbound calls.** The guard checks the method, scheme, host and port of each call of every `HttpClient`,
  and of each redirect hop.
- **Callers.** The profile holds the kind of caller of each endpoint: anonymous, or signed in with a list of
  roles and of the claims that `CallerClaims` names.
- **Limits.** The profile holds the highest number of rows of each command and the highest size of the
  response body. `EnforceLimits: false` reports a number over a limit without blocking.
- **Mode per endpoint.** `WithBehaviorLock` and `BehaviorLockAttribute` give one endpoint, route group,
  controller or action its own mode.
- **Background jobs.** `GuardScopes.Begin` checks the code outside a request.
- **Pending and approved files.** In production the guard writes each unknown access to a pending file.
  Reviewed accesses go into an approved file, which the guard allows next to the profile.
- **Checks at startup.** `Enforce` mode does not start with a missing or empty profile, or with a profile that
  was recorded with another database provider.
- **Extension points.** `IViolationSink`, `IProfileStore`, `ISqlNormalizer`, `IAccessGuard` and
  `IGuardModeMetadata`.
- `EndpointCoverage.FindUnprofiled` finds the endpoints that have no profile, for a test that fails the build.

[Unreleased]: https://github.com/valbarov/BehaviorLock/compare/v0.4.0...HEAD
[0.4.0]: https://github.com/valbarov/BehaviorLock/compare/v0.3.0...v0.4.0
[0.3.0]: https://github.com/valbarov/BehaviorLock/compare/v0.2.0...v0.3.0
[0.2.0]: https://github.com/valbarov/BehaviorLock/compare/v0.1.0-preview.1...v0.2.0
[0.1.0-preview.1]: https://github.com/valbarov/BehaviorLock/releases/tag/v0.1.0-preview.1
