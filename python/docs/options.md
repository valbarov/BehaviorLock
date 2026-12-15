# Options

Back to the [overview](../README.md#documentation).

Give the options to the guard as keyword arguments, as a `BehaviorLockOptions` object, or from the
environment:

```python
lock = BehaviorLock(mode=GuardMode.ENFORCE, pending_path="pending.json")
lock = BehaviorLock(BehaviorLockOptions(mode=GuardMode.ENFORCE))
lock = BehaviorLock(BehaviorLockOptions.from_env())
```

`from_env` reads each option from the variable `BEHAVIORLOCK_` and the name of the option in upper case, for
example `BEHAVIORLOCK_MODE=Enforce` and `BEHAVIORLOCK_PENDING_PATH=pending.json`. A value that cannot be read
is an error, so a typing mistake does not turn the guard off. `endpoint_modes` has no variable.

| Option | Default | Meaning |
|---|---|---|
| `mode` | `GuardMode.AUDIT` | The global mode. It can change while the app runs, with `lock.change_mode`. See [Modes](../../docs/modes.md) |
| `environment` | `None` | The name of the environment. The guard needs it for one thing: `Learn` mode in the environment `production` |
| `allow_learn_in_production` | `True` | `False` stops the start of the app when `mode` is `Learn` and `environment` is `production`. With `True` the app starts and the guard logs an error |
| `profile_path` | `behavior.lock.json` | The recorded profile |
| `approved_path` | `None` | The file with reviewed accesses. See [Find the gaps in production](../../docs/profile.md#find-the-gaps-in-production) |
| `pending_path` | `None` | The file where the guard writes unknown accesses. `None` means that no file is written. Several processes can write the same file, or each its own file with the placeholders `{machine}` and `{pid}` |
| `pending_limit` | `1000` | The largest number of accesses in the pending file, of all processes together. Must be 1 or more |
| `pending_limit_per_endpoint` | `None`: `50`, or `pending_limit` when that is smaller | The largest number of accesses of one endpoint in the pending file. So an attack on one endpoint cannot fill the file |
| `check_callers` | `True` | Records and checks the kind of caller that the app reports with `lock.caller`. See [Callers](checks.md#callers) |
| `check_http_clients` | `True` | Checks the outbound calls of httpx, httpx2, requests, urllib3 and aiohttp, and each redirect hop. See [Outbound calls](checks.md#outbound-calls) |
| `check_limits` | `True` | Records and checks the rows and the response size. See [Limits](checks.md#limits) |
| `enforce_limits` | `True` | `False` means that a number over a limit is reported, but never blocked. It can change while the app runs, with `lock.change_enforce_limits` |
| `sql_shape_cache_size` | `1000` | The number of SQL command texts whose shapes the guard keeps. `0` turns the cache off |
| `endpoint_modes` | Empty | The own mode of endpoints, by their key: `{"GET /search": GuardMode.AUDIT}`. See [The mode of one endpoint](checks.md#the-mode-of-one-endpoint) |
| `base_path` | `None`: the current folder | The folder for relative paths |
| `request_id_header` | `None` | The request header whose value is the id of the request in a report, for example `x-request-id` |

A value that is out of range raises a `ValueError` that names the option.

## What the guard does when it starts

The guard starts with the app: the middleware starts it with the lifespan events of the server, or with the
first request when the server sends none.

- A profile file or an approved file that cannot be read stops the start, in every mode.
- `Enforce` mode does not start when the profile is missing or empty, has a newer format, or was recorded
  with another database provider. The error is a `BehaviorLockError`, and the server does not start.
- `Audit` mode starts in these cases and logs a warning.
- In `Audit` and `Enforce` mode the guard logs the endpoints of the app that the profile does not have.

## Logging and metrics

The guard logs with the standard `logging` package. The logger `behaviorlock` has the messages of the start
and of the files. The logger `behaviorlock.violations` has one warning for each violation.

Give the guard a sink to send each violation to another place. A sink is an object with the method
`report(violation)`:

```python
class MySink:
    def report(self, violation: GuardViolation) -> None: ...


lock = BehaviorLock(sinks=[MySink()])
```

`behaviorlock.otel.ViolationMetrics` is a sink that counts the violations with OpenTelemetry. Install it with
`pip install behaviorlock[otel]`. The counters and tags have the names of the implementation for .NET; see
[Monitoring](../../docs/monitoring.md).

```python
from behaviorlock.otel import ViolationMetrics

metrics = ViolationMetrics()
lock = BehaviorLock(sinks=[metrics], on_dropped=metrics.dropped)
```
