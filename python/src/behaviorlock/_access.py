"""One thing that a request did, and the report of an access that the profile does not allow."""

from __future__ import annotations

from collections.abc import Iterable
from dataclasses import dataclass, replace

from ._text import ordinal

CALLER_KIND = "caller"
SQL_KIND = "sql"
SQL_BATCH_KIND = "sql-batch"
HTTP_KIND = "http"
ROWS_KIND = "rows"
AFFECTED_KIND = "affected"
RESPONSE_KIND = "response"

# The highest number of a limit: the highest signed 64-bit number, as in every implementation.
MAX_LIMIT = 2**63 - 1


@dataclass(frozen=True, slots=True)
class ResourceAccess:
    """
    One thing that a request did and that the profile must allow, for example a SQL statement shape, an
    outbound host, the kind of caller, or a number of rows.
    """

    kind: str
    key: str

    up_to: int | None = None
    """
    None for an access that the profile must list word for word. A number makes the access a limit: the
    profile keeps the highest number that is allowed for this kind and key, and every number up to it passes.
    In the profile file a limit has the form `kind: up to 100 key`.
    """

    @property
    def only_checked_when_recorded(self) -> bool:
        """
        True for a caller and for a limit. The guard checks such an access only when the profile of the
        endpoint has an entry to compare it with: a caller, or a limit for the same thing.
        """
        return self.up_to is not None or self.kind == CALLER_KIND

    @staticmethod
    def sql(statement_shape: str) -> ResourceAccess:
        """The SQL statement of a command that has only this one statement, reduced to its shape."""
        return ResourceAccess(SQL_KIND, statement_shape)

    @staticmethod
    def sql_batch(statement_shape: str) -> ResourceAccess:
        """
        One SQL statement of a command with several statements, reduced to its shape. It has its own kind,
        so a statement that the profile has only as a command of its own cannot be part of such a command.
        """
        return ResourceAccess(SQL_BATCH_KIND, statement_shape)

    @staticmethod
    def http(method: str, authority: str) -> ResourceAccess:
        """
        One outbound HTTP call: the method, and the scheme, host and port of the target, for example
        `GET https://api.example.com`. The path is not part of it.
        """
        return ResourceAccess(HTTP_KIND, f"{method} {authority}")

    @staticmethod
    def rows(statement_shapes: str, count: int) -> ResourceAccess:
        """The rows that the app read from one command with these statement shapes."""
        return ResourceAccess(ROWS_KIND, f"from {statement_shapes}", count)

    @staticmethod
    def affected(statement_shapes: str, count: int) -> ResourceAccess:
        """The rows that one command changed. The key is the key of `rows` for the same command."""
        return ResourceAccess(AFFECTED_KIND, f"from {statement_shapes}", count)

    @staticmethod
    def response_size(size: int) -> ResourceAccess:
        """The size of the response body of one request, in bytes."""
        return ResourceAccess(RESPONSE_KIND, "bytes", size)

    @staticmethod
    def caller(
        signed_in: bool,
        roles: Iterable[str] = (),
        claims: Iterable[tuple[str, str]] = (),
    ) -> ResourceAccess:
        """
        The kind of caller: `anonymous`, `signed in, no role`, or the sorted list of all roles, for example
        `signed in, role admin, role support`. The whole list must match, so that a recording with a caller
        that has two roles does not allow a caller with only one of them.

        The claims are pairs of a type and a value. They follow the roles, sorted by type and value, for
        example `signed in, no role, scope orders.read, scope orders.write`. A value with spaces counts as a
        list of values, like the `scope` claim of OAuth.
        """
        if not signed_in:
            return _ANONYMOUS

        distinct_roles = sorted(set(roles), key=ordinal)
        distinct_claims = sorted(
            {(kind, value) for kind, values in claims for value in values.split(" ") if value},
            key=lambda claim: (ordinal(claim[0]), ordinal(claim[1])),
        )
        if not distinct_roles and not distinct_claims:
            return _WITHOUT_ROLE

        parts = ["signed in"]
        parts.extend(f"role {role}" for role in distinct_roles)
        if not distinct_roles:
            parts.append("no role")
        parts.extend(f"{kind} {value}" for kind, value in distinct_claims)
        return ResourceAccess(CALLER_KIND, ", ".join(parts))

    def with_count(self, count: int) -> ResourceAccess:
        """This limit with another number."""
        return replace(self, up_to=count)

    def rounded_up(self) -> ResourceAccess:
        """
        The limit as it is recorded and reported: the number is rounded up to 0, 1, 10, 100 and so on.
        A small change of the data then does not change the profile. An access that is not a limit is
        returned as it is.
        """
        return self if self.up_to is None else replace(self, up_to=_round_up(self.up_to))

    def __str__(self) -> str:
        """The form that is stored in the profile file."""
        return f"{self.kind}: {self.key}" if self.up_to is None else f"{self.kind}: up to {self.up_to} {self.key}"


_ANONYMOUS = ResourceAccess(CALLER_KIND, "anonymous")
_WITHOUT_ROLE = ResourceAccess(CALLER_KIND, "signed in, no role")


def _round_up(number: int) -> int:
    if number <= 0:
        return 0

    step = 1
    while step < number and step <= MAX_LIMIT // 10:
        step *= 10

    # No higher step fits into a signed 64-bit number.
    return MAX_LIMIT if step < number else step


@dataclass(frozen=True, slots=True)
class GuardViolation:
    """An access that is not in the profile of its endpoint."""

    endpoint: str
    access: ResourceAccess
    blocked: bool

    request_id: str | None = None
    """The id of the request that made the access, when the web framework has one. None in a guard scope."""

    hint: str | None = None
    """A short text that can help to find the cause, or None."""


class GuardViolationError(Exception):
    """
    Raised in the code that made an access which the guard blocked. The middleware turns it into a 403.
    In a guard scope there is no response, so the code of the scope gets it.
    """

    def __init__(self, violation: GuardViolation) -> None:
        message = f"BehaviorLock blocked '{violation.access}' for endpoint '{violation.endpoint}'."
        super().__init__(message if violation.hint is None else f"{message} {violation.hint}")
        self.violation = violation
