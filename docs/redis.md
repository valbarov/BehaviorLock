# Redis

Back to the [overview](../README.md#documentation).

The package `BehaviorLock.StackExchangeRedis` makes the guard check the Redis commands of each endpoint. It is
for apps that use [StackExchange.Redis](https://github.com/StackExchange/StackExchange.Redis).

The guard cannot check the socket of the Redis client: the client opens one connection and uses it for every
request, so a connection belongs to no endpoint. A command does. So the guard checks each command, the same
way as each SQL statement.

## What an entry looks like

An entry has the name of the method of the client, and the shape of each key:

```json
"GET /cart/{user}": [
  "caller: signed in, no role",
  "redis: StringGet user:?:cart"
],
"POST /cart/{user}/clear": [
  "redis: KeyDelete user:?:cart user:?:cart:total"
]
```

In `Enforce` mode an endpoint can then only run these commands on keys of these shapes. Some things that change
the entry, and so are blocked:

| What happens | Example | What the guard sees |
|---|---|---|
| The key comes from the request, and an attacker asks for a key of another kind | `GET /pages?key=session:5f1c` in place of `key=page:12` | `redis: StringGet session:?` in place of `redis: StringGet page:?` |
| A forgotten debug switch makes a read endpoint delete | `GET /cart/1?reset=true` | The new command `redis: KeyDelete user:?:cart` |
| Code of a package reads the sessions through the multiplexer of the app | Any endpoint | A new command, a new key shape, or both |
| A script is built from user input | `EVAL` with injected Lua code | A new script hash |
| An endpoint runs a raw command that it never ran | `FLUSHALL` | `redis: Execute FLUSHALL` |

## Install

```
dotnet add package BehaviorLock.StackExchangeRedis
```

The package needs StackExchange.Redis 2.8.0 or later. It was tested with 2.8.0 and with 3.4.35.

## Add the guard

Register the guarded multiplexer in the place of the multiplexer:

```csharp
using BehaviorLock;
using StackExchange.Redis;

builder.Services.AddBehaviorLock(builder.Configuration.GetSection("BehaviorLock"));

builder.Services.AddSingleton<IConnectionMultiplexer>(services =>
    ConnectionMultiplexer.Connect("localhost:6379").WithBehaviorLock(services));
```

Everything that comes from the result is guarded: each database, batch, transaction, subscriber and server.
Code that gets `IConnectionMultiplexer` from the services needs no change.

When the app cannot replace the multiplexer, guard one database:

```csharp
IDatabase db = multiplexer.GetDatabase().WithBehaviorLock(guard);
```

Then record the profile as usual: the tests send the legal requests in `Learn` mode, and the `redis:` entries
appear in `behavior.lock.json`. See [Record the profile from tests](profile.md#record-the-profile-from-tests).
The recording needs a Redis server, or a fake behind `IConnectionMultiplexer`.

## The shape of a key

A key has values in it: `user:42:cart`. The profile must hold one entry for all users, so the guard reduces
the key to its shape, like it reduces a SQL statement.

The default rule divides the key at each `:`. A part stays when it looks like a name: at most 32 letters, with
`_`, `-` and `.`. Every other part becomes `?`.

| Key | Shape |
|---|---|
| `user:42:cart` | `user:?:cart` |
| `session:3f2b8c1e-9d4a-4b7e-8f1a-2c3d4e5f6a7b` | `session:?` |
| `email:alice@example.com` | `email:?` |
| `{user:42}:cart` | `user:?:cart` (the braces of a cluster hash tag are ignored) |
| `cache.products` | `cache.products` |
| `user:alice` | `user:alice` |

The last line is the weak point of the rule. **A value without a digit looks like a name.** An app with such
keys gets one entry per value, and `Enforce` mode blocks the values that the tests did not use. Give such an
app its own rule:

```csharp
ConnectionMultiplexer.Connect("localhost:6379").WithBehaviorLock(services, options =>
    options.KeyShape = key => key.StartsWith("user:", StringComparison.Ordinal)
        ? "user:?"
        : RedisKeyShape.Default(key));
```

The rule must give the same shape for the same key each time. A change of the rule changes the entries, so
record the profile again. Run `Audit` mode with a pending file first; it shows the shapes that the tests
missed. See [Find the gaps in production](profile.md#find-the-gaps-in-production).

## What is checked

- **Every method of the client that sends a command.** The entry has the name of the method without `Async`,
  so `StringGet` and `StringGetAsync` are one entry. The guard reads the interfaces of the client when the app
  runs. So a method of a later version of the client is checked too.
- **Every key of the command**, in the order of the parameters. A list of keys gives each shape once, in a
  fixed order, so the length of the list does not matter.
- **The channel of a subscriber**: `redis: Publish orders:created`. The same rule gives its shape.
- **A script**: `redis: ScriptEvaluate script:1f0c9a7b3e5d2c48 lock:?`. The text is a part of the hash of the
  script, so another script is another entry. A script that is called by its SHA-1 hash has the text
  `sha1:` and that hash.
- **A raw command**: `redis: Execute GET user:?`. The entry has the name of the command, and the keys that the
  app passes as `RedisKey`.
- **A command of a server**: `redis: FlushDatabase`, `redis: ConfigSet`.
- **A batch and a transaction.** Each command is checked when it is added. A blocked command is not added.

Not checked, because they send no command of their own: `CreateBatch`, `CreateTransaction`, `AddCondition`,
`Wait`, `WaitAll`, `TryWait`, `IsConnected`, the properties, and `Execute` of a batch or a transaction.
The multiplexer itself is not checked either.

## Things to know

- **A blocked command throws `GuardViolationException` at the call**, also for a method that returns a task.
  So the exception is not lost when nobody awaits the task. Inside a request, the middleware turns it into a
  403, as for SQL.
- **A command outside a request is checked only inside a scope.** This is the same rule as for SQL; see
  [Background jobs](checks.md#background-jobs). A subscription at startup is not checked, for example.
- **The values are not checked.** The guard sees which command runs on which kind of key. It does not see
  what is written.
- **A key that is passed as a text to a raw command is not seen.** `db.Execute("GET", "user:42")` gives
  `redis: Execute GET`. The client treats such a text as a value too. Pass `(RedisKey)"user:42"`.
- **The keys of a prepared script are its parameters of the type `RedisKey`.** A key in a parameter of
  another type is not seen.
- **The keys of a condition of a transaction are not checked.**
- **There are no limits for Redis.** The profile has no number of returned values.
- **Another user of the same kind of key passes.** `user:7:cart` has the shape of `user:42:cart`. This is the
  same limit as IDOR for SQL; see [Known limits](known-limits.md).
- **A guarded object is not the class of the client.** Code that casts `IConnectionMultiplexer` to
  `ConnectionMultiplexer`, or `IDatabase` to a class of the client, fails with the guarded object.
- **The guard needs code that the runtime writes when the app runs.** So it does not work in an app that is
  published with Native AOT.
- **Only the guarded multiplexer is checked.** Code that creates its own `ConnectionMultiplexer` is not
  checked, and another Redis client is not checked either. The network can still limit where such code
  connects; see [An egress allowlist for the network](egress.md).

## Cost

The guard adds about 0.3 microseconds to a command with one key, and about 0.7 microseconds to a command
with three keys. When the guard is not active, for example outside a request, it adds about 0.1 microseconds.
This was measured on one laptop with .NET 11, with an empty client in the place of the network. A command
that goes to a Redis server takes a hundred times longer or more.
