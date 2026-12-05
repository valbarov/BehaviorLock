# The profile

Back to the [overview](../README.md#documentation).

## Record the profile from tests

The profile comes from your integration tests, not from manual use. The test project in this repository shows the pattern:

- [`LegalRequests`](../tests/BehaviorLock.Tests/LegalRequests.cs) lists one legal request per legal path.
- [`ProfileFixture`](../tests/BehaviorLock.Tests/ProfileFixture.cs) deletes the old profile, replays the legal
  requests in `Learn` mode and saves the new profile. This happens on every test run. One host is enough,
  but several hosts can also record at the same time; see [Check the profile in CI](#check-the-profile-in-ci).
- The same requests must then pass in `Enforce` mode.
- `EndpointCoverage.FindUnprofiled` returns the endpoints that have no profile, so a test can fail the build.

The guard also names these endpoints in a log warning when the app starts in `Audit` or `Enforce` mode. So you
see the gap before the first 403. An endpoint with the mode `Off` is left out there, because the guard never
checks it.

```
BehaviorLock: the profile at /app/behavior.lock.json does not have 2 of the endpoints of the app: GET /reports, POST /orders/{id}/refund. Enforce mode blocks every SQL command and every outbound call of such an endpoint. Add a legal request for each of them to the recording
```

Some endpoints take every HTTP method, for example one from `app.Map` or a conventional MVC action without an
attribute like `[HttpGet]`. The guard gives such an endpoint the key of the method of each request, so at startup
the method is not known. Such an endpoint is covered when the profile has it with any method. When it is
missing, the warning and `FindUnprofiled` name it with `*` as the method, for example `* /reports`. One method
is enough for the warning, but in `Enforce` mode each method that clients use needs its own legal request in
the recording. An endpoint that MVC adds only to make links gets no requests, so it is not named.

One request per endpoint is not enough. Each legal path that touches different resources needs its own
request. For example, `GET /products?sort=Price` and `GET /products?sort=Name` give two SQL shapes.

## The key of an endpoint

Each endpoint has one entry in the profile. Its key is the HTTP method and the route pattern, as the code
writes the pattern:

| Endpoint | Key |
|---|---|
| `app.MapGet("/products/{id}", ...)` | `GET /products/{id}` |
| `[Route("orders")]` on a controller and `[HttpPost("{id}/refund")]` on an action | `POST orders/{id}/refund` |
| An action `Secret` of a `HomeController` on the route `{controller=Home}/{action=Index}/{id?}` | `GET {controller=Home}/{action=Index}/{id?} (controller: Home, action: Secret)` |

A conventional route, from `MapControllerRoute` or `MapDefaultControllerRoute`, is the pattern of many
actions. So the key of such an action also names the values that select the action: `area`, `controller`,
`action` and `page`, in this order. Only the values that are route parameters of the pattern are named.
Each action then has its own entry, and what one action records does not allow anything for another action.

The key of an attribute route and of a minimal API has no such part.

## Format of the profile file

The file is a JSON object, and each key has a list of strings. The guard writes the key `$format` first,
with the number of the format of the file:

```json
{
  "$format": [
    "2"
  ],
  "$database": [
    "Microsoft.EntityFrameworkCore.Sqlite 11.0.0"
  ],
  "GET /products/{id}": [
    "caller: anonymous",
    "sql: SELECT * FROM Products WHERE Id = ?"
  ]
}
```

The number changes when the same code gives other entries, so that an old profile must be recorded again:

| Format | Written by | What changed |
|---|---|---|
| 1 | Version 0.3.0 and older. The file has no `$format` key | |
| 2 | The versions after 0.3.0 | `sql-batch:` entries for the statements of a command with several statements, `affected:` limits, new keys for the actions of a conventional MVC route, some new SQL shapes, and `$dropped` in the pending file. See the [changelog](../CHANGELOG.md) |

When the app starts, the guard compares the format of the profile with its own:

| Format of the profile | `Enforce` | `Audit`, `Off`, `Learn` |
|---|---|---|
| The same | The app starts | The app starts |
| Older, or no `$format` key | The app starts and logs a warning: record the profile again | The same |
| Newer | The app does not start. An older version cannot check a newer profile safely | The app starts and logs a warning |

- A running app with a profile of a newer format does not change to `Enforce` mode.
- A file without `$format` and without endpoints, like `{}`, is not compared. It has nothing that an older
  version could have recorded in another way.
- `Learn` mode writes the current format. It adds to the entries in the file, so delete an old file before the
  recording. The CI check then shows the new `$format` line in the diff.
- The keys that start with `$` (`$format`, `$database` and `$dropped`) are never endpoints. The tool
  `behaviorlock egress` skips them.
- The pending file has `$format` too, because the guard writes it. In the approved file the key is optional.
  The guard reads the key of these two files, but it does not compare it.
- The guard does not compare the format of a profile from a [store of your own](extension-points.md).
- Version 0.3.0 reads `$format` as an endpoint that matches no request.

The rules for the content:

- An entry of an endpoint has the form `kind: key`, for example `sql: SELECT * FROM Products`. An entry of a
  kind that this version does not know is kept. The guard never makes an access of that kind, so the entry
  allows nothing, also in `Enforce` mode.
- Each key is in the file once. Comments and a comma after the last item are not allowed.
- The file is UTF-8. A byte order mark at the start is allowed.

A file that breaks one of these rules stops the start of the app, in every mode. The guard never uses an empty
profile in its place. The error names the full path of the file, the line and the position of the problem, and
what to do:

```
BehaviorLock cannot read the profile file '/app/behavior.lock.json': line 12, position 5: each entry of 'GET /orders' must be a string, but entry 3 is a number. Correct the file, or delete it and record the profile again in Learn mode
```

The approved file has the same rules, and the same error stops the start. A pending file that cannot be read
gives a warning at the start and an error when a write fails, with the same text. The guard keeps its accesses
and does not overwrite the file.

## Check the profile in CI

The diff of the profile is only worth a review when the committed profile is the one that the code gives.
So let CI record the profile again, and fail the build when the result is not the committed file. Then no
pull request can change what an endpoint touches without a change of `behavior.lock.json` in the same
pull request.

For GitHub Actions:

```yaml
steps:
  - uses: actions/checkout@v7

  - uses: actions/setup-dotnet@v6
    with:
      dotnet-version: 11.0.x

  # The tests record the profile again.
  - name: Test
    run: dotnet test

  - name: The recorded profile is the committed profile
    shell: bash
    run: |
      profile=src/Shop.Api/behavior.lock.json

      if ! git ls-files --error-unmatch -- "$profile" > /dev/null 2>&1; then
        echo "::error::The profile $profile is not committed."
        exit 1
      fi

      if ! git diff --exit-code -- "$profile"; then
        echo "::error::The tests recorded another profile than the committed one. Review the change above. Then commit the new profile, or correct the code."
        exit 1
      fi
```

The check is plain git, so the same two commands work on every CI system.

When the check fails, run the tests on your machine and look at `git diff`. The change is either legal, then
commit the new profile and the reviewer sees it. Or it is a mistake, then correct the code.

Things to know:

- **The recording must start without the old profile.** `Learn` mode adds to a profile that is there. So
  delete the file before the recording, as
  [`ProfileFixture`](../tests/BehaviorLock.Tests/ProfileFixture.cs) does. Else an access that the code
  no longer makes stays in the profile, and the check cannot see it.
- **Several hosts can record at the same time.** For example, xUnit runs test classes in parallel, and each
  class can have its own `WebApplicationFactory` in `Learn` mode. Each host adds its entries to the file as it
  is when the host stops. Of two limits for the same thing, the higher one stays. So the file is the same as
  if one host had sent all the requests, and the order in which the hosts stop does not change it. This also
  works for several test processes on one machine.
  - Delete the old file once, before the first host starts, for example in a CI step before `dotnet test`.
    Do not delete it in a fixture of each test class: a host that deletes the file when another host has
    already saved removes the entries of that host.
  - Next to the profile there is an empty file with `.lock` at the end of its name, for example
    `behavior.lock.json.lock`. A host holds it while it reads and writes the profile. Add it to
    `.gitignore`. It is not part of the profile.
  - The file is replaced in one step, so a reader never gets a half-written file.
  - When the file cannot be read at the end of the recording, or a host does not get the lock file within
    30 seconds, the host does not save. The stop of the host fails with an error that names the file. The
    file is not changed.
  - A [store of your own](extension-points.md) decides how it saves. To give the same result, it must add
    the profile to what it has, and keep the higher limit.
- **Tell git that the profile is text.** The guard writes the file with the line ends of the system. Add
  the line `behavior.lock.json text` to `.gitattributes`, or use `* text=auto`. Without it, a profile that
  was committed on Windows is another file for git than the same profile from a Linux build.
- **The recording must give the same profile each time.** Use fixed test data. The limits help here: the
  profile keeps them rounded up to 10, 100, 1000 and so on.
- **A new version of the database provider changes the profile.** The `$database` entry has the version, and
  the SQL can change too. The check then fails, and that is wanted: record again and commit. For example,
  with SQL Server EF Core 11 starts `ExecuteUpdate` and `ExecuteDelete` with `SET NOCOUNT OFF;`. So a profile
  from EF Core 10 has a `sql:` entry for such a command, and a profile from EF Core 11 has `sql-batch:` entries.
  A profile from one major version blocks these commands of the other one in `Enforce` mode.
- **A new version of BehaviorLock can change the entries too.** The [changelog](../CHANGELOG.md) lists each
  such change. For example, a profile from version 0.3.0 or older has the statements of a command with several
  statements as `sql:` entries. Now they are `sql-batch:` entries, so `Enforce` mode blocks such a command
  until the profile is recorded again. See
  [Commands with several statements](checks.md#commands-with-several-statements). A new recording also adds
  an `affected:` entry for each command that changes rows. A profile without these entries still works; its
  writes have no limit then. See [Limits](checks.md#limits). A save of several new rows with SQL Server
  has one new `MERGE` entry in place of one entry per number of rows.
- **Record with one target framework.** A test project with several target frameworks runs once for each,
  and each run can use another provider version. Let only one of them write the committed file.

This repository uses the same check for the profile of the sample; see
[ci.yml](../.github/workflows/ci.yml).

## Deploy the profile

The profile file must be deployed with the app. A relative `ProfilePath` is resolved against the content
root of the app, the same directory that holds `appsettings.json`. The current directory is not used.

A missing or empty profile allows nothing, so the guard makes it visible at startup:

| Mode | Profile is missing or empty |
|---|---|
| `Enforce` | The app does not start. The error names the full path of the profile |
| `Audit` | The app starts and logs a warning. It does not start when an endpoint has its own mode `Enforce` |
| `Learn`, `Off` | The app starts |

Every mode logs the path of the profile and its number of endpoints at startup, for example
`BehaviorLock mode is Off; the profile at /app/behavior.lock.json has 0 endpoints`. A profile file that is
there but cannot be read is not the same as a missing one: it stops the start in every mode. See
[Format of the profile file](#format-of-the-profile-file).

Do not start an app in production in `Learn` mode. That mode allows every access and adds it to the profile, so
the guard protects nothing, and the requests of an attacker become legal entries. In the `Production`
environment the guard logs an error for it. Set `AllowLearnInProduction` to `false` to make such a start fail;
see [Modes](modes.md#learn-mode-in-production).

### Record with the database of production

Each database provider writes its own SQL. A profile that was recorded with SQLite matches nothing on
PostgreSQL or SQL Server. So `Learn` mode writes the provider and its version into the profile, and the
other modes compare them with the provider that the app uses:

| The app uses | `Enforce` | `Audit` |
|---|---|---|
| Another provider | The app does not start. The error names both providers | The app starts and logs an error |
| Another version of the same provider | The app starts and logs a warning | The app starts and logs a warning |
| The same provider and version | The app starts | The app starts |

Run the recording tests against the database that production uses, for example in a container.
A test database of another kind gives a profile that production cannot use.

- The check at startup covers the contexts that are registered with `AddDbContext`. Any other context is
  checked when its first command runs. A wrong provider there gives an error in the log, and its accesses
  are reported or blocked like every unknown access.
- With the global mode `Audit`, the app does not start when an endpoint has its own mode `Enforce` and the
  provider is another one.
- A profile without a `$database` entry is not checked. This is the case for a profile from an older
  version, and for a recording that made no SQL access.
- A [guarded ADO.NET connection](checks.md#dapper-and-adonet) is recorded with the name of its driver and
  without a version, for example `Npgsql`. The app writes that SQL itself, so a new version of the driver
  does not change it. The driver is compared when its first command runs. So a wrong driver gives an error
  in the log, and it does not stop the start of the app.

## Find the gaps in production

Tests never cover every legal path. The pending file shows what they miss, before `Enforce` mode blocks a legal user.

```json
"BehaviorLock": {
  "Mode": "Audit",
  "ProfilePath": "behavior.lock.json",
  "ApprovedPath": "behavior.lock.approved.json",
  "PendingPath": "/var/lib/shop/behavior.lock.pending.json"
}
```

1. **Collect.** In `Audit` and `Enforce` mode the guard writes every access that is not in the profile to the
   pending file. The file is written at most every 10 seconds, and when the host stops.
2. **Review.** A person reads each entry. An entry is a legal path that the tests do not cover, or it is an
   attack. Do not accept an entry that you cannot explain.
3. **Accept.** For a legal entry, add a legal request to the tests. The entry then moves into the recorded
   profile. When a test is not possible soon, copy the entry to the approved file.
4. **Deploy.** Commit the change, so the pull request shows it. The guard allows the accesses of the profile
   and of the approved file. Entries that are allowed now leave the pending file at the next start.

The three files have the same format:

| File | Written by | In git | Content |
|---|---|---|---|
| `ProfilePath` | The tests, in `Learn` mode | Yes | What the code does on the tested paths |
| `ApprovedPath` | A person | Yes | Reviewed accesses that no test covers |
| `PendingPath` | The guard, in production | No | Accesses that wait for a review |

Things to know:

- The pending file also collects attack attempts. It contains text that an attacker chose, for example SQL
  comments. Never copy it to the approved file without a review.
- The pending file holds at most `PendingLimit` accesses (default 1000), and at most
  `PendingLimitPerEndpoint` accesses of one endpoint (default 50, or `PendingLimit` when that is smaller).
  Each attack attempt can give a new access. So without the second limit, an attack on one endpoint could
  fill the whole file in seconds, and the real gaps of the other endpoints would not be written. Accesses
  over a limit are still reported, logged and counted in the metrics, but not written. See
  [Accesses that the file did not keep](#accesses-that-the-file-did-not-keep).
- A limit has one entry in the pending file, with the highest number that a request needed. It takes one
  place, whatever its number, and a higher number is written also when the endpoint or the file is full.
  See [Limits](checks.md#limits).
- `Enforce` mode stops a request at its first unknown access, so the pending file gets one entry per
  request. `Audit` mode lets the request finish and writes all its unknown accesses.
- An entry that you take out of the pending file stays out, also while the app runs. The guard adds only its
  new accesses to the file. It writes the entry again when the access comes again.
- A pending file with a JSON error is never overwritten. The guard logs an error, keeps its accesses and
  writes them when the file is correct again.
- An app with more than one instance needs a choice; see [Several instances of the app](#several-instances-of-the-app).
- `Learn` mode ignores the approved file, so the recording never copies approved accesses into the profile.
- A missing approved file gives a warning at startup. The app starts, and only the profile is used.

### Accesses that the file did not keep

When an endpoint has `PendingLimitPerEndpoint` accesses in the pending file, or the file has `PendingLimit`,
the guard does not write new accesses. It counts them per endpoint in the key `$dropped` at the top of the
file:

```json
{
  "$dropped": [
    "GET /search: 9950 accesses"
  ],
  "GET /search": [
    "sql: SELECT * FROM Products WHERE Name = '' UNION SELECT ...",
    "..."
  ],
  "GET /orders/{id}": [
    "sql: SELECT * FROM Orders WHERE Id = ?"
  ]
}
```

- A line in `$dropped` means that the list of the endpoint is not complete. Many accesses of one endpoint
  most often mean an attack on it. Read its entries with care, and look for the attack in the log.
- The number counts each access that was not written, also the same access again. It is not the number of
  different accesses: the guard does not keep what it drops, so that an attack cannot fill its memory.
- No entry ever pushes out another one. So an attacker cannot remove the entries that are in the file.
- The guard logs a warning once per endpoint when the endpoint reaches its limit, and once when the whole
  file is full. The metric `behaviorlock.pending.dropped` counts the accesses; see [Metrics](monitoring.md#metrics).
- Remove the line when you have reviewed the endpoint. The guard adds a new line when it drops accesses again.
- The guard reads `$dropped` as a count, never as an endpoint. When you copy the whole pending file to the
  approved file, the key is ignored there. A line that is not in the form `<endpoint>: <number> accesses` is
  left out at the next write.
- A pending file without `$dropped`, for example from version 0.3.0, is read as before. An endpoint that has
  more entries than `PendingLimitPerEndpoint` keeps them all, but gets no new ones.

### Several instances of the app

There are three ways. Use the first one that fits.

**1. One file for all instances.** Put the pending file on a volume that every instance reaches, and give
all instances the same `PendingPath`. You then review one file.

```json
"BehaviorLock": {
  "PendingPath": "/mnt/shared/shop/behavior.lock.pending.json"
}
```

- Each instance adds its new accesses to what the file has in that moment. So no instance overwrites the
  accesses of another one.
- `PendingLimit` and `PendingLimitPerEndpoint` count the accesses of all instances together. An instance
  that writes adds its new accesses in sorted order, while they fit. What does not fit is added to the
  numbers in `$dropped`. The numbers of all instances are added up, because each instance counts other
  requests. The file never gets more accesses than the limits allow, whatever the order of the instances.
  Which accesses get in first depends on which instance writes first.
- Older instances of version 0.3.0 can write the same file during a deployment. They do not know the limit of
  an endpoint, and they keep `$dropped` as if it were an endpoint, with its lines as entries. The new
  instances read it as a count again.
- An instance that starts takes out the entries that its own profile allows. The other entries stay.
- Next to the pending file there is an empty file with `.lock` at the end of its name. An instance holds it
  while it reads and writes the pending file. Leave it there.
- The pending file is replaced in one step. A person or a tool that reads it never gets a half-written file.
- When an instance does not get the lock file within 5 seconds, it logs an error, keeps its accesses and
  tries again after 10 seconds.
- **The file system must support file locks between the instances.** A local disk does. A network share
  does in most setups, but this depends on its protocol and on how it is mounted. Without locks, two
  instances that write in the same moment can lose the accesses of one of them.

**2. One file per instance.** When the volume has no file locks, use a placeholder in `PendingPath`, for
example `/var/lib/shop/behavior.lock.pending.{machine}.json`:

| Placeholder | Value | Use it for |
|---|---|---|
| `{machine}` | The name of the machine. In a container this is the name of the container or pod | Containers that write to one shared volume |
| `{pid}` | The id of the process. In a container it is often `1` for every instance | Several processes on one machine |

A new container or a new process then starts a new file, and the old files stay. Review them and delete
them, so that the directory does not grow without end.

**3. A store of your own.** When the instances share no volume at all, keep the pending accesses in a place
that all of them reach, for example a table of the database. Write a class with the interface
`IPendingStore` and register it before the guard. `PendingPath` is then not used.

```csharp
builder.Services.AddSingleton<IPendingStore, ShopPendingStore>();
builder.Services.AddBehaviorLock(builder.Configuration.GetSection("BehaviorLock"));
```

| Member | What it must do |
|---|---|
| `Location` | Names the place, for the log |
| `Load` | Returns the stored accesses. The guard calls it once, at the start |
| `Update` | Reads the stored accesses, gives them to a function of the guard, and stores the profile that the function returns. No other instance may store anything between the read and the write. Use a transaction or a lock of the store for this |

Keep `EndpointProfile.DroppedAccesses` together with the accesses, and give the numbers back with
`AddDroppedAccesses` when you load them. A store that does not keep them still works, but nobody sees that
the list of an endpoint is not complete.

The guard calls `Update` on a background thread, at most every 10 seconds and when the host stops. When it
throws, the guard logs an error, keeps its accesses and tries again. The package has no such store for a
database or a cache; see [Known limits](known-limits.md).
