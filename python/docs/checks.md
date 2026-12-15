# What the guard checks

Back to the [overview](../README.md#documentation).

## Endpoints

The guard keeps one list of legal accesses for each endpoint. The key of an endpoint is the method and the
path template of its route, with the prefixes of all routers and mounts:

| Route | Key |
|---|---|
| `@app.get("/orders/{order_id}")` | `GET /orders/{order_id}` |
| A router with the prefix `/v1`, and `@router.put("/items/{item_id}")` | `PUT /v1/items/{item_id}` |
| `@app.get("/files/{file_path:path}")` | `GET /files/{file_path:path}` |
| `@app.websocket("/ws/{room}")` | `WEBSOCKET /ws/{room}` |
| `app.mount("/admin", admin_app)`, and a route `/users` in that app | `GET /admin/users` |
| `app.mount("/static", StaticFiles(...))` | `GET /static` |

The key has the method of the request, so a `HEAD` request has its own key.

`lock.install(app)` adds the middleware `behaviorlock.asgi.BehaviorLockMiddleware`. Add it after your other
middleware: the last middleware that an app gets is the first one to run. The guard then checks everything
that runs after the routing: the endpoint, its dependencies, its background tasks, and the code of other
middleware after `call_next`.

Some code has no endpoint, and the guard does not check it:

- A request that fits no route: the answer is a 404 or a 405.
- Code of a middleware before the routing, for example before `call_next`.
- Startup and shutdown code.
- A thread that your code starts by itself. A sync endpoint, `run_in_threadpool`, a `BackgroundTasks` task
  and an `asyncio` task from a request are checked: they keep the context of the request.

### A blocked request

In `Enforce` mode an access that is not in the profile raises a `GuardViolationError`, before the access
happens. The middleware turns it into a 403 response with an empty body. This also happens when your code
catches the exception: the request is marked.

The guard holds back the start of the response until the first part of the body. So a violation inside a
streaming response still gives a 403, when it happens before the first part. After that the status code is
on its way to the client, and the guard closes the connection.

### The mode of one endpoint

One endpoint can have its own mode: `Off`, `Audit` or `Enforce`. Put the decorator under the decorator of
the route, or name the endpoint in the options:

```python
from behaviorlock.asgi import guard_mode


@app.get("/search")
@guard_mode(GuardMode.AUDIT)
async def search(): ...


lock = BehaviorLock(endpoint_modes={"GET /search": GuardMode.AUDIT})
```

The options win over the decorator. Global `Off` turns the guard off for every endpoint. Global `Learn`
records every endpoint. See [Modes](../../docs/modes.md).

### Find endpoints without a profile

In `Audit` and `Enforce` mode the guard logs the endpoints of the app that the profile does not have, once,
when the app starts. A test can fail the build for them:

```python
from behaviorlock.asgi import find_unprofiled


def test_every_endpoint_has_a_profile():
    lock = BehaviorLock(mode=GuardMode.AUDIT)
    assert find_unprofiled(create_app(lock), lock) == []
```

### Change the mode while the app runs

`lock.change_mode(GuardMode.ENFORCE)` changes the global mode, between `Off`, `Audit` and `Enforce`. It
applies to the next access. It returns `False` when the change is refused, for example `Enforce` without a
profile: the mode stays, and the log has an error with the reason. `lock.change_enforce_limits(False)` turns
the blocking of limits off.

## SQL

`lock.guard_engine(engine)` checks every command of a SQLAlchemy engine, sync or async: the ORM, Core,
`text()` and `exec_driver_sql`. Call it once for each engine.

The guard reduces each command to its shape: the SQL text with every literal and every parameter replaced by
`?`. An injection changes the shape, and a legal value does not. The rules are in
[spec/sql-shapes.md](../../spec/sql-shapes.md). The shape does not depend on the number of values in a list
or of rows in an insert:

| Command of SQLAlchemy | Shape |
|---|---|
| `... WHERE id IN (%(id_1)s, %(id_2)s, %(id_3)s)` | `... WHERE id IN (?)` |
| `INSERT INTO t (a, b) VALUES (?, ?), (?, ?)` | `INSERT INTO t (a, b) VALUES (?)` |
| `... FROM (VALUES (%(a__0)s, 0), (%(a__1)s, 1)) AS ...` | `... FROM (VALUES (?, 0)) AS ...` |
| `... WHERE name = $1::VARCHAR` | `... WHERE name = ?::VARCHAR` |

A command with several statements has `sql-batch:` entries, one for each statement. So a statement that the
profile has only as a command of its own cannot become a part of a longer command.

The dialect of the engine gives the rules for strings and comments: `postgresql`, `mysql` and `mariadb`,
`mssql`, and standard SQL for `sqlite` and `oracle`. Every other dialect gets the rules that are safe for
all of them.

These drivers are tested, the ones for PostgreSQL and MySQL against real servers:

| Database | Drivers |
|---|---|
| PostgreSQL | psycopg (sync and async), psycopg2, asyncpg, pg8000 |
| MySQL | PyMySQL, mysql-connector-python, mysqlclient, aiomysql, asyncmy |
| SQLite | sqlite3, aiosqlite |

The profile records the dialect, the driver and the version of SQLAlchemy in the key `$database`, for
example `SQLAlchemy/postgresql+psycopg 2.1`. Each driver writes its own SQL. So `Enforce` mode does not start
with a profile from another dialect or driver, and the guard logs a warning for another version of
SQLAlchemy. Record the profile with the driver of production.

A driver with the parameter style `pyformat` reads `%s` in the command text only for some calls. The guard
knows the rule of each driver in the table. For another such driver it logs a warning and keeps `%s` in the
shapes. That is safe, but a list of parameters then has one shape for each length.

## Outbound calls

The guard checks each outbound call of these clients, and each hop of a redirect:

- httpx and httpx2, sync and async
- requests and urllib3
- aiohttp

The entry has the method, the scheme, the host and the port, and not the path:
`http: GET https://api.example.com`. The port is there only when it is not the default port of the scheme.
A call that the guard blocks is never sent.

The check is in the class of the client that sends a request over the network. So it also sees a client
that another package creates, and a client that was created before the guard. It is a change of the class
for the whole process, but it does something only inside a request or a scope of a guard. A client with a
transport class of its own is not seen, for example `httpx.MockTransport` and `httpx.ASGITransport`.

For a client of another kind, call the guard yourself before the call:

```python
from behaviorlock import ResourceAccess

lock.check(ResourceAccess.http("GET", "https://api.example.com"))
```

The [egress tool](../../docs/egress.md) of the implementation for .NET reads a profile from Python too.

## Callers

The guard does not know how your app signs a caller in. Tell it, in the place where the app does that:

```python
lock.caller(signed_in=True, roles=["admin"])
lock.caller(signed_in=False)
```

The profile then has the kinds of callers of each endpoint: `caller: anonymous`, `caller: signed in, no
role`, `caller: signed in, role admin`. In `Enforce` mode a call with another kind of caller is blocked. So a
normal user cannot call an endpoint that only admins called in the tests.

- Call it before the endpoint touches a resource. A dependency of the whole app is a good place.
- An endpoint without a `caller:` entry in the profile has no caller check.
- Give only roles and claims with few values. `claims` takes pairs like `("scope", "orders.read")`. A value
  that differs for each user gives one kind of caller per user.
- The check is as good as the tests: it knows the kinds of callers that your tests used.

## Limits

The guard records three numbers for each endpoint, and checks them:

| Entry | Number |
|---|---|
| `rows: up to 10 from <shape>` | The rows that the app read from one command |
| `affected: up to 1 from <shape>` | The rows that one command changed |
| `response: up to 1000 bytes` | The size of the response body |

The recording rounds each number up: to 1, 10, 100 and so on. Record with data of a real size, or edit the
numbers in the file.

- **Rows.** The guard counts the rows while SQLAlchemy reads them from the driver. In `Enforce` mode the
  read that passes the limit raises, so your code never gets more rows than the limit. The command has run
  on the server at that time.
- **Changed rows.** The database tells the number only after the command. The exception then stops the
  request before the commit. A connection in autocommit mode has committed already.
- **Response size.** A body that passes the limit with its first part gives a 403. A streaming response that
  passes it later is cut: the guard closes the connection.

`enforce_limits=False` reports a number over a limit and never blocks it. `check_limits=False` records and
checks no limits.

## Background jobs

Code outside a request has no endpoint. Give it a scope, and it gets its own entry in the profile:

```python
with lock.scope("job: nightly-cleanup"):
    cleanup()
```

A scope can have its own mode: `lock.scope("job: export", GuardMode.AUDIT)`.

## Your own checks

Call the guard for a resource that the package does not cover. The kind and the key are your choice:

```python
lock.check(ResourceAccess("s3", "GET my-bucket"))
```

In `Learn` mode the access goes into the profile. In `Enforce` mode an access that is not there raises a
`GuardViolationError`.

## Cost

The guard computes the shape of a command text once and keeps it. In a local test, the first check of a
command with 324 characters took about 40 microseconds. With the shapes in the cache, the requests of the
sample showed no difference that the test could measure: about 1% of a request of 1.6 milliseconds, inside
the noise. This was one machine and one small test, not a benchmark.
