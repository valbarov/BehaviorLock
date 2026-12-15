"""The accesses of one database command, the cache of the command texts, and the check of a command."""

from __future__ import annotations

import threading
from collections.abc import Iterable
from dataclasses import dataclass, replace

from ._access import ResourceAccess
from ._dialect import DialectRules
from ._guard import AccessGuard
from ._normalizer import as_it_is, normalize_with_names
from ._text import fold, trim


@dataclass(frozen=True, slots=True)
class CommandShapes:
    """The accesses of one command text, ready for the guard."""

    statements: tuple[ResourceAccess, ...]
    """One access per statement: `sql` when the command has one statement, `sql-batch` when it has several."""

    rows: ResourceAccess
    """The `rows` limit of the command, without a real number."""

    affected: ResourceAccess
    """The `affected` limit of the command, with the same key, without a real number."""

    parameter_names: tuple[str, ...] = ()
    """
    The names that became `?` but are parameters only when the command has a parameter of that name. The names
    in the rows of a multi-row insert that the normalizer joined into one row are here too, in every dialect.
    """

    @staticmethod
    def create(sql: str, rules: DialectRules, *, has_parameters: bool) -> CommandShapes:
        statements, names = normalize_with_names(sql, rules, has_parameters=has_parameters)
        return replace(_from_statements(statements), parameter_names=names)

    @staticmethod
    def for_name(kind: str, name: str) -> CommandShapes:
        """
        The accesses of a command that is a name and not SQL text, for example `procedure dbo.GetOrders`.
        The database takes the name as it is, so nothing in it is replaced.
        """
        shape = f"{kind} {trim(name)}"
        return CommandShapes(
            (ResourceAccess.sql(shape),), ResourceAccess.rows(shape, 0), ResourceAccess.affected(shape, 0)
        )

    def with_parameters(self, sql: str, names: Iterable[str]) -> CommandShapes:
        """
        Returns these shapes when each name in `parameter_names` is a parameter of the command. Otherwise the
        database does not read such a name as a parameter, and it can be code, so the command is not
        normalized: its shape is the text as it is.
        """
        if not self.parameter_names:
            return self

        # The drivers find a parameter with or without its prefix, and without regard to case.
        known = {fold(name[1:] if name[:1] in ("@", ":") else name) for name in names}
        if all(fold(name) in known for name in self.parameter_names):
            return self

        return _from_statements((as_it_is(sql),))


def _from_statements(statements: tuple[str, ...]) -> CommandShapes:
    # One command has one reader and one number of changed rows, so a count belongs to all statements of
    # the command together. Equal statements, for example three INSERT statements, give the limit of that
    # one shape, so the number of statements is not part of the key.
    shapes = statements[0] if len(statements) == 1 else "; ".join(dict.fromkeys(statements))

    # A command with several statements gives a sql-batch access for each of them, also when they are
    # equal. So an injection that adds a statement to a single query, even a statement that the endpoint
    # runs as a command of its own, gives a command that the profile does not have. A command that is not
    # normalized is one statement: its entry is the whole text, and only the same text matches it.
    access = ResourceAccess.sql if len(statements) == 1 else ResourceAccess.sql_batch

    return CommandShapes(
        tuple(access(statement) for statement in statements),
        ResourceAccess.rows(shapes, 0),
        ResourceAccess.affected(shapes, 0),
    )


class SqlShapeCache:
    """
    Keeps the shapes of the command texts that the guard let pass. An app sends the same few texts again and
    again, so most commands need no normalizing. Thread-safe.

    The cache must not grow without end: a text that is built from user input is new each time. So it has a
    limit for the number of texts and for their length together. When a limit is reached, the cache starts
    again from empty. The texts of the app come back with the next requests.
    """

    # A longer text is never kept. Such a text is rare, and it would use much of the room.
    _MAX_TEXT_LENGTH = 20_000

    def __init__(self, size: int) -> None:
        self._size = size
        # The room for all texts together, in characters.
        self._max_characters = size * 2000
        self._commands: dict[tuple[str, DialectRules, bool], CommandShapes] = {}
        self._characters = 0
        self._lock = threading.Lock()

    def get(self, sql: str, rules: DialectRules, has_parameters: bool) -> CommandShapes | None:
        return self._commands.get((sql, rules, has_parameters)) if self._size > 0 else None

    def add(self, sql: str, rules: DialectRules, has_parameters: bool, shapes: CommandShapes) -> None:
        if self._size <= 0 or len(sql) > self._MAX_TEXT_LENGTH:
            return

        with self._lock:
            key = (sql, rules, has_parameters)
            if key in self._commands:
                return

            self._commands[key] = shapes
            self._characters += len(sql)
            if len(self._commands) > self._size or self._characters > self._max_characters:
                self._commands.clear()
                self._characters = 0

    def __len__(self) -> int:
        return len(self._commands)


class SqlCommandGuard:
    """
    Checks one database command: its statements before it runs, the number of rows that the app reads from
    it, and the number of rows that it changed. Every hook for a database library uses it, so a command gives
    the same profile entries on each way.

    It keeps the shapes of the command texts that passed, so a text is normalized once and not for every command.
    """

    def __init__(self, guard: AccessGuard, *, shape_cache_size: int = 1000, check_limits: bool = True) -> None:
        self._guard = guard
        self._cache = SqlShapeCache(shape_cache_size)
        self.checks_limits = check_limits
        """False turns the limits off: the rows that the app reads and the rows that a command changes."""

    @property
    def is_active(self) -> bool:
        """False when the guard would ignore every access. Normalizing costs time, so a caller skips the check then."""
        return self._guard.is_active

    def check(
        self,
        sql: str,
        rules: DialectRules,
        *,
        has_parameters: bool,
        parameter_names: Iterable[str] = (),
    ) -> CommandShapes:
        """
        Checks each statement of a command text. Call it before the command runs. Raises `GuardViolationError`
        when a statement must be blocked.

        `has_parameters` says whether the driver reads the text for `%s` and `%(name)s`. Most drivers do so
        when they get parameters, also an empty list, and send the text as it is when they get none. Give
        false when you are not sure: `%s` then stays in the shape, and that is always safe. The other styles
        do not use it.

        `parameter_names` has the names that the driver binds to `@name` or `:name` in the text. Give them
        only for a driver that does so. The names of a `%(name)s` style are not such names.
        """
        shapes = self._cache.get(sql, rules, has_parameters)
        known = shapes is not None
        if shapes is None:
            shapes = CommandShapes.create(sql, rules, has_parameters=has_parameters)

        # The cache keeps the shapes of the text. The parameters can differ for each command, so they are
        # compared each time.
        checked = shapes.with_parameters(sql, parameter_names)
        for statement in checked.statements:
            self._guard.check(statement)

        # Only a command that passed is kept. In Enforce mode a blocked command raises above, so the texts
        # of an attacker never fill the cache.
        if not known:
            self._cache.add(sql, rules, has_parameters, shapes)

        return checked

    def check_name(self, kind: str, name: str) -> CommandShapes:
        """Checks a command that is a name and not SQL text, for example `check_name("procedure", "dbo.GetOrders")`."""
        shapes = CommandShapes.for_name(kind, name)
        self._guard.check(shapes.statements[0])
        return shapes

    def rows_would_block(self, shapes: CommandShapes, count: int) -> bool:
        """True when `check_rows` would raise for this number now. It reports and records nothing."""
        return self.checks_limits and self._guard.would_block(shapes.rows.with_count(count))

    def check_rows(self, shapes: CommandShapes, count: int) -> None:
        """Checks the number of rows that the app read from a command."""
        if self.checks_limits:
            self._guard.check(shapes.rows.with_count(count))

    def check_affected(self, shapes: CommandShapes, count: int) -> None:
        """
        Checks the number of rows that a command changed. Call it after the command ran: the database gives
        the number only then. A negative number means that the number is not known, for example for a SELECT.
        Nothing is recorded or checked then.
        """
        if count >= 0 and self.checks_limits:
            self._guard.check(shapes.affected.with_count(count))
