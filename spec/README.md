# The BehaviorLock specification

BehaviorLock has one implementation per stack. This folder says what all of them must do in the same way,
and it holds the test cases that all of them run.

| Implementation | Folder | State |
|---|---|---|
| .NET, for ASP.NET Core | [`src`](../src) | Released |
| Python, for FastAPI and Starlette | [`python`](../python) | Version 0.1.0 |

## What is in this folder

| File | Content |
|---|---|
| [profile-format.md](profile-format.md) | The profile file, its entries, and how the guard decides with them |
| [sql-shapes.md](sql-shapes.md) | How a SQL command becomes its statement shapes, and the format of the shared cases |
| [cases/sql-shapes.json](cases/sql-shapes.json) | The shared cases for the SQL shapes |

The user documentation of each implementation is not here. For .NET it is in [`docs`](../docs), and for
Python in [`python`](../python/README.md).

## What is shared, and what is not

Shared by all implementations:

- The format of the profile file, the pending file and the approved file.
- The kinds of entries and their text.
- The rules for the SQL shapes.
- The modes, and the rules by which the guard allows, reports or blocks an access.

Different for each stack:

- **The key of an endpoint.** It has the route pattern as the web framework writes it.
- **The SQL text.** Each ORM and each driver writes its own SQL, with its own parameter style.
- **The names in `$database`.**
- **Where the caller comes from.**

So a profile belongs to one app on one stack. A .NET app cannot use the profile of a Python app. But a tool
that reads the format, like `behaviorlock egress`, works with the profile of every implementation.

## The shared cases

A shared case is a small input with the result that every implementation must give. The file format is JSON,
because every stack reads it without an extra package.

| Implementation | Test that runs the cases |
|---|---|
| .NET | [`SharedSqlCasesTests`](../tests/BehaviorLock.Tests/SharedSqlCasesTests.cs) |
| Python | [`test_shared_sql_cases.py`](../python/tests/test_shared_sql_cases.py) |

Each case file has a number in `format`. A test that does not know the number must fail. A test must also
fail for a field that it does not know, so that a wrong field name never passes without a check.

## How to change a rule

1. Change the text in this folder.
2. Add or change the cases.
3. Change each implementation until its test of the cases passes.

Do the three steps in one pull request. Then no implementation is ever behind the specification.

When the same code gives other profile entries after the change, raise the format number of the profile
file. See [The format number](profile-format.md#the-format-number).
