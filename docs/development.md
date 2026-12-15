# Development

Back to the [overview](../README.md#documentation).

## Repository layout

```
src/BehaviorLock            The library
src/BehaviorLock.StackExchangeRedis  The guard for StackExchange.Redis, a package of its own
src/BehaviorLock.Tool       The command line tool `behaviorlock`, a .NET tool with its own package
samples/SampleApi            Shop API with deliberate weaknesses, plus its recorded profile
tests/BehaviorLock.Tests    Unit tests, legal requests, attacks, pending and approved files, mode per endpoint, callers, limits, scopes, outbound calls, Dapper and ADO.NET
tests/BehaviorLock.StackExchangeRedis.Tests  Tests of the Redis guard, with a fake client and with a real server
tests/BehaviorLock.Tool.Tests  Tests of the command line tool. They need no ASP.NET Core runtime
perf/BehaviorLock.LoadTest   Load test that compares the API with and without the guard
spec                         What every implementation must do in the same way, and the test cases that all of them run
python                       The implementation for Python: the package, its tests, its sample and its documents
```

[`spec`](../spec/README.md) has the rules for the profile file and for the SQL shapes.
[`SharedSqlCasesTests`](../tests/BehaviorLock.Tests/SharedSqlCasesTests.cs) runs the cases of
`spec/cases/sql-shapes.json`. When you change a rule of the SQL normalizer, change the text and the cases in
`spec` in the same pull request.

## Build and test

```
dotnet test
```

The tests run once for .NET 10 with EF Core 10, and once for .NET 11 with EF Core 11. You need both runtimes.
To run the tests of one version only, add `-f net11.0` or `-f net10.0`.

The test run for .NET 11 rewrites `samples/SampleApi/behavior.lock.json`. A diff in that file after a test run
means the behavior of an endpoint changed. The test run for .NET 10 records its own profile next to the test
assembly, because the profile holds the version of the database provider.

### Tests against real MySQL, PostgreSQL and SQL Server servers

[`RealDatabaseTests`](../tests/BehaviorLock.Tests/RealDatabaseTests.cs) compares the SQL normalizer with real
servers. It builds thousands of commands from random pieces, runs each one, and counts the rows. A command
that returns every row ran injected code, so its shape must differ from the legal shape. The tests cover
MySQL with and without `NO_BACKSLASH_ESCAPES` and `ANSI_QUOTES`, PostgreSQL with
`standard_conforming_strings` on and off, and SQL Server with `QUOTED_IDENTIFIER` on and off.

[`RealDatabaseAdoNetTests`](../tests/BehaviorLock.Tests/RealDatabaseAdoNetTests.cs) runs Dapper and plain
ADO.NET on a guarded connection of the real drivers, Npgsql and MySqlConnector.

[`RealDatabaseSqlServerTests`](../tests/BehaviorLock.Tests/RealDatabaseSqlServerTests.cs) runs the SQL Server
rules of the normalizer on the server with SqlClient, and checks stacked statements and the limit for changed
rows on a guarded connection. [`RealDatabaseSqlServerEfCoreTests`](../tests/BehaviorLock.Tests/RealDatabaseSqlServerEfCoreTests.cs)
does the same with the EF Core provider of SQL Server: what EF Core sends for `SaveChanges`, `ExecuteUpdate`
and `ExecuteDelete`, and what the server says about the changed rows.

These tests are skipped unless the connection strings are set. Start three test servers, with Docker or with `wslc`:

```
docker run -d --rm --name behaviorlock-mysql -e MYSQL_ROOT_PASSWORD=test -e MYSQL_DATABASE=guard -p 33306:3306 mysql:8.4
docker run -d --rm --name behaviorlock-postgres -e POSTGRES_PASSWORD=test -e POSTGRES_DB=guard -p 35432:5432 postgres:17
docker run -d --rm --name behaviorlock-sqlserver -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD=Guard-test-1 -p 31433:1433 mcr.microsoft.com/mssql/server:2022-latest
```

SQL Server needs some seconds before it takes connections. Then set the variables and run the tests:

```
BEHAVIORLOCK_TEST_MYSQL="Server=127.0.0.1;Port=33306;User ID=root;Password=test;Database=guard;AllowUserVariables=true"
BEHAVIORLOCK_TEST_POSTGRES="Host=127.0.0.1;Port=35432;Username=postgres;Password=test;Database=guard"
BEHAVIORLOCK_TEST_SQLSERVER="Server=127.0.0.1,31433;User ID=sa;Password=Guard-test-1;Database=master;TrustServerCertificate=True"
dotnet test --filter "FullyQualifiedName~RealDatabase"
```

The test server of SQL Server makes its own certificate, so `TrustServerCertificate=True` turns off the check of
the certificate. Use it only for a test server.

The tests drop and create a table with the name `Users`, and tables whose name starts with `guarded_`.
So use them only with a test database. The SQL Server tests use `master`, because the image has no other
database; the random test there uses a temporary table.

### Tests against a real Redis server

[`RealRedisTests`](../tests/BehaviorLock.StackExchangeRedis.Tests/RealRedisTests.cs) runs the guard in front of
the real client and a real server. The other Redis tests use a fake client and need no server.

These tests are skipped unless the address of a server is set:

```
docker run -d --rm --name behaviorlock-redis -p 36379:6379 redis:8
```

```
BEHAVIORLOCK_TEST_REDIS="127.0.0.1:36379"
dotnet test --filter "FullyQualifiedName~RealRedisTests"
```

The tests write and delete only keys that start with `behaviorlock-test:`.

The package is built with the lowest version of StackExchange.Redis that it allows, and the tests run with
the latest one. To run them with another version of the client:

```
dotnet test tests/BehaviorLock.StackExchangeRedis.Tests -p:RedisVersion=2.8.0
```

### Build settings

[`Directory.Build.props`](../Directory.Build.props) holds the settings that the projects share: the version, the
package metadata, the symbol settings and the analyzers. Only the three projects under `src` make a package.
In these three projects a warning fails the build, and the .NET analyzers run with the recommended rules.
[`.editorconfig`](../.editorconfig) describes the code style, and it turns off the few analyzer rules that do not
fit this code, each with its reason.

### Release

Before a release:

1. Set the new version in `<Version>` in [`Directory.Build.props`](../Directory.Build.props). It is the version
   of all three packages, and the only place that has it.
2. Move the entries under "Unreleased" in [CHANGELOG.md](../CHANGELOG.md) to a section for the new version.
3. Merge these changes to `main`, and wait until the CI workflow passes for that commit.

A version tag on that commit publishes the packages `BehaviorLock`, `BehaviorLock.StackExchangeRedis` and
`BehaviorLock.Tool` to nuget.org and creates a GitHub release. The tag gives the version of all three, so use
the version from step 1. A version with a suffix, for example `v1.2.3-preview.1`, becomes a prerelease:

```
git tag v0.4.0
git push origin v0.4.0
```

The release workflow publishes nothing when the tagged commit is not on `main`, or when the CI workflow has no
successful run on `main` for it. The CI workflow runs all tests, also the ones against real databases. If the
release stopped because CI was still running, run the release workflow again when CI has passed.

The release workflow also attests the build provenance of each package and symbol package: a signed statement
that this workflow built the file from the tagged commit. To check a file that you downloaded from the
GitHub release:

```
gh attestation verify BehaviorLock.0.4.0.nupkg --repo valbarov/BehaviorLock
```

nuget.org adds its own signature to each package, so a package from nuget.org is not the same file. Check the
file from the GitHub release.

The [release workflow](../.github/workflows/release.yml) uses
[trusted publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing), so the repository stores no
API key. It needs two things, set up once:

- On nuget.org, a trusted publishing policy for this repository with the workflow file `release.yml`.
- In the repository, the secret `NUGET_USER` with the nuget.org user name of the package owner.

Each pull request also packs the two libraries and the tool. The packages are an artifact of the CI run.

## The implementation for Python

[python/README.md](../python/README.md#development) shows how to build and test it. The
[Python CI workflow](../.github/workflows/python-ci.yml) runs the linter, the type checker and the tests: on
Python 3.10 to 3.14 with real PostgreSQL and MySQL servers, with the oldest versions of the libraries, and on
Windows. The servers are the ones of the section above, with the same ports. The variables for Python have
another form:

```
BEHAVIORLOCK_TEST_POSTGRES=postgres:test@127.0.0.1:35432/guard
BEHAVIORLOCK_TEST_MYSQL=root:test@127.0.0.1:33306/guard
```

### Release of the Python package

The package has its own version and its own tags, which start with `py-v`.

1. Set the new version in `__version__` in
   [`python/src/behaviorlock/__init__.py`](../python/src/behaviorlock/__init__.py). It is the only place that
   has it.
2. Move the entries under "Unreleased" in [python/CHANGELOG.md](../python/CHANGELOG.md) to a section for the
   new version.
3. Merge these changes to `main`, and wait until the Python CI workflow passes for that commit.

A tag on that commit publishes the package `behaviorlock` to PyPI and creates a GitHub release:

```
git tag py-v0.1.0
git push origin py-v0.1.0
```

The [release workflow](../.github/workflows/python-release.yml) publishes nothing when the tag is not the
version of step 1, when the tagged commit is not on `main`, or when the Python CI workflow has no successful
run on `main` for it. It attests the build provenance of the files, as the release of the .NET packages does.

The workflow uses [trusted publishing](https://docs.pypi.org/trusted-publishers/), so the repository stores
no token. It needs two things, set up once:

- On PyPI, a trusted publisher for the project `behaviorlock`: the owner `valbarov`, the repository
  `BehaviorLock`, the workflow `python-release.yml` and the environment `pypi`. Before the first release
  this is a "pending publisher", and the first release creates the project.
- In the repository, an environment with the name `pypi`.
