# Known limits

Back to the [overview](../README.md#documentation).

- **Attacks inside the profile pass.** Business logic errors, XSS and most DoS attacks do not change what an
  endpoint touches. Broken authorization passes when the attacker is a legal kind of caller, for example
  one user who reads the data of another user. The tests of the sample show this.
- **Callers and limits are only as good as the recording.** They come from the users and the data of your
  tests. See [Callers](checks.md#callers) and [Limits](checks.md#limits).
- **The guard knows the caller only when the app tells it.** An endpoint for which the app never calls
  `lock.caller` has no caller check. See [Callers](checks.md#callers).
- **A row limit works after the command has run.** The app does not get the rows, but the server has done the
  work. Some drivers also load all rows into the memory of the process before the first read.
- **A limit for changed rows cannot undo a write in autocommit mode.** The database gives the number only
  after the command ran. In a transaction the exception stops the commit. Some writes give no number at all,
  and then they have no limit.
- **Only SQLAlchemy engines that you gave to the guard are covered.** A connection that the app opens with
  the driver by itself is not seen, and neither is another ORM. Raw sockets, file access and process start
  are not checked.
- **Only httpx, httpx2, requests, urllib3 and aiohttp are covered.** A client with its own transport class
  is not seen. Calls through a proxy are not tested. See [Outbound calls](checks.md#outbound-calls).
- **SQL Server and Oracle are not tested with real servers from Python.** The rules for their SQL are the
  ones that the implementation for .NET tests with a real SQL Server.
- **A stored procedure is one name for the guard.** What it does inside the database is not seen.
- **Redis is not covered.** The implementation for .NET has a package for it.
- **Code without an endpoint is not checked.** This is the code of a middleware before the routing, startup
  code, and a thread that the app starts by itself. Give a background job a scope; see
  [Background jobs](checks.md#background-jobs).
- **A profile is for one dialect, one driver and one minor version of SQLAlchemy.** `Enforce` mode does not
  start with a profile from another dialect or driver. For another version of SQLAlchemy the guard logs a
  warning, because the SQL can differ. Record the profile again after an update.
- **A profile from .NET does not fit a Python app, and the other way round.** The file format is the same.
  The keys of the endpoints and the SQL of the ORMs are not.
- **The cost is not measured under load.** See [Cost](checks.md#cost).
- **The package is new.** It has many tests, but no production use yet. Start in `Audit` mode.
