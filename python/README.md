# BehaviorLock for Python

BehaviorLock is a behavior allowlist for web APIs. It records what each endpoint does in your tests: its SQL
statements, its outbound HTTP calls, its callers and the size of its results. In production it reports or
blocks everything else.

This package is the implementation for Python: FastAPI and Starlette, SQLAlchemy, and the HTTP clients
httpx, requests, urllib3 and aiohttp. The [implementation for .NET](https://github.com/valbarov/BehaviorLock)
is in the same repository. Both read and write the same profile file, and both pass the same
[conformance cases](https://github.com/valbarov/BehaviorLock/tree/main/spec).

The package is new. Run it in `Audit` mode first.

## Why

Most attacks make an endpoint do something that it never does for a legal request. A SQL injection sends a
statement with another shape. An SSRF calls a host that the endpoint never calls. A compromised dependency
sends data to a new host. A normal user calls an endpoint that only admins call. BehaviorLock knows what
each endpoint does in your tests, so it can stop all of these without a rule for each attack.

## Install

```
pip install behaviorlock
```

Python 3.10 or later. The package has no dependency. It uses FastAPI, Starlette, SQLAlchemy and the HTTP
clients only when your app has them.

| Library | Tested versions |
|---|---|
| FastAPI | 0.100 and later |
| Starlette | 0.27 and later |
| SQLAlchemy | 2.0 and later, sync and async |
| httpx | 0.24 and later, and httpx2 |
| requests, urllib3 | requests 2.28 and later, urllib3 1.26 and 2 |
| aiohttp | 3.8 and later |

## Use it

```python
from fastapi import FastAPI
from sqlalchemy.ext.asyncio import create_async_engine

from behaviorlock import BehaviorLock, BehaviorLockOptions

# The mode comes from BEHAVIORLOCK_MODE: Off, Learn, Audit or Enforce. The default is Audit.
lock = BehaviorLock(BehaviorLockOptions.from_env())

engine = create_async_engine("postgresql+psycopg://...")
lock.guard_engine(engine)  # Checks the SQL of this engine.

app = FastAPI()
# ... your routes and your other middleware ...
lock.install(app)  # Add the guard last, so that it is the first middleware to run.
```

The outbound calls of httpx, requests, urllib3 and aiohttp are checked without more code.

Tell the guard who calls, in the place where your app signs the caller in:

```python
def current_user(request: Request) -> User | None:
    user = read_user(request)
    lock.caller(signed_in=user is not None, roles=user.roles if user else ())
    return user


app = FastAPI(dependencies=[Depends(current_user)])
```

## Record the profile in tests

Run your tests once in `Learn` mode. The guard writes `behavior.lock.json` when the app stops.

```python
def test_record_the_profile():
    lock = BehaviorLock(mode=GuardMode.LEARN)
    with TestClient(create_app(lock)) as client:
        client.get("/products/1")
        client.post("/orders", json={"user_id": 1, "total": 120})
        # ... one legal request for each thing that an endpoint can do ...
```

Commit the file and deploy it with the app. A change of the file in a pull request shows that the behavior
of an endpoint changed. This is the profile of one endpoint:

```json
"GET /products/search": [
  "caller: anonymous",
  "response: up to 100 bytes",
  "rows: up to 1 from SELECT id, name, price FROM products WHERE name LIKE ?",
  "sql: SELECT id, name, price FROM products WHERE name LIKE ?"
]
```

Then run production in `Audit` mode. The guard logs each access that is not in the profile, and it can write
them to a pending file for review. When the log is quiet, change to `Enforce`. A blocked request gets a 403
response with an empty body. The
[modes](https://github.com/valbarov/BehaviorLock/blob/main/docs/modes.md) and the
[profile file](https://github.com/valbarov/BehaviorLock/blob/main/docs/profile.md) are the same as in the
implementation for .NET.

## What it stops

The folder [`samples/sample_api`](https://github.com/valbarov/BehaviorLock/tree/main/python/samples/sample_api)
has a small shop API with deliberate weaknesses. The tests run each attack two times: with the guard off, to
show the harm, and in `Enforce` mode.

| Attack on the sample | Without the guard | In Enforce mode |
|---|---|---|
| SQL injection: `UNION` reads the emails of the users | The emails are in the response | 403, the statement does not run |
| SQL injection: a second statement, `DELETE FROM users` | The driver gets the command | 403, the driver never gets it |
| SQL injection: login without the password | Signed in as Alice | 403 |
| SQL injection: blind, through `ORDER BY` | One bit of data for each request | 403 |
| SQL injection that keeps the shape: `%` returns every product | 12 products | 403 at the first row over the limit |
| Mass assignment: the client sets `is_admin` | The user is an admin | 403, the `UPDATE` does not run |
| Bug: `DELETE /orders/0` removes every order | No order is left | 403, the `DELETE` does not run |
| Forgotten debug switch that returns the users table | Passwords are in the response | 403 |
| SSRF: the cloud metadata address | The server calls it | 403, no call is made |
| SSRF: another port on a legal host | The server calls it | 403, no call is made |
| Compromised dependency copies an order to a foreign host | The order is sent | 403, no call is made |
| Broken authorization: a normal user calls an admin endpoint | The orders of all users | 403 |

The same tests show two attacks that the guard does not stop: one user who reads the order of another user,
and an injection that keeps the shape while the result is small. See
[Known limits](https://github.com/valbarov/BehaviorLock/blob/main/python/docs/known-limits.md).

## Documentation

- [Checks](https://github.com/valbarov/BehaviorLock/blob/main/python/docs/checks.md): endpoints, SQL,
  outbound calls, callers, limits, background jobs and your own checks
- [Options](https://github.com/valbarov/BehaviorLock/blob/main/python/docs/options.md)
- [Known limits](https://github.com/valbarov/BehaviorLock/blob/main/python/docs/known-limits.md)
- [Differences from the implementation for .NET](https://github.com/valbarov/BehaviorLock/blob/main/python/docs/differences-from-dotnet.md)
- [Modes](https://github.com/valbarov/BehaviorLock/blob/main/docs/modes.md) and the
  [profile file](https://github.com/valbarov/BehaviorLock/blob/main/docs/profile.md), shared with .NET
- [The shared rules](https://github.com/valbarov/BehaviorLock/tree/main/spec): the profile format and the
  SQL shapes

## Development

```
cd python
python -m venv .venv
.venv/bin/python -m pip install -e . --group dev      # On Windows: .venv\Scripts\python
.venv/bin/python -m pytest
.venv/bin/python -m ruff check .
.venv/bin/python -m ruff format --check .
.venv/bin/python -m mypy
```

`--group` needs pip 25.1 or later.

The tests against real PostgreSQL and MySQL servers run when two variables name a server. Without them the
tests are skipped. [docs/development.md](https://github.com/valbarov/BehaviorLock/blob/main/docs/development.md)
shows how to start the servers.

```
.venv/bin/python -m pip install --group databases
export BEHAVIORLOCK_TEST_POSTGRES=postgres:test@127.0.0.1:35432/guard
export BEHAVIORLOCK_TEST_MYSQL=root:test@127.0.0.1:33306/guard
```

The sample runs with `python -m sample_api` in the folder `samples`. The test for its profile fails when the
behavior of an endpoint changed. Write the profile again with `BEHAVIORLOCK_UPDATE_SAMPLE_PROFILE=1`.

The folder `spikes` has the experiments that tested the hooks before the work on the package started. They
are not part of the package.

## License

Apache-2.0
