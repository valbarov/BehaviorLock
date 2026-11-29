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
```

## Build and test

```
dotnet test
```

The tests run once for .NET 10 with EF Core 10, and once for .NET 11 with EF Core 11. You need both runtimes.
To run the tests of one version only, add `-f net11.0` or `-f net10.0`.

The test run for .NET 11 rewrites `samples/SampleApi/behavior.lock.json`. A diff in that file after a test run
means the behavior of an endpoint changed. The test run for .NET 10 records its own profile next to the test
assembly, because the profile holds the version of the database provider.

### Tests against real MySQL and PostgreSQL servers

[`RealDatabaseTests`](../tests/BehaviorLock.Tests/RealDatabaseTests.cs) compares the SQL normalizer with real
servers. It builds thousands of commands from random pieces, runs each one, and counts the rows. A command
that returns every row ran injected code, so its shape must differ from the legal shape. The tests cover
MySQL with and without `NO_BACKSLASH_ESCAPES` and `ANSI_QUOTES`, and PostgreSQL with
`standard_conforming_strings` on and off.

[`RealDatabaseAdoNetTests`](../tests/BehaviorLock.Tests/RealDatabaseAdoNetTests.cs) runs Dapper and plain
ADO.NET on a guarded connection of the real drivers, Npgsql and MySqlConnector.

These tests are skipped unless the connection strings are set. Start two test servers, with Docker or with `wslc`:

```
docker run -d --rm --name behaviorlock-mysql -e MYSQL_ROOT_PASSWORD=test -e MYSQL_DATABASE=guard -p 33306:3306 mysql:8.4
docker run -d --rm --name behaviorlock-postgres -e POSTGRES_PASSWORD=test -e POSTGRES_DB=guard -p 35432:5432 postgres:17
```

Then set the variables and run the tests:

```
BEHAVIORLOCK_TEST_MYSQL="Server=127.0.0.1;Port=33306;User ID=root;Password=test;Database=guard;AllowUserVariables=true"
BEHAVIORLOCK_TEST_POSTGRES="Host=127.0.0.1;Port=35432;Username=postgres;Password=test;Database=guard"
dotnet test --filter "FullyQualifiedName~RealDatabase"
```

The tests drop and create a table with the name `Users`, and tables whose name starts with `guarded_`.
So use them only with a test database.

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

### Release

Before a release, move the entries under "Unreleased" in [CHANGELOG.md](../CHANGELOG.md) to a section for the
new version.

A version tag publishes the packages `BehaviorLock`, `BehaviorLock.StackExchangeRedis` and `BehaviorLock.Tool`
to nuget.org and creates a GitHub release. The tag gives the version of all three.
A version with a suffix, for example `v1.2.3-preview.1`, becomes a prerelease:

```
git tag v0.3.0
git push origin v0.3.0
```

The [release workflow](../.github/workflows/release.yml) uses
[trusted publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing), so the repository stores no
API key. It needs two things, set up once:

- On nuget.org, a trusted publishing policy for this repository with the workflow file `release.yml`.
- In the repository, the secret `NUGET_USER` with the nuget.org user name of the package owner.

Each pull request also packs the two libraries and the tool. The packages are an artifact of the CI run.
