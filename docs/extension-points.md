# Extension points

Back to the [overview](../README.md#documentation).

| Interface | Purpose | Default |
|---|---|---|
| `IViolationSink` | Receives violations | A sink that writes a log warning, and a sink that counts; see [Metrics](monitoring.md#metrics) |
| `IProfileStore` | Loads and saves the recorded profile with its `Databases`, and names its location. When several hosts record at the same time, `Save` should add to what is stored, not replace it. The guard does not check the [format](profile.md#format-of-the-profile-file) of a profile from such a store | A JSON file at `ProfilePath`, which several hosts can save to |
| `IPendingStore` | Keeps the accesses that wait for a review, for all instances of the app together. See [Several instances of the app](profile.md#several-instances-of-the-app) | A JSON file at `PendingPath`, which the instances can share |
| `ISqlNormalizer` | Reduces SQL to its shape, with the rules of a `SqlDialect`. The result must depend only on the text and the dialect, because the guard keeps it | The scanner of the package; see [SQL dialects](checks.md#sql-dialects) |
| `IAccessGuard` | Checks one access. Call it from your own code to guard other resources. An access with `UpTo` is a limit | The guard of the package |
| `IGuardModeMetadata` | Endpoint metadata that sets the mode of one endpoint | `BehaviorLockAttribute` |

A sink of your own is added to the other sinks. Register your own `IProfileStore`, `IPendingStore`,
`ISqlNormalizer` or `IAccessGuard` to replace the default. The classes behind the defaults are internal.

The package `BehaviorLock.StackExchangeRedis` is built on `IAccessGuard` alone. Use it as the pattern for a
client of another kind; see [Redis](redis.md).

`GuardHttpHandler` is a public `DelegatingHandler` that checks each call. Put it in front of the primary handler
of a client that the guard does not cover by itself; see [Outbound calls](checks.md#outbound-calls).
