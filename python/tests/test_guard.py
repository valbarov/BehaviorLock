from __future__ import annotations

import asyncio
import threading

import pytest

from behaviorlock import (
    AccessGuard,
    EndpointProfile,
    GuardContext,
    GuardMode,
    GuardViolation,
    GuardViolationError,
    LiveSettings,
    ResourceAccess,
    effective_mode,
)

OFF, LEARN, AUDIT, ENFORCE = GuardMode.OFF, GuardMode.LEARN, GuardMode.AUDIT, GuardMode.ENFORCE

GET = "GET /products"
KNOWN = ResourceAccess.sql("SELECT * FROM Products")
UNKNOWN = ResourceAccess.sql("SELECT * FROM Users")


class CollectingSink:
    def __init__(self) -> None:
        self.items: list[GuardViolation] = []

    def report(self, violation: GuardViolation) -> None:
        self.items.append(violation)


class Setup:
    def __init__(self, mode: GuardMode, *, enforce_limits: bool = True) -> None:
        self.profile = EndpointProfile()
        self.profile.allow(GET, KNOWN)
        self.settings = LiveSettings(mode, enforce_limits)
        self.sink = CollectingSink()
        self.guard = AccessGuard(self.profile, self.settings, [self.sink])


def test_learn_mode_adds_the_access_to_the_profile() -> None:
    setup = Setup(LEARN)

    with setup.guard.use_context(GuardContext(GET)):
        setup.guard.check(UNKNOWN)

    assert setup.profile.is_allowed(GET, UNKNOWN)
    assert setup.sink.items == []


def test_learn_mode_records_a_limit_rounded_up() -> None:
    setup = Setup(LEARN)

    with setup.guard.use_context(GuardContext(GET)):
        setup.guard.check(ResourceAccess.rows("SELECT ?", 42))

    assert setup.profile.to_dict()[GET] == ["rows: up to 100 from SELECT ?", "sql: SELECT * FROM Products"]


def test_enforce_mode_allows_a_known_access() -> None:
    setup = Setup(ENFORCE)

    with setup.guard.use_context(GuardContext(GET)):
        setup.guard.check(KNOWN)

    assert setup.sink.items == []


def test_enforce_mode_blocks_an_unknown_access_and_marks_the_request() -> None:
    setup = Setup(ENFORCE)

    with (
        setup.guard.use_context(GuardContext(GET, request_id="r1")) as context,
        pytest.raises(GuardViolationError) as error,
    ):
        setup.guard.check(UNKNOWN)

    assert error.value.violation == GuardViolation(GET, UNKNOWN, blocked=True, request_id="r1")
    assert str(error.value) == "BehaviorLock blocked 'sql: SELECT * FROM Users' for endpoint 'GET /products'."
    assert context is not None and context.violation is error.value.violation
    assert setup.sink.items == [error.value.violation]


def test_enforce_mode_blocks_every_access_of_an_endpoint_without_a_profile() -> None:
    setup = Setup(ENFORCE)

    with setup.guard.use_context(GuardContext("GET /new-endpoint")), pytest.raises(GuardViolationError):
        setup.guard.check(KNOWN)


def test_audit_mode_reports_an_unknown_access_without_blocking() -> None:
    setup = Setup(AUDIT)

    with setup.guard.use_context(GuardContext(GET)) as context:
        setup.guard.check(UNKNOWN)

    assert setup.sink.items == [GuardViolation(GET, UNKNOWN, blocked=False)]
    assert context is not None and context.violation is None


@pytest.mark.parametrize("mode", [LEARN, AUDIT, ENFORCE])
def test_access_is_ignored_outside_a_request(mode: GuardMode) -> None:
    setup = Setup(mode)

    setup.guard.check(UNKNOWN)

    assert not setup.guard.is_active
    assert setup.sink.items == []
    assert not setup.profile.is_allowed(GET, UNKNOWN)


def test_access_is_ignored_when_the_guard_is_off() -> None:
    setup = Setup(OFF)

    with setup.guard.use_context(GuardContext(GET, ENFORCE)):
        assert not setup.guard.is_active
        setup.guard.check(UNKNOWN)

    assert setup.sink.items == []


@pytest.mark.parametrize("mode", [LEARN, AUDIT, ENFORCE])
def test_guard_is_active_inside_a_request_in_every_mode_but_off(mode: GuardMode) -> None:
    setup = Setup(mode)

    with setup.guard.use_context(GuardContext(GET)):
        assert setup.guard.is_active


@pytest.mark.parametrize("mode", [LEARN, AUDIT, ENFORCE])
def test_a_request_without_a_route_is_not_recorded_and_not_checked(mode: GuardMode) -> None:
    setup = Setup(mode)

    with setup.guard.use_context(GuardContext(resolve=lambda: None)):
        setup.guard.check(UNKNOWN)

    assert setup.sink.items == []
    assert setup.profile.endpoint_count == 1


def test_the_endpoint_is_asked_for_until_the_route_is_known() -> None:
    setup = Setup(ENFORCE)
    route: list[str] = []
    calls = 0

    def resolve() -> tuple[str, GuardMode | None] | None:
        nonlocal calls
        calls += 1
        return (route[0], None) if route else None

    with setup.guard.use_context(GuardContext(resolve=resolve)) as context:
        assert context is not None
        setup.guard.check(UNKNOWN)  # Before routing: nothing to compare with.
        route.append(GET)
        setup.guard.check(KNOWN)
        with pytest.raises(GuardViolationError):
            setup.guard.check(UNKNOWN)
        assert context.endpoint == GET

    assert calls == 2  # The key is kept when it is known.


# A caller and a limit are checked only when the profile has an entry to compare them with.


def test_a_caller_is_not_checked_when_the_profile_has_no_caller() -> None:
    setup = Setup(ENFORCE)

    with setup.guard.use_context(GuardContext(GET)):
        setup.guard.check(ResourceAccess.caller(signed_in=False))

    assert setup.sink.items == []


def test_another_caller_is_blocked_when_the_profile_has_a_caller() -> None:
    setup = Setup(ENFORCE)
    setup.profile.allow(GET, ResourceAccess.caller(signed_in=True, roles=["admin"]))

    with setup.guard.use_context(GuardContext(GET)):
        setup.guard.check(ResourceAccess.caller(signed_in=True, roles=["admin"]))
        with pytest.raises(GuardViolationError):
            setup.guard.check(ResourceAccess.caller(signed_in=False))


def test_a_number_over_a_limit_is_blocked_and_reported_rounded_up() -> None:
    setup = Setup(ENFORCE)
    setup.profile.allow(GET, ResourceAccess.rows("SELECT ?", 100))

    with setup.guard.use_context(GuardContext(GET)):
        setup.guard.check(ResourceAccess.rows("SELECT ?", 100))
        setup.guard.check(ResourceAccess.rows("SELECT 1", 5000))  # No limit for this command.
        with pytest.raises(GuardViolationError) as error:
            setup.guard.check(ResourceAccess.rows("SELECT ?", 4321))

    assert error.value.violation.access == ResourceAccess.rows("SELECT ?", 10000)
    assert len(setup.sink.items) == 1


def test_a_number_over_a_limit_is_only_reported_when_limits_are_not_enforced() -> None:
    setup = Setup(ENFORCE, enforce_limits=False)
    setup.profile.allow(GET, ResourceAccess.rows("SELECT ?", 100))

    with setup.guard.use_context(GuardContext(GET)) as context:
        setup.guard.check(ResourceAccess.rows("SELECT ?", 101))
        with pytest.raises(GuardViolationError):
            setup.guard.check(UNKNOWN)  # Only limits are report-only.

    assert setup.sink.items[0] == GuardViolation(GET, ResourceAccess.rows("SELECT ?", 1000), blocked=False)
    assert context is not None and context.violation is setup.sink.items[1]


def test_a_statement_that_the_profile_has_only_as_its_own_command_gets_a_hint() -> None:
    setup = Setup(ENFORCE)

    with setup.guard.use_context(GuardContext(GET)), pytest.raises(GuardViolationError) as error:
        setup.guard.check(ResourceAccess.sql_batch(KNOWN.key))

    hint = error.value.violation.hint
    assert hint is not None and hint.startswith("The profile has this statement only as a command of its own")
    assert str(error.value).endswith(hint)


# The modes.


@pytest.mark.parametrize(
    ("global_mode", "endpoint_mode", "expected"),
    [
        (OFF, None, OFF),
        (OFF, ENFORCE, OFF),
        (OFF, AUDIT, OFF),
        (LEARN, None, LEARN),
        (LEARN, OFF, LEARN),
        (LEARN, ENFORCE, LEARN),
        (AUDIT, None, AUDIT),
        (AUDIT, OFF, OFF),
        (AUDIT, ENFORCE, ENFORCE),
        (ENFORCE, None, ENFORCE),
        (ENFORCE, OFF, OFF),
        (ENFORCE, AUDIT, AUDIT),
    ],
)
def test_effective_mode_follows_the_precedence_rules(
    global_mode: GuardMode, endpoint_mode: GuardMode | None, expected: GuardMode
) -> None:
    assert effective_mode(global_mode, endpoint_mode) is expected


@pytest.mark.parametrize("global_mode", [AUDIT, ENFORCE])
def test_effective_mode_rejects_learn_as_endpoint_mode(global_mode: GuardMode) -> None:
    with pytest.raises(ValueError, match="must be Off, Audit or Enforce"):
        effective_mode(global_mode, LEARN)


def test_context_mode_enforce_blocks_under_global_audit() -> None:
    setup = Setup(AUDIT)

    with setup.guard.use_context(GuardContext(GET, ENFORCE)), pytest.raises(GuardViolationError):
        setup.guard.check(UNKNOWN)


def test_context_mode_audit_reports_without_blocking_under_global_enforce() -> None:
    setup = Setup(ENFORCE)

    with setup.guard.use_context(GuardContext(GET, AUDIT)):
        setup.guard.check(UNKNOWN)

    assert [item.blocked for item in setup.sink.items] == [False]


def test_context_mode_off_makes_the_guard_inactive_under_global_enforce() -> None:
    setup = Setup(ENFORCE)

    with setup.guard.use_context(GuardContext(GET, OFF)):
        assert not setup.guard.is_active
        setup.guard.check(UNKNOWN)

    assert setup.sink.items == []


# Guard scopes.

JOB = "job nightly-cleanup"


def test_learn_mode_records_the_accesses_under_the_name_of_the_scope() -> None:
    setup = Setup(LEARN)

    with setup.guard.scope(JOB):
        setup.guard.check(UNKNOWN)

    assert setup.profile.to_dict()[JOB] == ["sql: SELECT * FROM Users"]


def test_learn_mode_records_a_scope_that_touches_nothing() -> None:
    setup = Setup(LEARN)

    with setup.guard.scope(JOB):
        pass

    assert setup.profile.to_dict()[JOB] == []


def test_enforce_mode_allows_a_known_access_and_raises_for_an_unknown_one() -> None:
    setup = Setup(ENFORCE)
    setup.profile.allow(JOB, KNOWN)

    with setup.guard.scope(JOB):
        setup.guard.check(KNOWN)
        with pytest.raises(GuardViolationError) as error:
            setup.guard.check(UNKNOWN)

    assert error.value.violation == GuardViolation(JOB, UNKNOWN, blocked=True)
    assert not setup.profile.contains_endpoint("job other")


def test_a_scope_without_a_profile_can_touch_nothing_in_enforce_mode() -> None:
    setup = Setup(ENFORCE)

    with setup.guard.scope(JOB), pytest.raises(GuardViolationError):
        setup.guard.check(KNOWN)

    assert not setup.profile.contains_endpoint(JOB)


def test_the_guard_is_inactive_again_when_the_scope_ends() -> None:
    setup = Setup(ENFORCE)

    with pytest.raises(RuntimeError), setup.guard.scope(JOB):
        assert setup.guard.is_active
        raise RuntimeError("the job failed")

    assert setup.guard.current_context() is None
    assert not setup.guard.is_active


def test_an_inner_scope_gives_the_context_back_to_the_outer_one() -> None:
    setup = Setup(LEARN)

    with setup.guard.scope("job outer"):
        outer = setup.guard.current_context()
        with setup.guard.scope("job inner"):
            setup.guard.check(UNKNOWN)
        assert setup.guard.current_context() is outer
        setup.guard.check(KNOWN)

    assert setup.profile.to_dict()["job inner"] == ["sql: SELECT * FROM Users"]
    assert setup.profile.to_dict()["job outer"] == ["sql: SELECT * FROM Products"]


def test_the_scope_stays_open_across_an_await_and_in_a_task() -> None:
    setup = Setup(LEARN)

    async def touch(access: ResourceAccess) -> None:
        await asyncio.sleep(0)
        setup.guard.check(access)

    async def job() -> None:
        with setup.guard.scope(JOB):
            await asyncio.sleep(0)
            setup.guard.check(KNOWN)
            await asyncio.gather(touch(UNKNOWN), asyncio.to_thread(setup.guard.check, ResourceAccess.sql("SELECT 3")))
        await touch(ResourceAccess.sql("SELECT 4"))  # After the scope: not recorded.

    asyncio.run(job())

    assert setup.profile.to_dict()[JOB] == ["sql: SELECT * FROM Products", "sql: SELECT * FROM Users", "sql: SELECT 3"]


def test_a_thread_that_the_code_starts_itself_is_outside_the_scope() -> None:
    setup = Setup(ENFORCE)
    active: list[bool] = []

    with setup.guard.scope(JOB):
        thread = threading.Thread(target=lambda: active.append(setup.guard.is_active))
        thread.start()
        thread.join()

    assert active == [False]


def test_a_scope_can_have_its_own_mode() -> None:
    setup = Setup(ENFORCE)

    with setup.guard.scope(JOB, AUDIT):
        setup.guard.check(UNKNOWN)
    with setup.guard.scope(JOB, OFF):
        assert not setup.guard.is_active

    assert setup.sink.items == [GuardViolation(JOB, UNKNOWN, blocked=False)]


@pytest.mark.parametrize("global_mode", [OFF, LEARN])
def test_the_global_modes_off_and_learn_beat_the_mode_of_a_scope(global_mode: GuardMode) -> None:
    setup = Setup(global_mode)

    with setup.guard.scope(JOB, ENFORCE):
        setup.guard.check(UNKNOWN)

    assert setup.sink.items == []
    assert setup.profile.is_allowed(JOB, UNKNOWN) == (global_mode is LEARN)


def test_a_change_of_the_global_mode_reaches_a_scope_that_is_already_open() -> None:
    setup = Setup(AUDIT)

    with setup.guard.scope(JOB):
        setup.guard.check(UNKNOWN)
        setup.settings.mode = ENFORCE
        with pytest.raises(GuardViolationError):
            setup.guard.check(UNKNOWN)
        setup.settings.mode = OFF
        setup.guard.check(UNKNOWN)

    assert [item.blocked for item in setup.sink.items] == [False, True]


def test_learn_is_not_legal_as_the_mode_of_a_scope() -> None:
    setup = Setup(ENFORCE)

    with pytest.raises(ValueError, match="must be Off, Audit or Enforce"), setup.guard.scope(JOB, LEARN):
        pass


@pytest.mark.parametrize("name", ["", "  "])
def test_a_scope_needs_a_name(name: str) -> None:
    setup = Setup(ENFORCE)

    with pytest.raises(ValueError, match="A scope needs a name"), setup.guard.scope(name):
        pass
