# Alerts and metrics

Back to the [overview](../README.md#documentation).

## Alerts

Every violation goes to all registered `IViolationSink` services. The default sink writes a log warning:

```
BehaviorLock violation (blocked): endpoint 'GET /products' attempted 'sql: SELECT * FROM Users' in request 0HNG5V2L8QK3T:00000002
```

The id at the end is `HttpContext.TraceIdentifier`. ASP.NET Core adds the same id as `RequestId` to the log
scope of the request. So when a user got a 403, search the log for the id of that request to see why.
A violation in a [background job](checks.md#background-jobs) has no request and no id.

Some violations have a hint after the id, in `violation.Hint`. For example, a statement of a command with
several statements gets one when the profile has the statement only as a command of its own. See
[Commands with several statements](checks.md#commands-with-several-statements).

Add your own sink to send alerts to another system:

```csharp
public sealed class PagerSink : IViolationSink
{
    public void Report(GuardViolation violation)
    {
        // violation.Endpoint, violation.Access, violation.Blocked, violation.RequestId, violation.Hint
    }
}

builder.Services.AddSingleton<IViolationSink, PagerSink>();
```

## Metrics

The guard counts every violation with `System.Diagnostics.Metrics`. A dashboard then shows how often each
endpoint leaves its profile. Use it to see when `Audit` mode is quiet enough for `Enforce` mode: the count of
an endpoint stays at zero while it gets its normal traffic.

| | |
|---|---|
| Meter | `BehaviorLock` |
| Counter | `behaviorlock.violations` |
| Tag `behaviorlock.endpoint` | The endpoint key or the name of the scope, for example `GET /products/{id}` |
| Tag `behaviorlock.kind` | The kind of the access: `sql`, `sql-batch`, `http`, `caller`, `rows`, `affected` or `response` |
| Tag `behaviorlock.blocked` | `true` when the access was blocked, `false` when it was only reported |

With OpenTelemetry, add the meter by its name:

```csharp
builder.Services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddMeter("BehaviorLock"));
```

To watch the counter of a running app from a terminal:

```
dotnet-counters monitor --name SampleApi --counters BehaviorLock
```

The SQL shape or the host of a violation is not a tag, because an attacker chooses it and it has no end of
values. It is in the log and in the pending file. An access of your own kind through `IAccessGuard` is
counted with that kind.

### Accesses that the pending file did not keep

A second counter of the same meter counts the accesses that the guard did not write to the pending file,
because the endpoint or the whole file was full. A rise of it for one endpoint most often means an attack on
that endpoint. The pending file has the same numbers in `$dropped`; see
[Accesses that the file did not keep](profile.md#accesses-that-the-file-did-not-keep).

| | |
|---|---|
| Meter | `BehaviorLock` |
| Counter | `behaviorlock.pending.dropped` |
| Tag `behaviorlock.endpoint` | The endpoint key or the name of the scope |
| Tag `behaviorlock.limit` | `PendingLimitPerEndpoint` when the endpoint was full, `PendingLimit` when the whole file was full |

The counter exists only when the guard has a pending store. The guard also logs a warning once per endpoint
that reaches its limit:

```
The endpoint 'GET /search' has reached its limit of 50 accesses in the BehaviorLock pending file /var/lib/shop/behavior.lock.pending.json. New accesses of this endpoint are not written, only counted in $dropped. Many new accesses of one endpoint are often an attack. Review the file and remove its entries
```

When the whole file is full, it logs a warning once:

```
The BehaviorLock pending file /var/lib/shop/behavior.lock.pending.json is full (1000 accesses). New accesses are not written. Review the file and remove its entries
```
