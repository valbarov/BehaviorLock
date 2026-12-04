# Options

Back to the [overview](../README.md#documentation).

| Option | Default | Meaning |
|---|---|---|
| `Mode` | `Audit` | The global mode. It can change while the app runs. See [Modes](modes.md) |
| `AllowLearnInProduction` | `true` | `false` stops the start of the app when `Mode` is `Learn` and the environment is `Production`. With `true` the app starts and the guard logs an error. See [Learn mode in production](modes.md#learn-mode-in-production) |
| `ProfilePath` | `behavior.lock.json` | The recorded profile. See [Deploy the profile](profile.md#deploy-the-profile) |
| `ApprovedPath` | Not set | The file with reviewed accesses. See [Find the gaps in production](profile.md#find-the-gaps-in-production) |
| `PendingPath` | Not set | The file where the guard writes unknown accesses. Not set means that no file is written. Several instances can write the same file, or each its own file with the placeholders `{machine}` and `{pid}`. See [Find the gaps in production](profile.md#find-the-gaps-in-production) and [Several instances of the app](profile.md#several-instances-of-the-app) |
| `PendingLimit` | `1000` | The largest number of accesses in the pending file, of all instances together. Must be 1 or more |
| `PendingLimitPerEndpoint` | Not set: `50`, or `PendingLimit` when that is smaller | The largest number of accesses of one endpoint in the pending file, of all instances together. So an attack on one endpoint cannot fill the file. Must be from 1 to `PendingLimit`. See [Accesses that the file did not keep](profile.md#accesses-that-the-file-did-not-keep) |
| `CheckCallers` | `true` | Records and checks the kind of caller. See [Callers](checks.md#callers) |
| `CallerClaims` | Empty | More claim types that are part of the kind of caller, for example `scope`. See [Callers](checks.md#callers) |
| `CheckAllHttpClients` | `true` | Checks every `HttpClient` and each redirect hop. `false` checks only the clients of `IHttpClientFactory`. See [Outbound calls](checks.md#outbound-calls) |
| `CheckLimits` | `true` | Records and checks the rows and the response size. See [Limits](checks.md#limits) |
| `EnforceLimits` | `true` | `false` means that a number over a limit is reported, but never blocked. It can change while the app runs. See [Limits](checks.md#limits) |
| `SqlShapeCacheSize` | `1000` | The number of SQL command texts whose shapes the guard keeps. `0` turns the cache off. See [Performance](performance.md) |

A relative path is resolved against the content root of the app.

A value of `PendingLimit` or `PendingLimitPerEndpoint` that is out of range stops the start of the app with
an `OptionsValidationException` that names the option.
