# BehaviorLock

Active security for ASP.NET Core APIs. BehaviorLock records what each endpoint does when it handles legal
requests. In `Enforce` mode it blocks a request that makes an endpoint run other SQL, call another host,
serve another kind of caller, or go over a limit. It does not check file access or process start, and it
sees only the database drivers and clients that it guards; see [Known limits](https://github.com/valbarov/BehaviorLock/blob/main/docs/known-limits.md).

It does not look for known attack patterns. It only knows the legal behavior, so it also stops attacks and
bugs that nobody has seen before, as long as they change what the endpoint touches, who calls it, or how
much it returns.

> Status: MVP. It targets .NET 10 and .NET 11, and it covers EF Core, Dapper, plain ADO.NET and `HttpClient`.
> Read the [known limits](https://github.com/valbarov/BehaviorLock/blob/main/docs/known-limits.md) before you use it.

## How it works

1. **Record.** Your tests send one legal request per legal path. In `Learn` mode the guard writes down every
   resource access of each endpoint. The result is the profile, stored in `behavior.lock.json`.
2. **Review.** You commit the profile. When an endpoint starts to touch something new, the profile diff
   shows it in the pull request.
3. **Enforce.** In production the guard checks each access before it runs. An access that is not in the
   profile never runs. The request gets a 403 and an alert is raised.

A profile entry is a SQL statement shape, an outbound host, a kind of caller, a number of rows that a command
reads or changes, or a response size:

```json
{
  "GET /products/search": [
    "caller: anonymous",
    "response: up to 100 bytes",
    "rows: up to 10 from SELECT * FROM Products WHERE Name LIKE ?",
    "sql: SELECT * FROM Products WHERE Name LIKE ?"
  ]
}
```

## Quick start

```csharp
using BehaviorLock;

var builder = WebApplication.CreateBuilder(args);

// 1. Register the guard. This also covers the outbound calls of every HttpClient.
builder.Services.AddBehaviorLock(builder.Configuration.GetSection("BehaviorLock"));

// 2. Let the guard check the commands of your DbContext.
builder.Services.AddDbContext<ShopDb>((services, options) => options
    .UseSqlite(connectionString)
    .UseBehaviorLock(services));

// With Dapper or plain ADO.NET: use a guarded connection in the place of the connection of the driver.
builder.Services.AddScoped<DbConnection>(services =>
    new SqliteConnection(connectionString).WithBehaviorLock(services));

var app = builder.Build();

// 3. Add the middleware after routing, authentication and authorization, and before the endpoints.
//    When the app calls app.UseRouting() itself, call app.UseBehaviorLock() after it.
app.UseAuthentication();
app.UseAuthorization();
app.UseBehaviorLock();
```

```json
"BehaviorLock": {
  "Mode": "Audit"
}
```

Start with `Audit` mode. It reports an access that is not in the profile, but it does not block it. So this
first step cannot break a legal request:

1. Record the profile in a test that runs the app in `Learn` mode and sends the legal requests.
2. Commit `behavior.lock.json`. A pull request that changes what an endpoint touches then shows it in the diff.
3. Deploy the file with the app, and watch the warnings.

The [quick start](https://github.com/valbarov/BehaviorLock#quick-start) has the test and the details.
Switch to `Enforce` when the reports stop.

## Documentation

The full documentation is in the [repository](https://github.com/valbarov/BehaviorLock#documentation): the modes,
the options, how to record the profile from tests, how to find the gaps in production, the metrics, and the
known limits.

## Security

Report a vulnerability in private, not as a public issue. See the
[security policy](https://github.com/valbarov/BehaviorLock/blob/main/SECURITY.md).

## License

[Apache License 2.0](https://github.com/valbarov/BehaviorLock/blob/main/LICENSE)
