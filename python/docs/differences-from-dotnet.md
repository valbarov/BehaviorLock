# Differences from the implementation for .NET

Back to the [overview](../README.md#documentation).

Both implementations share the profile format, the modes, the kinds of accesses and the rules for SQL
shapes. The folder [`spec`](../../spec/README.md) has these rules and the cases that both must pass. The
documents [Modes](../../docs/modes.md) and [The profile](../../docs/profile.md) are true for both, with the
names of this page.

| Feature | .NET 0.4 | Python 0.1 |
|---|---|---|
| Web framework | ASP.NET Core | FastAPI and Starlette |
| SQL | EF Core, and ADO.NET or Dapper on a guarded connection | SQLAlchemy 2 engines, sync and async |
| Outbound calls | `HttpClient` | httpx, httpx2, requests, urllib3, aiohttp |
| Profile, approved and pending file, `$dropped` | Yes | Yes, the same files |
| Modes `Off`, `Learn`, `Audit`, `Enforce` | Yes | Yes |
| Mode of one endpoint | `[BehaviorLock]` attribute | `@guard_mode`, or the option `endpoint_modes` |
| Change of the mode while the app runs | A change of the configuration | `lock.change_mode` |
| Limits: rows, changed rows, response size | Yes | Yes |
| Callers | Read from the signed-in user of ASP.NET Core. `CallerClaims` adds claims | The app calls `lock.caller` |
| Check of the database provider and the format on start | Yes | Yes |
| Warning for endpoints without a profile | Yes | Yes |
| Scopes for background jobs | Yes | `lock.scope` |
| Options | `BehaviorLockOptions`, from the configuration | `BehaviorLockOptions`, from keyword arguments or the environment |
| Metrics | A meter of .NET | `behaviorlock.otel.ViolationMetrics`, with the same names |
| Own sink and own pending store | Yes | Yes: `sinks` and `pending_store` |
| Own profile store and own SQL normalizer | Yes | No |
| Redis | The package `BehaviorLock.StackExchangeRedis` | No |
| Egress allowlist for the network | The tool `behaviorlock egress` | No tool. The .NET tool reads a Python profile |

## Names

| .NET | Python |
|---|---|
| `Mode`, `ProfilePath`, `PendingPath` and the other options | The same names in snake case: `mode`, `profile_path`, `pending_path` |
| `CheckAllHttpClients` | `check_http_clients`. `False` checks no client |
| `IAccessGuard.Check` | `lock.check` |
| `GuardViolationException` | `GuardViolationError` |
| `IViolationSink.Report` | An object with `report(violation)` |
| `UseBehaviorLock()` | `lock.install(app)` |
| `AddBehaviorLock()` and the EF Core interceptor | `BehaviorLock(...)` and `lock.guard_engine(engine)` |

## Rules that only Python has

The drivers of Python write parameters in other ways than the drivers of .NET: `?`, `%s`, `%(name)s`, `$1`
and `:name`. SQLAlchemy also writes a cast after a parameter, like `$1::VARCHAR`.
[spec/sql-shapes.md](../../spec/sql-shapes.md) has the rules for these styles, and the shared cases have a
field `style` for them. For the style of the .NET drivers, both implementations give the same shapes: a test
ran 600,000 random commands through both, with no difference.
