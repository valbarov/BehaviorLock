# SQL shapes

Back to the [specification](README.md).

The guard reduces a SQL command to the shapes of its statements. A shape is the SQL text with each literal
and each parameter replaced by `?`. Two commands that differ only in their values have the same shape. A
command with other code has another shape.

The rule that matters most: **the guard must find the end of each string exactly where the database finds
it.** If it finds another end, it replaces code by `?`, and an injection keeps the legal shape. Where the
guard cannot be sure, it does not normalize the command.

Every implementation must give the statements of the [shared cases](cases/sql-shapes.json).

## The result

The input is the command text, the dialect, and for some rules the names of the parameters of the command.
The result is a list of statements.

- One statement gives one `sql` entry.
- Several statements give one `sql-batch` entry each, also when they are equal.
- **A command that is not normalized** is one statement: the whole text as it is, without white space at its
  start and end. It only matches an entry with the same text. This is the safe answer whenever a rule below
  says "not normalized".

### The limit key

The `rows` and `affected` limits of a command have the key `from <limit key>`.

- One statement: the limit key is the statement.
- Several statements: the limit key is the statements joined by `; `, each different statement once, in the
  order in which they first come.

## The characters

| Word in this document | Meaning |
|---|---|
| Letter | A character of the Basic Multilingual Plane with a Unicode letter category (Lu, Ll, Lt, Lm, Lo). A character outside this plane is not a letter |
| Digit | `0` to `9` |
| Name character | A letter, a character of the category Nd in the Basic Multilingual Plane, or `_` |
| White space | A character of the Unicode categories Zs, Zl and Zp, U+0009 to U+000D, or U+0085. U+001C to U+001F are no white space |

The characters U+0001 and U+0002 in the input become U+FFFD before anything else. An implementation can use
them as marks inside.

The categories come from the Unicode data of the runtime. A newer runtime knows more characters. So record
and check a profile with the same runtime, or use only characters that both know.

## The scan

The guard reads the text from left to right. At each place the first rule that fits applies.

| # | The text at this place | What happens |
|---|---|---|
| 1 | `;` | The statement ends. A statement without text is left out |
| 2 | White space | One space. No space at the start and at the end of a statement |
| 3 | `'` | A string. It becomes `?`. See [Strings](#strings) |
| 4 | `"` | A name in quotes. It stays as it is. Its end is found like the end of a string |
| 5 | `` ` `` | A name in backticks. It stays as it is. Two backticks inside it are one backtick of the name |
| 6 | `[`, where brackets are names or in doubt | See [Brackets](#brackets) |
| 7 | `--` | A comment to the end of the line. It stays as it is |
| 8 | `#`, where it is a comment or in doubt | MySQL: a comment to the end of the line, which stays. In doubt: not normalized |
| 9 | `/*` | A comment. It stays as it is. See [Comments](#comments) |
| 10 | `$$` or `$tag$`, where dollar quotes are strings or in doubt | PostgreSQL: a string to the next same mark, which becomes `?`. In doubt: not normalized |
| 11 | A digit | A number. It becomes `?`. See [Numbers](#numbers) |
| 12 | A parameter prefix of the dialect, then a name character | A parameter. It becomes `?`. See [Parameters](#parameters) |
| 13 | `$`, then a digit | By dialect: a parameter, a value that becomes `?`, or no rule |
| 14 | A letter or `_` | A name. It stays as it is, with all name characters and `$` that follow |
| 15 | Any other character | It stays as it is |

A string, a name, a comment or a dollar quote without an end goes to the end of the text.

A tag of a dollar quote is a letter or `_`, then name characters.

### Strings

Two quotes inside a string are one quote of the string. A backslash can be more: in MySQL and PostgreSQL it
escapes the next character, but only with some settings of the server, and the guard does not see them.

So where backslash escapes are in doubt, the guard reads a string with a backslash both ways. When the two
ways end at the same place, the string becomes `?`. When they end at different places, the command is not
normalized.

### Brackets

- **Brackets are names** (SQLite, Oracle, SQL Server): the name stays as it is. A quote or `--` inside it is
  part of the name. SQL Server reads `]]` as one `]` of the name, and SQLite ends the name at the first `]`.
  When the two ways end at different places, the command is not normalized.
- **In doubt** (a database that is not known): when the text from `[` to its end has a quote, a backtick,
  `--` or `/*`, the command is not normalized. Otherwise `[` is a normal character.
- **Brackets are no names** (PostgreSQL, MySQL): `[` is a normal character.

### Comments

In PostgreSQL and SQL Server a comment can contain a comment, and it ends when each inner comment has
ended. In the other databases it ends at the first `*/`. In doubt, the guard reads the comment both ways.
When they end at different places, the command is not normalized.

### Numbers

A number is one of `12`, `1.5`, `1e5`, `1.5E-3` and `0x1F`. Letters directly after it are not part of it:
`1OR` becomes `?OR`. A sign is not part of it: `-1` becomes `-?`.

### Parameters

Only the parameters of the drivers become `?`. The same text can be code in another database.

A parameter is a prefix, then name characters. It is no parameter when the character before the prefix is
`@` or `:`, so `@@ROWCOUNT` and `x::int` stay.

## The dialects

The dialect comes from the driver or from the ORM provider. Each implementation has its own list of names
for this.

| | `unknown` | `standard` | `sqlserver` | `postgresql` | `mysql` |
|---|---|---|---|---|---|
| Databases | Any other | SQLite, Oracle | SQL Server | PostgreSQL | MySQL, MariaDB |
| Backslash escapes in a string | In doubt | No | No | In doubt | In doubt |
| `$$` and `$tag$` strings | In doubt | No | No | Yes | No |
| `#` comments | In doubt | No | No | No | Yes |
| A comment inside a comment | In doubt | No | Yes | Yes | No |
| `[...]` is a name | In doubt | Yes | Yes | No | No |
| Parameter prefixes | `@` `:` | `@` `:` `$` | `@` | `@` `:` | `@` |
| `$` with digits, like `$1` | A value | A parameter | A value (money) | A parameter | No rule |
| A name must be a parameter of the command | Yes | No | No | Yes | No |

"No rule" for `$1` in MySQL means that `$` stays and the digits become `?`.

### Names that must be parameters of the command

Some drivers change `@name` to a parameter only when the command has a parameter of that name. Otherwise
the database gets the text as it is, and there it can be code. In PostgreSQL `@` is an operator.

So in the dialects `postgresql` and `unknown`, each `@name` and `:name` that became `?` must be a parameter
of the command. If one of them is not, the command is not normalized.

- The names are compared without the prefix `@` or `:`, and without regard to case.
- In these two dialects a `.` is part of the name: `@p.x` is the parameter `p.x`.
- `$1` needs no name.

### The parameter styles

A driver of Python writes a parameter in its own way, and this way is the same for each database. So a
Python implementation also needs the parameter style of the driver. The table above is the style `ado` of
the .NET drivers. The other styles change it like this:

| Style | Drivers, for example | A parameter of the driver |
|---|---|---|
| `qmark` | sqlite3, aiosqlite, pyodbc | `?` |
| `pyformat` | psycopg, PyMySQL, mysqlclient | `%s` and `%(name)s` |
| `numeric_dollar` | asyncpg | `$1`, as the table for `postgresql` has it |
| `named` | oracledb | `:name` and `:1`, as the table for `standard` has it |

In each of these four styles:

- The rules of the dialect for strings, comments, names in brackets and `$` with digits stay as they are.
- The dialects `standard`, `sqlserver` and `mysql` keep their prefixes. There `@name` is always a value: a
  parameter or a variable.
- The dialects `postgresql` and `unknown` lose the prefix `@`: no driver of Python binds it, and in
  PostgreSQL it is an operator. They lose the prefix `:` too, but not in the style `named`. So `@x` and the
  slice `a[1:n]` stay in the shape.
- In the style `named`, the dialects `postgresql` and `unknown` keep the rule of the
  [names that must be parameters](#names-that-must-be-parameters-of-the-command), for `:name`. In the other
  three styles no name must be a parameter.
- A parameter can have a [cast](#a-parameter-with-a-cast).

The style `qmark`: a `?` outside a string, a comment and a quoted name is a parameter. The driver binds one
value to each `?`, and it fails when their number is not the number of the values. Digits after it are a
number: `?1` becomes `??`.

The style `pyformat`:

- `%s`, `%b` and `%t` are parameters. `%(name)s`, `%(name)b` and `%(name)t` are parameters when the name
  has one name character or more, and no other character. All other text with `%` stays as it is, like
  `%d`, `%5s` and `%(a b)s`. A driver that reads such text as a parameter gives a shape with more text, and
  that is safe.
- `%%` is copied, and its second `%` starts no parameter. So `%%s` stays.
- All this holds only when the driver reads the text for parameters. Most drivers do so only when the
  command comes with parameters. Without them they send the text as it is, and there `%` is an operator:
  `a %s` is `a % s`. So for a command that the driver does not read, `%s` and `%(name)s` stay in the shape.
  The implementation must know this for each driver that it supports. When it does not know, the text stays.

## After the scan

### A list of parameters

A list that has only parameters does not depend on their number:

- `(?, ?, ?)` from two parameters or more becomes `(?)`. So `IN (@a, @b, @c)` gives `IN (?)`.
- Then `(?), (?)` from two rows or more becomes `(?)`. So `VALUES (@a, @b), (@c, @d)` gives `VALUES (?)`.

A list with a literal keeps its length: `IN (@a, @b, 3)` gives `IN (?, ?, ?)`. A literal can come from an
attacker, who could add a value or a whole row. A value like `$5` in SQL Server is a literal here.

### A parameter with a cast

This rule is for the styles `qmark`, `pyformat`, `numeric_dollar` and `named`. It takes the place of the two
steps above. The ORMs of Python write the type after a parameter, like `$1::INTEGER` and
`%(name)s::VARCHAR`.

An element is a parameter, or a parameter with `::` and a type directly after it. A type is:

- one word or more, with one space between them: `INTEGER`, `TIMESTAMP WITHOUT TIME ZONE`. A word has the
  characters `A` to `Z`, `a` to `z`, `0` to `9` and `_`, and does not start with a digit;
- then, or not, a list of numbers in parentheses: `NUMERIC(10, 2)`. In the shape the numbers are `?`;
- then `[]`, any number of times: `VARCHAR[]`.

The two steps are:

- A list of two elements or more that all have the same text becomes a list of one: `IN ($1::INTEGER,
  $2::INTEGER)` gives `IN (?::INTEGER)`, and `(?, ?, ?)` gives `(?)`, as above.
- Then two rows or more that all have the same text, and only elements in them, become one row: `VALUES
  ($1::VARCHAR, $2::INTEGER), ($3::VARCHAR, $4::INTEGER)` gives `VALUES (?::VARCHAR, ?::INTEGER)`.

Only text that is there one more time is taken out. So `IN ($1::INTEGER, $2::BIGINT)` keeps its length, and
so does a list with a literal or with any other code.

### The rows of a multi-row insert

One kind of list with literals becomes one row. Some ORMs insert several rows with a list in which each
row ends with its position: `VALUES (@p0, @p1, 0), (@p2, @p3, 1)`. This becomes `VALUES (?, ?, 0)`, in every
dialect. The rows are joined only when all of this is true:

- The list comes right after the word `VALUES`, in any case, and it has two rows or more.
- Each row has the same number of parameters, and then one whole number.
- The numbers are 0, 1, 2 and so on, in this order, written without a sign and without a zero in front.
- No row of another form follows the list.
- Each parameter has the prefix `@` or `:`, and then a name of the characters `A` to `Z`, `a` to `z`, `0` to
  `9` and `_` that does not start with a digit.
- Each of these names is in the whole command only once, without regard to case and to the prefix.

The names of the joined rows must be parameters of the command, in every dialect. If one of them is not,
the command is not normalized.

A literal is always `?` in a shape. So the `0` at the end of the joined row comes from no other text.

For the styles `qmark`, `pyformat`, `numeric_dollar` and `named`, the rule is wider. SQLAlchemy inserts
several rows with `INSERT ... SELECT ... FROM (VALUES (%(a__0)s::VARCHAR, 0), (%(a__1)s::VARCHAR, 1)) AS
...`. There the rows are joined only when all of this is true:

- The list comes right after the word `VALUES`, in any case, and it has two rows or more.
- Each row has the same text before its number. So each row has the same number of parameters, with the
  same casts. The parameters are elements as in "A parameter with a cast".
- The numbers are 0, 1, 2 and so on, in this order, written without a sign and without a zero in front.
- No row of another form follows the list.
- Each parameter with a name or a number, like `%(a__0)s`, `:a`, `@a` or `$1`, is in the whole command
  only once. For `:a` and `@a` the prefix and the case do not count, as above, and the names must be
  parameters of the command. For every other parameter the whole text counts.
- A parameter that the driver binds by its position needs no such check: `?`, `%s`, `%b` and `%t`. One more
  of them in the text makes the driver fail, because the app gave one value too few.

The joined row is the first row, and it ends with `0`: `VALUES (?::VARCHAR, 0)`.

## The shared cases

[cases/sql-shapes.json](cases/sql-shapes.json) has the format number 1:

```json
{
  "format": 1,
  "about": "...",
  "cases": [
    {
      "group": "names that must be parameters of the command",
      "name": "Each name must be a parameter",
      "dialects": ["postgresql"],
      "sql": "SELECT * FROM Users WHERE Id = @id AND Age > @Age",
      "parameters": ["id"],
      "statements": ["SELECT * FROM Users WHERE Id = @id AND Age > @Age"]
    }
  ]
}
```

| Field | Needed | Meaning |
|---|---|---|
| `group`, `name` | Yes | For the reader. Several cases can have the same name |
| `dialects` | Yes | The case holds for each of these dialects |
| `style` | No | The [parameter style](#the-parameter-styles): `ado`, `qmark`, `pyformat`, `numeric_dollar` or `named`. Without it the style is `ado` |
| `sql` | Yes | The command text |
| `parameters` | No | The names of the parameters of the command, with or without a prefix. An empty name is a parameter without a name. An empty list is a command without parameters: the driver does not read its text for `%s` |
| `statements` | Yes | The statements that the guard must give |
| `limit_key` | When there are several statements | The [limit key](#the-limit-key) |
| `differs_from` | No | Another command text. Its statements must be different. This is the legal command of an attack |
| `same_as` | No | Another command text. Its statements must be the same |

A test of the cases does this for each case and each of its dialects:

1. Without `parameters`: give the command to the normalizer alone. The rules for
   [names that must be parameters](#names-that-must-be-parameters-of-the-command) do not apply, and the
   driver reads the text for `%s`. With `parameters`: apply the rules, with these names.
2. Compare the result with `statements`.
3. Check the kind of the entries, `sql` for one statement and `sql-batch` for several, and the limit key.
4. Do the same for the text in `differs_from` or `same_as`, with the same parameters, and compare.

An implementation runs the cases of the styles that it has. The .NET implementation has the style `ado`.
The Python implementation has all five: it has `ado` only to run these cases.

The test fails for a format number, a dialect, a style or a field that it does not know.
