"""The modes, the context of a request, and the check of one access. See spec/profile-format.md."""

from __future__ import annotations

import contextvars
import enum
from collections.abc import Callable, Iterable, Iterator
from contextlib import contextmanager
from typing import Protocol

from ._access import SQL_BATCH_KIND, GuardViolation, GuardViolationError, ResourceAccess
from ._profile import EndpointProfile


class GuardMode(enum.Enum):
    OFF = "Off"
    """The guard does nothing."""

    LEARN = "Learn"
    """The guard adds each access to the profile. For tests, not for production."""

    AUDIT = "Audit"
    """The guard reports each access that is not in the profile, and blocks nothing."""

    ENFORCE = "Enforce"
    """The guard reports and blocks each access that is not in the profile."""


_ENDPOINT_MODES = (GuardMode.OFF, GuardMode.AUDIT, GuardMode.ENFORCE)


def require_endpoint_mode(mode: GuardMode) -> GuardMode:
    """
    Only Off, Audit and Enforce are legal for one endpoint or scope. Learn on one endpoint in production
    would allow every access there without a report.
    """
    if mode not in _ENDPOINT_MODES:
        raise ValueError(
            "The mode of one endpoint or scope must be Off, Audit or Enforce. Learn is only legal as the global mode."
        )
    return mode


def effective_mode(global_mode: GuardMode, endpoint_mode: GuardMode | None) -> GuardMode:
    """
    Returns the mode that applies to one endpoint. Global Off turns the guard off for every endpoint.
    Global Learn records every endpoint, so the profile covers all of them. Global Audit or Enforce gives
    the mode of the endpoint when it has one, else the global mode.
    """
    if global_mode in (GuardMode.OFF, GuardMode.LEARN) or endpoint_mode is None:
        return global_mode
    return require_endpoint_mode(endpoint_mode)


class LiveSettings:
    """
    The settings that can change while the app runs: the global mode, and whether a number over a limit is
    blocked. Each check reads them, so a change also reaches a request that is already running.
    """

    def __init__(self, mode: GuardMode = GuardMode.AUDIT, enforce_limits: bool = True) -> None:
        self.mode = mode
        self.enforce_limits = enforce_limits
        """False means that a number over a limit is reported, but not blocked."""


class GuardContext:
    """State of the request or scope that is being guarded."""

    __slots__ = ("_endpoint", "_mode", "_resolve", "request_id", "violation")

    def __init__(
        self,
        endpoint: str | None = None,
        mode: GuardMode | None = None,
        *,
        resolve: Callable[[], tuple[str, GuardMode | None] | None] | None = None,
        request_id: str | None = None,
    ) -> None:
        """
        `endpoint` is the endpoint key, for example `GET /products/{id}`, and `mode` is the own mode of the
        endpoint or scope. A web framework knows the route only after routing, so the middleware can give
        a function in `resolve` that returns the key and the mode, or None while the route is not known.
        The function is called at each access until it gives a key.
        """
        self._endpoint = endpoint
        self._mode = mode
        self._resolve = resolve

        self.request_id = request_id
        """The id of the request, for the violations of this context. None in a guard scope."""

        self.violation: GuardViolation | None = None
        """Set when an access of this request was blocked."""

    @property
    def endpoint(self) -> str | None:
        """The endpoint key, or None while the route of the request is not known."""
        if self._endpoint is None and self._resolve is not None:
            resolved = self._resolve()
            if resolved is not None:
                self._endpoint, self._mode = resolved
                self._resolve = None
        return self._endpoint

    @property
    def mode(self) -> GuardMode | None:
        """The own mode of the endpoint or scope. None means that it has none, so the global mode applies."""
        if self._resolve is not None:
            _ = self.endpoint
        return self._mode


class ViolationSink(Protocol):
    """Gets each access that the profile does not allow, blocked or not."""

    def report(self, violation: GuardViolation) -> None: ...


_OLD_PROFILE_HINT = (
    "The profile has this statement only as a command of its own, not in a command with several statements. "
    "This can be an injection that added a statement. "
    "If an older version of BehaviorLock recorded the profile, record it again."
)


class AccessGuard:
    """
    Checks one resource access against the profile of the current endpoint or scope. Call it from your own
    code to guard a resource that the package does not cover.
    """

    def __init__(
        self,
        profile: EndpointProfile,
        settings: LiveSettings,
        sinks: Iterable[ViolationSink] = (),
    ) -> None:
        self.profile = profile
        self.settings = settings
        self._sinks = list(sinks)

        # Each guard has its own variable. So two guards in one process, for example of two apps in one test
        # run, do not see the requests of each other.
        self._current: contextvars.ContextVar[GuardContext | None] = contextvars.ContextVar(
            "behaviorlock_context", default=None
        )

    def add_sink(self, sink: ViolationSink) -> None:
        """Adds a sink that gets each violation from now on."""
        self._sinks.append(sink)

    def current_context(self) -> GuardContext | None:
        """The context of the current request or scope, or None outside of them."""
        return self._current.get()

    @contextmanager
    def use_context(self, context: GuardContext | None) -> Iterator[GuardContext | None]:
        """Makes the context the current one. The context from before applies again at the end."""
        token = self._current.set(context)
        try:
            yield context
        finally:
            self._current.reset(token)

    @property
    def is_active(self) -> bool:
        """
        False when `check` would ignore every access: the mode of the current request is Off, or the code
        runs outside a guarded request. Callers can then skip the work of building the access.
        """
        return self._mode_of(self._current.get()) is not GuardMode.OFF

    def check(self, access: ResourceAccess) -> None:
        """
        Call this before a resource is touched. Raises `GuardViolationError` when the access must be blocked.
        A limit is recorded and reported with its number rounded up to 0, 1, 10, 100 and so on. A number over
        a limit is not blocked when `LiveSettings.enforce_limits` is false.
        """
        context = self._current.get()
        if context is None or self.settings.mode is GuardMode.OFF:
            return

        # A request whose route is not known has no key in the profile. Nothing can be recorded or compared.
        # The key comes first: the route also gives the own mode of the endpoint.
        endpoint = context.endpoint
        if endpoint is None:
            return

        mode = effective_mode(self.settings.mode, context._mode)
        if mode is GuardMode.OFF:
            return

        profile = self.profile
        if mode is GuardMode.LEARN:
            profile.allow(endpoint, access.rounded_up())
            return

        if profile.is_allowed(endpoint, access):
            return

        # A caller or a limit needs an entry to compare it with. Without one, there is nothing to check.
        if access.only_checked_when_recorded and not profile.has_entry_like(endpoint, access):
            return

        # A limit can be report-only.
        blocked = mode is GuardMode.ENFORCE and (access.up_to is None or self.settings.enforce_limits)
        violation = GuardViolation(
            endpoint, access.rounded_up(), blocked, request_id=context.request_id, hint=self._hint_for(endpoint, access)
        )
        for sink in self._sinks:
            sink.report(violation)

        if blocked:
            context.violation = violation
            raise GuardViolationError(violation)

    def would_block(self, access: ResourceAccess) -> bool:
        """
        True when `check` would raise for this access now. It reports nothing and records nothing. A hook uses
        it for a number that grows, like the rows of a read, so that only the blocked number is checked early.
        """
        context = self._current.get()
        if context is None or self.settings.mode is GuardMode.OFF:
            return False

        endpoint = context.endpoint
        if endpoint is None or effective_mode(self.settings.mode, context._mode) is not GuardMode.ENFORCE:
            return False

        if access.up_to is not None and not self.settings.enforce_limits:
            return False

        if self.profile.is_allowed(endpoint, access):
            return False

        return not access.only_checked_when_recorded or self.profile.has_entry_like(endpoint, access)

    @contextmanager
    def scope(self, name: str, mode: GuardMode | None = None) -> Iterator[None]:
        """
        Opens a guard context for code that runs outside a request, for example a background job or a message
        handler. Inside the scope the guard checks SQL commands and outbound calls like in a request. The name
        of the scope takes the place of the endpoint key in the profile, for example `job nightly-cleanup`.
        Use a name that no endpoint has: a scope with the key of an endpoint shares the profile of that endpoint.

        `mode` is the mode of this scope: Off, Audit or Enforce. None means the global mode. The global modes
        Off and Learn apply to every scope, like to every endpoint.

        A blocked access raises `GuardViolationError` in the code of the scope. There is no response that
        could become a 403.
        """
        if not name or not name.strip():
            raise ValueError("A scope needs a name. The name is its key in the profile.")
        if mode is not None:
            require_endpoint_mode(mode)

        if self.settings.mode is GuardMode.LEARN:
            self.profile.add_endpoint(name)

        with self.use_context(GuardContext(name, mode)):
            yield

    # A profile that an older version recorded has each statement of a command with several statements
    # as a "sql:" entry. Such a statement is now a "sql-batch:" access, so it is not in that profile.
    # An injection that adds a statement to a single query gives the same violation, so the hint names both.
    def _hint_for(self, endpoint: str, access: ResourceAccess) -> str | None:
        if access.kind == SQL_BATCH_KIND and self.profile.is_allowed(endpoint, ResourceAccess.sql(access.key)):
            return _OLD_PROFILE_HINT
        return None

    # No context means the access is outside a guarded request, for example startup code.
    # The context has the own mode of the endpoint or scope. The global mode is read for each access,
    # so a change of it also reaches a request or a scope that is already running.
    def _mode_of(self, context: GuardContext | None) -> GuardMode:
        return GuardMode.OFF if context is None else effective_mode(self.settings.mode, context.mode)
