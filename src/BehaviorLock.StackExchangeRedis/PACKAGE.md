# BehaviorLock.StackExchangeRedis

[BehaviorLock](https://github.com/valbarov/BehaviorLock) for
[StackExchange.Redis](https://github.com/StackExchange/StackExchange.Redis). The guard records the Redis
commands of each endpoint, and in `Enforce` mode it blocks every other command before it is sent.

```
dotnet add package BehaviorLock.StackExchangeRedis
```

Register the guarded multiplexer in the place of the multiplexer:

```csharp
using BehaviorLock;
using StackExchange.Redis;

builder.Services.AddBehaviorLock(builder.Configuration.GetSection("BehaviorLock"));

builder.Services.AddSingleton<IConnectionMultiplexer>(services =>
    ConnectionMultiplexer.Connect("localhost:6379").WithBehaviorLock(services));
```

An entry of the profile has the name of the method and the shape of each key:

```json
"GET /cart/{user}": [
  "redis: StringGet user:?:cart"
]
```

So an endpoint that reads the cart of a user cannot read a session, delete a key, or run a script that the
tests never ran. A key shape keeps the parts that look like names and replaces the values: `user:42:cart`
becomes `user:?:cart`. An app whose keys do not fit this rule sets its own with `RedisGuardOptions.KeyShape`.

The package needs StackExchange.Redis 2.8.0 or later. It does not work with Native AOT.

The [documentation](https://github.com/valbarov/BehaviorLock/blob/main/docs/redis.md) has the details and the
limits.

## License

[Apache License 2.0](https://github.com/valbarov/BehaviorLock/blob/main/LICENSE)
