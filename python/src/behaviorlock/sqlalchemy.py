"""
Checks the commands of a SQLAlchemy engine, sync or async: each statement before it runs, the rows that the
app reads, and the rows that a command changed. Use `BehaviorLock.guard_engine`.
"""

from __future__ import annotations

import contextlib
import threading
import weakref
from collections.abc import Iterator
from typing import TYPE_CHECKING, Any

import sqlalchemy
from sqlalchemy import event

from ._access import GuardViolationError
from ._commands import CommandShapes, SqlCommandGuard
from ._dialect import DialectRules, ParameterStyle, SqlDialect
from ._sinks import logger

if TYPE_CHECKING:
    from ._lock import BehaviorLock

_SHAPES = "_behaviorlock_shapes"

_DIALECTS = {
    "postgresql": SqlDialect.POSTGRESQL,
    "mysql": SqlDialect.MYSQL,
    "mariadb": SqlDialect.MYSQL,
    "mssql": SqlDialect.SQLSERVER,
    "sqlite": SqlDialect.STANDARD,
    "oracle": SqlDialect.STANDARD,
}

# When a driver of the style `pyformat` reads the command text for `%s`. This was read in the source of each
# driver. A driver that is not here counts as one that never reads the text: `%s` then stays in the shape,
# and that is always safe.
_READS_WITH_ANY_PARAMETERS = frozenset(
    {"psycopg", "psycopg_async", "psycopg2", "pymysql", "aiomysql", "asyncmy", "mysqldb"}
)
_READS_WITH_SOME_PARAMETERS = frozenset({"mysqlconnector", "pg8000"})

_engines: weakref.WeakKeyDictionary[Any, list[Any]] = weakref.WeakKeyDictionary()
_engines_lock = threading.Lock()


def dialect_of(name: str) -> SqlDialect:
    """The dialect of the guard for the name of a SQLAlchemy dialect, for example `postgresql`."""
    return _DIALECTS.get(name, SqlDialect.UNKNOWN)


def describe(engine: Any) -> str:
    """
    The database of an engine as it is in the profile, for example `SQLAlchemy/postgresql+psycopg 2.1`:
    the dialect and the driver, and the version of SQLAlchemy without its last part. SQLAlchemy writes most
    of the SQL, so its version is the version that can change the shapes.
    """
    dialect = engine.dialect
    version = ".".join(sqlalchemy.__version__.split(".")[:2])
    return f"SQLAlchemy/{dialect.name}+{dialect.driver} {version}"


def guard_engine(lock: BehaviorLock, engine: Any) -> Any:
    """Adds the checks of the guard to an engine. A second call for the same engine and guard does nothing."""
    sync_engine = getattr(engine, "sync_engine", engine)

    with _engines_lock:
        guards = _engines.setdefault(sync_engine, [])
        if any(known() is lock for known in guards):
            return engine
        guards.append(weakref.ref(lock))

    dialect = sync_engine.dialect
    try:
        style = ParameterStyle.of_driver(dialect.paramstyle)
    except ValueError:
        raise ValueError(
            f"BehaviorLock does not know the parameter style '{dialect.paramstyle}' of the driver "
            f"'{dialect.driver}', so it cannot guard this engine."
        ) from None

    rules = DialectRules.of(dialect_of(dialect.name), style)
    driver = dialect.driver
    named = style is ParameterStyle.NAMED
    commands: SqlCommandGuard = lock.commands
    lock.observe_database(describe(sync_engine))

    if style is ParameterStyle.PYFORMAT and driver not in _READS_WITH_ANY_PARAMETERS | _READS_WITH_SOME_PARAMETERS:
        logger.warning(
            "BehaviorLock does not know when the driver '%s' reads '%%s' in a command text. It keeps '%%s' in "
            "the shapes of this engine, so a list of parameters has one shape for each length",
            driver,
        )

    def before(connection: Any, cursor: Any, statement: str, parameters: Any, context: Any, executemany: bool) -> None:
        # Normalizing costs time and memory, so skip it when the guard would ignore the result.
        if not commands.is_active:
            return

        shapes = commands.check(
            statement,
            rules,
            has_parameters=_reads_parameters(driver, parameters, context, executemany),
            parameter_names=_names(parameters) if named else (),
        )
        if context is not None:
            setattr(context, _SHAPES, shapes)

    def after(connection: Any, cursor: Any, statement: str, parameters: Any, context: Any, executemany: bool) -> None:
        shapes = getattr(context, _SHAPES, None)
        if shapes is None or not commands.checks_limits or not commands.is_active:
            return

        if cursor.description is not None:
            # The command gives rows. They are counted while the app reads them.
            context.cursor = _CountingCursor(cursor, commands, shapes)
            return

        try:
            affected = cursor.rowcount
        except Exception:
            return
        if isinstance(affected, int):
            commands.check_affected(shapes, affected)

    event.listen(sync_engine, "before_cursor_execute", before)
    event.listen(sync_engine, "after_cursor_execute", after)
    return engine


def _reads_parameters(driver: str, parameters: Any, context: Any, executemany: bool) -> bool:
    """Whether the driver reads this command text for `%s`. See `SqlCommandGuard.check`."""
    if executemany:
        return True

    # With the execution option `no_parameters`, SQLAlchemy gives a command without parameters to the
    # driver without a parameter object at all.
    if not parameters and getattr(context, "no_parameters", False):
        return False

    if driver in _READS_WITH_ANY_PARAMETERS:
        return parameters is not None
    if driver in _READS_WITH_SOME_PARAMETERS:
        return bool(parameters)
    return False


def _names(parameters: Any) -> Iterator[str]:
    """The names of the parameters of a driver that binds by name."""
    if isinstance(parameters, (list, tuple)) and parameters and isinstance(parameters[0], dict):
        parameters = parameters[0]
    if isinstance(parameters, dict):
        for name in parameters:
            yield str(name)


class _CountingCursor:
    """
    Stands in the place of the cursor of the driver and counts the rows that the app reads. In Enforce mode
    it stops the read that would pass the limit of the endpoint, so the app never gets more rows than the
    limit. In the other modes it gives the number to the guard when the cursor closes.
    """

    __slots__ = (
        "_behaviorlock_commands",
        "_behaviorlock_count",
        "_behaviorlock_cursor",
        "_behaviorlock_done",
        "_behaviorlock_shapes",
    )

    def __init__(self, cursor: Any, commands: SqlCommandGuard, shapes: CommandShapes) -> None:
        object.__setattr__(self, "_behaviorlock_cursor", cursor)
        object.__setattr__(self, "_behaviorlock_commands", commands)
        object.__setattr__(self, "_behaviorlock_shapes", shapes)
        object.__setattr__(self, "_behaviorlock_count", 0)
        object.__setattr__(self, "_behaviorlock_done", False)

    def __getattr__(self, name: str) -> Any:
        return getattr(self._behaviorlock_cursor, name)

    def __setattr__(self, name: str, value: Any) -> None:
        setattr(self._behaviorlock_cursor, name, value)

    def fetchone(self, *args: Any, **kwargs: Any) -> Any:
        row = self._behaviorlock_cursor.fetchone(*args, **kwargs)
        if row is not None:
            self._behaviorlock_add(1)
        return row

    def fetchmany(self, *args: Any, **kwargs: Any) -> Any:
        rows = self._behaviorlock_cursor.fetchmany(*args, **kwargs)
        self._behaviorlock_add(len(rows))
        return rows

    def fetchall(self, *args: Any, **kwargs: Any) -> Any:
        rows = self._behaviorlock_cursor.fetchall(*args, **kwargs)
        self._behaviorlock_add(len(rows))
        return rows

    def __iter__(self) -> Iterator[Any]:
        for row in self._behaviorlock_cursor:
            self._behaviorlock_add(1)
            yield row

    def __next__(self) -> Any:
        row = next(self._behaviorlock_cursor)
        self._behaviorlock_add(1)
        return row

    def close(self, *args: Any, **kwargs: Any) -> Any:
        try:
            self._behaviorlock_finish()
        finally:
            result = self._behaviorlock_cursor.close(*args, **kwargs)
        return result

    def _behaviorlock_add(self, rows: int) -> None:
        count = self._behaviorlock_count + rows
        object.__setattr__(self, "_behaviorlock_count", count)

        # Only a read that the guard blocks is checked here. Every other number is given once, at the end,
        # so that Audit mode reports one number for one command.
        commands = self._behaviorlock_commands
        if rows and not self._behaviorlock_done and commands.rows_would_block(self._behaviorlock_shapes, count):
            object.__setattr__(self, "_behaviorlock_done", True)
            commands.check_rows(self._behaviorlock_shapes, count)

    def _behaviorlock_finish(self) -> None:
        if self._behaviorlock_done:
            return
        object.__setattr__(self, "_behaviorlock_done", True)

        # The close must not fail: SQLAlchemy closes a cursor in places where an exception gets lost or
        # hides another one. A blocked number is in the context of the request, so the response is a 403.
        with contextlib.suppress(GuardViolationError):
            self._behaviorlock_commands.check_rows(self._behaviorlock_shapes, self._behaviorlock_count)
