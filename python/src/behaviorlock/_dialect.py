"""How each database reads strings, comments, names and parameters. See spec/sql-shapes.md, "The dialects"."""

from __future__ import annotations

import enum
import functools
from dataclasses import dataclass, replace


class SqlDialect(enum.Enum):
    """
    How a database reads strings and comments. The normalizer must find the end of each string exactly
    where the database finds it. If it does not, an attacker can hide code in the part between the two ends.
    """

    UNKNOWN = "unknown"
    """The database is not known. Text that databases read in different ways is not normalized."""

    STANDARD = "standard"
    """Standard strings and comments, and names in brackets, for example SQLite and Oracle."""

    SQLSERVER = "sqlserver"
    """SQL Server: standard strings, comments inside comments, and names in brackets."""

    POSTGRESQL = "postgresql"
    """PostgreSQL: dollar-quoted strings, comments inside comments, and backslash escapes that depend on a setting."""

    MYSQL = "mysql"
    """MySQL and MariaDB: `#` comments, and backslash escapes that depend on a setting."""


class ParameterStyle(enum.Enum):
    """How the driver writes a parameter in the command text."""

    ADO = "ado"
    """
    The styles of the .NET drivers: `@name`, `:name` and `$1`, by dialect. The shared cases of the
    specification use it when they name no style. No Python driver uses it.
    """

    QMARK = "qmark"
    """`?`, for example sqlite3 and pyodbc."""

    PYFORMAT = "pyformat"
    """`%s` and `%(name)s`, for example psycopg, PyMySQL and mysqlclient."""

    NUMERIC_DOLLAR = "numeric_dollar"
    """`$1`, for example asyncpg."""

    NAMED = "named"
    """`:name` and `:1`, for example oracledb."""

    @staticmethod
    def of_driver(paramstyle: str) -> ParameterStyle:
        """Returns the style for the `paramstyle` of a DB-API module, or for the name that SQLAlchemy gives it."""
        try:
            return _PARAMSTYLES[paramstyle]
        except KeyError:
            raise ValueError(f"BehaviorLock does not know the parameter style '{paramstyle}'.") from None


_PARAMSTYLES = {
    "qmark": ParameterStyle.QMARK,
    "format": ParameterStyle.PYFORMAT,
    "pyformat": ParameterStyle.PYFORMAT,
    "numeric_dollar": ParameterStyle.NUMERIC_DOLLAR,
    "named": ParameterStyle.NAMED,
    "numeric": ParameterStyle.NAMED,
}


class Reads(enum.Enum):
    """Whether a database reads some text in a certain way."""

    NO = 0
    YES = 1
    UNSURE = 2
    """It depends on a setting of the server, or the database is not known."""


class DollarDigits(enum.Enum):
    """What `$` with digits, for example `$1`, is in a database."""

    NAME = 0
    """No rule, as in MySQL: `$` stays in the shape."""

    PARAMETER = 1
    """A parameter, as in PostgreSQL."""

    LITERAL = 2
    """A value: a money literal in SQL Server. It becomes `?`, but it is not a parameter."""


@dataclass(frozen=True, slots=True)
class DialectRules:
    """The points where databases and drivers differ in how they read a command text."""

    backslash_escapes: Reads
    """Whether a backslash escapes the next character in a string."""

    dollar_quotes: Reads
    """Whether `$$...$$` and `$tag$...$tag$` are strings, as in PostgreSQL."""

    hash_comments: Reads
    """Whether `#` starts a comment, as in MySQL."""

    nested_comments: Reads
    """Whether a comment can contain a comment."""

    bracket_names: Reads
    """Whether `[...]` is a name, as in SQL Server and SQLite."""

    parameter_prefixes: str
    """
    The characters that start a named parameter, for example `@name`. Only the prefixes that the drivers of
    the database use: in other places the same text can be code, for example `$IDENTITY` in SQL Server.
    """

    dollar_digits: DollarDigits
    """What `$1` is, when `$` is not one of the prefixes."""

    names_need_parameters: bool
    """Whether `@name` and `:name` are parameters only when the command has a parameter of that name."""

    # The fields from here on are false for the style of the .NET drivers.

    question_marks: bool = False
    """Whether `?` is a parameter of the driver."""

    percent_parameters: bool = False
    """Whether `%s` and `%(name)s` are parameters of the driver, when the command has parameters."""

    casts: bool = False
    """Whether a parameter in a list can have a cast, like `$1::INTEGER`."""

    @staticmethod
    def of(dialect: SqlDialect, style: ParameterStyle = ParameterStyle.ADO) -> DialectRules:
        """The rules for a database and the parameter style of its driver."""
        return _rules(dialect, style)


_NO, _YES, _UNSURE = Reads.NO, Reads.YES, Reads.UNSURE

_ADO = {
    # SQLite takes @name, :name and $name. Oracle takes :name.
    SqlDialect.STANDARD: DialectRules(_NO, _NO, _NO, _NO, _YES, "@:$", DollarDigits.PARAMETER, False),
    # $IDENTITY, $ROWGUID and $action are columns, and $12 is money. ':' is no parameter.
    SqlDialect.SQLSERVER: DialectRules(_NO, _NO, _NO, _YES, _YES, "@", DollarDigits.LITERAL, False),
    # Backslash escapes: on in E'...' strings, and in all strings when standard_conforming_strings is off.
    # $1 is a parameter of the database. Npgsql changes @name and :name to $1 when the command has them.
    SqlDialect.POSTGRESQL: DialectRules(_UNSURE, _YES, _NO, _YES, _NO, "@:", DollarDigits.PARAMETER, True),
    # Backslash escapes: on by default, off with the SQL mode NO_BACKSLASH_ESCAPES.
    # '$' is part of a name, and ':' is no parameter.
    SqlDialect.MYSQL: DialectRules(_UNSURE, _NO, _YES, _NO, _NO, "@", DollarDigits.NAME, False),
    # The database can be any of them. So $name stays in the shape, $1 is a value and not a parameter,
    # and @name and :name must be parameters of the command.
    SqlDialect.UNKNOWN: DialectRules(_UNSURE, _UNSURE, _UNSURE, _UNSURE, _UNSURE, "@:", DollarDigits.LITERAL, True),
}


@functools.cache
def _rules(dialect: SqlDialect, style: ParameterStyle) -> DialectRules:
    rules = _ADO[dialect]
    if style is ParameterStyle.ADO:
        return rules

    if dialect in (SqlDialect.POSTGRESQL, SqlDialect.UNKNOWN):
        # In these dialects a name is a parameter only when the driver makes it one. In PostgreSQL '@' is
        # an operator, and ':' is part of a slice like a[1:n]. Only a driver of the style "named" binds
        # ':name', and then the name must be a parameter of the command. No Python driver binds '@name'.
        named = style is ParameterStyle.NAMED
        rules = replace(rules, parameter_prefixes=":" if named else "", names_need_parameters=named)

    return replace(
        rules,
        question_marks=style is ParameterStyle.QMARK,
        percent_parameters=style is ParameterStyle.PYFORMAT,
        casts=True,
    )
