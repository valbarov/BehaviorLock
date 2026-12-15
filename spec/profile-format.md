# The profile format

Back to the [specification](README.md).

A profile says what each endpoint may do. This document describes the file, the entries, and the rules by
which the guard decides. Every implementation must follow it.

## The file

The file is a JSON object. Each key has a list of strings.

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
    "response: up to 100 bytes",
    "rows: up to 10 from SELECT * FROM Products WHERE Id = ?",
    "sql: SELECT * FROM Products WHERE Id = ?"
  ]
}
```

A key that starts with `$` is never an endpoint. Every other key is the key of an endpoint or of a scope,
and its strings are the entries.

Rules for a reader:

- The file is UTF-8. A byte order mark at the start is allowed.
- Each key is in the file once. Comments and a comma after the last item are not allowed.
- Each value is a list, and each item of the list is a string.
- A file that breaks a rule is an error. The reader never uses an empty profile in its place. The error
  names the file, the place of the problem, and what to do.
- A missing file is not an error for the reader. What the guard does then depends on the mode.

Rules for a writer:

- The key `$format` comes first. The other keys follow in sorted order.
- The entries of each key are in sorted order.
- The order is the ordinal order of the UTF-16 code units of the strings. For text in the Basic Multilingual
  Plane this is the order of the code points.
- The file has an indent of two spaces, one item per line, and one line end after the last brace.
- A quote, a backslash and a control character are escaped. Other characters can stay as they are, so that
  SQL text is easy to read.

Two implementations do not have to write the same bytes for the same content. A file is always written and
compared by one implementation.

### The keys that start with `$`

| Key | In which file | Content |
|---|---|---|
| `$format` | Every file that the guard writes | A list with one whole number of 1 or more, as a string. See [The format number](#the-format-number) |
| `$database` | The recorded profile | The databases that the profile was recorded with. The guard compares them with the database of the app at the start. The text of a name is chosen by each implementation |
| `$dropped` | The pending file | One line per endpoint: `<endpoint>: <number> accesses`, or `<endpoint>: 1 access`. The accesses that the file did not keep. A line in another form is left out at the next write |

A reader takes these three keys out of every file, also out of an approved file.

### The format number

The number changes when the same code gives other entries, so that an old profile must be recorded again.
It is one number for all implementations.

| Format | What changed |
|---|---|
| 1 | The file has no `$format` key |
| 2 | `sql-batch:` entries, `affected:` limits, joined rows of a multi-row insert, `$dropped` in the pending file |

At the start, the guard compares the format of the recorded profile with its own:

| Format of the profile | `Enforce` | `Audit`, `Off`, `Learn` |
|---|---|---|
| The same | Start | Start |
| Older, or no `$format` key | Start, with a warning to record the profile again | The same |
| Newer | No start | Start, with a warning |

- A file without `$format` and without endpoints is not compared.
- A running app with a profile of a newer format does not change to `Enforce`.
- The format of a pending file and of an approved file is read, but not compared.

## The key of an endpoint

The key is the HTTP method, one space, and the route pattern as the web framework writes it, for example
`GET /products/{id}`. The pattern is the template, never the path of one request.

- A request whose route has no pattern has no key. The guard does not check it, and it logs a warning once.
- A scope for code outside a request has a name that the app chooses, for example `job nightly-cleanup`. The
  name is the key.
- The form of the pattern is the form of the framework. So a key is only stable inside one stack.

## The entries

An entry has the form `kind: key`. A limit has the form `kind: up to N key`, where `N` is a whole number
without a sign.

| Kind | Entry | Limit |
|---|---|---|
| `sql` | `sql: <shape>`. The statement of a command that has one statement. See [SQL shapes](sql-shapes.md) | No |
| `sql-batch` | `sql-batch: <shape>`. One statement of a command that has several | No |
| `http` | `http: <METHOD> <scheme>://<host>` or `http: <METHOD> <scheme>://<host>:<port>` | No |
| `caller` | `caller: <kind of caller>`. See [The caller](#the-caller) | No |
| `rows` | `rows: up to N from <limit key>`. The rows that one command returned | Yes |
| `affected` | `affected: up to N from <limit key>`. The rows that one command changed | Yes |
| `response` | `response: up to N bytes`. The size of the response body | Yes |

Rules:

- **An entry of a kind that the reader does not know is kept.** The guard never makes an access of that
  kind, so the entry allows nothing. An implementation can have kinds of its own, like `redis` in .NET.
- **`http`.** The method is in upper case. The scheme and the host are in lower case. The port is there only
  when it is not the default port of the scheme. The path is not part of the entry.
- **The limit key** of a command is given in [SQL shapes](sql-shapes.md#the-limit-key). `rows` and `affected`
  of the same command have the same key.
- **A stored procedure** is one `sql` entry with the key `procedure <name>`. The name is kept as it is.
- **An entry is a limit** when it matches `<kind>: up to <digits> <key>`, where the kind has no colon, the key
  has one character or more and can have line breaks, and the number fits a signed 64-bit number. Any other
  entry must match word for word.

### The steps of a limit

The guard records and reports a limit with its number rounded up to a step: 0, 1, 10, 100, 1000 and so on.
A number of 0 or less gives 0. A number over the highest power of ten that fits a signed 64-bit number gives
the highest number of that type.

A person can write any number in the approved file. Of two limits with the same kind and key, the higher
one applies.

### The caller

| Caller | Key |
|---|---|
| Not signed in | `anonymous` |
| Signed in, without a role | `signed in, no role` |
| Signed in, with roles | `signed in, role admin, role support` |
| Signed in, with other claims that the app names | `signed in, no role, scope orders.read, scope orders.write` |

- The roles are sorted, and each role is there once.
- The other claims follow the roles, sorted by type and then by value. A value with spaces counts as a list
  of values.
- The sort order is the ordinal order, as for the file.
- The whole key must match. A caller with one of two recorded roles is another kind of caller.
- Where the roles and claims come from is a choice of each implementation.

## How the guard decides

### The mode of a request

There are four modes: `Off`, `Learn`, `Audit` and `Enforce`. An endpoint or a scope can have a mode of its own.

| Global mode | Mode that applies |
|---|---|
| `Off` | `Off` |
| `Learn` | `Learn` |
| `Audit` or `Enforce` | The mode of the endpoint when it has one, else the global mode |

Only `Off`, `Audit` and `Enforce` are legal for one endpoint. Code outside a request and outside a scope is
never checked.

### One access

The guard checks each access before the resource is touched, where that is possible. The limits for rows
and changed rows are known only after the command ran.

| Mode | What the guard does with an access |
|---|---|
| `Off` | Nothing |
| `Learn` | Adds it to the profile. A limit is rounded up to its step, and the higher number stays |
| `Audit` | Reports an access that the profile does not allow. The request goes on |
| `Enforce` | Reports and blocks an access that the profile does not allow |

The profile allows an access when one of these is true:

1. The access is not a limit, and the endpoint has the same entry, word for word.
2. The access is a limit, the endpoint has a limit with the same kind and key, and the number of the access
   is not higher.
3. The access is a caller, and the endpoint has no `caller` entry at all.
4. The access is a limit, and the endpoint has no limit with the same kind and key.

Rules 3 and 4 mean: a caller and a limit are checked only when the profile has something to compare them with.

More rules:

- The entries of the approved file count like the entries of the recorded profile. `Learn` mode does not
  read the approved file.
- An endpoint without a key in the profile allows nothing, apart from rules 3 and 4.
- A limit can be set to report only. Then `Enforce` mode reports a number over the limit and does not block it.
- A report has the endpoint, the access with a limit rounded up to its step, and whether it was blocked.
- When a `sql-batch` access is not allowed and the endpoint has the same shape as a `sql` entry, the report
  has a hint: the cause can be an injection that added a statement, or a profile of an older format.
- A blocked access never runs. The request ends with the status 403 and an empty body. When a part of the
  response was sent already, the guard closes the connection.

## The pending file and the approved file

Both have the format of the profile file.

| File | Written by | Content |
|---|---|---|
| Profile | The tests, in `Learn` mode | What the code does on the tested paths |
| Approved | A person | Reviewed accesses that no test covers |
| Pending | The guard, in `Audit` and `Enforce` mode | Accesses that the profile and the approved file do not allow |

Rules for the pending file:

- It has a limit for the number of accesses of the whole file, and one for each endpoint. A limit entry
  counts as one access, whatever its number.
- A new access that does not fit is not written. It is counted in `$dropped`. A higher number for a limit
  that is in the file is always written.
- No entry ever pushes out another one.
- Several processes can write one file. A writer holds a lock file with the name of the pending file and
  `.lock` at the end, reads the file as it is now, adds its accesses in sorted order, and replaces the file.
- A writer that starts takes out the entries that its profile and its approved file now allow.
- A pending file that cannot be read is never overwritten.
