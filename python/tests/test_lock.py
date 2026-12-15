"""The life of the guard: the checks of the start, saving, the approved and the pending file, the mode changes."""

from __future__ import annotations

import logging
import multiprocessing
from pathlib import Path

import pytest

from behaviorlock import (
    BehaviorLock,
    BehaviorLockError,
    DatabaseMatch,
    GuardMode,
    GuardViolationError,
    ProfileFileError,
    ResourceAccess,
)
from behaviorlock._lock import compare_databases, describe_endpoints
from shop import CollectingSink, read_file, write_profile

OFF, LEARN, AUDIT, ENFORCE = GuardMode.OFF, GuardMode.LEARN, GuardMode.AUDIT, GuardMode.ENFORCE
PROFILE = {"GET /a": ["sql: SELECT 1"], "GET /b": ["http: GET https://api.example.com"]}
SELECT_1 = ResourceAccess.sql("SELECT 1")
SELECT_2 = ResourceAccess.sql("SELECT 2")


def make(folder: Path, mode: GuardMode, **options: object) -> BehaviorLock:
    return BehaviorLock(mode=mode, base_path=folder, check_http_clients=False, **options)


# ---- The start ----


@pytest.mark.parametrize("mode", [OFF, LEARN, AUDIT])
def test_starts_without_a_profile_in_the_modes_that_block_nothing(tmp_path: Path, mode: GuardMode) -> None:
    with make(tmp_path, mode) as lock:
        assert lock.profile.endpoint_count == 0


def test_enforce_does_not_start_without_a_profile(tmp_path: Path) -> None:
    lock = make(tmp_path, ENFORCE)

    with pytest.raises(BehaviorLockError, match=r"mode is Enforce, but the profile at '.*' is missing or empty"):
        lock.start()
    # The error stays: a second try does not start the guard either.
    with pytest.raises(BehaviorLockError):
        lock.start()


def test_enforce_does_not_start_with_a_profile_of_a_newer_format(tmp_path: Path) -> None:
    path = write_profile(tmp_path, PROFILE)
    path.write_text(path.read_text().replace('"2"', '"3"'))

    with pytest.raises(BehaviorLockError, match="has the format 3, and this version of BehaviorLock knows only"):
        make(tmp_path, ENFORCE).start()


def test_audit_starts_with_a_newer_format_and_warns(tmp_path: Path, caplog: pytest.LogCaptureFixture) -> None:
    path = write_profile(tmp_path, PROFILE)
    path.write_text(path.read_text().replace('"2"', '"3"'))

    with caplog.at_level(logging.WARNING, "behaviorlock"), make(tmp_path, AUDIT):
        pass

    assert "Enforce mode does not start with this profile" in caplog.text


def test_older_format_is_a_warning_in_every_mode(tmp_path: Path, caplog: pytest.LogCaptureFixture) -> None:
    path = write_profile(tmp_path, PROFILE)
    path.write_text(path.read_text().replace('"2"', '"1"'))

    with caplog.at_level(logging.WARNING, "behaviorlock"), make(tmp_path, ENFORCE):
        pass

    assert "has the format 1, and this version writes the format 2" in caplog.text


def test_a_profile_file_that_cannot_be_read_stops_every_mode(tmp_path: Path) -> None:
    (tmp_path / "behavior.lock.json").write_text("{ not json")

    for mode in GuardMode:
        with pytest.raises(ProfileFileError, match=r"behavior\.lock\.json"):
            make(tmp_path, mode)


def test_audit_warns_about_an_empty_profile(tmp_path: Path, caplog: pytest.LogCaptureFixture) -> None:
    with caplog.at_level(logging.WARNING, "behaviorlock"), make(tmp_path, AUDIT):
        pass

    assert "BehaviorLock mode is Audit, but the profile at" in caplog.text


def test_learn_in_production_logs_an_error_or_stops(tmp_path: Path, caplog: pytest.LogCaptureFixture) -> None:
    with caplog.at_level(logging.ERROR, "behaviorlock"), make(tmp_path, LEARN, environment="Production"):
        pass
    assert "BehaviorLock mode is Learn in the production environment" in caplog.text

    stopped = make(tmp_path, LEARN, environment="production", allow_learn_in_production=False)
    with pytest.raises(BehaviorLockError, match="allow_learn_in_production is false"):
        stopped.start()

    with make(tmp_path, LEARN, environment="test", allow_learn_in_production=False):
        pass


def test_start_and_stop_can_be_called_again(tmp_path: Path) -> None:
    lock = make(tmp_path, LEARN)
    lock.start()
    lock.start()
    with lock.scope("job a"):
        lock.check(SELECT_1)
    lock.stop()
    lock.stop()

    # A test can run the app a second time with the same guard.
    lock.start()
    with lock.scope("job b"):
        lock.check(SELECT_2)
    lock.close()

    assert read_file(tmp_path / "behavior.lock.json") == {
        "$format": ["2"],
        "job a": ["sql: SELECT 1"],
        "job b": ["sql: SELECT 2"],
    }


# ---- Saving ----


def test_learn_adds_to_the_file_and_keeps_what_is_there(tmp_path: Path) -> None:
    write_profile(tmp_path, {"GET /a": ["rows: up to 100 from SELECT 1", "sql: SELECT 1"]})

    with make(tmp_path, LEARN) as lock, lock.scope("GET /a"):
        lock.check(SELECT_2)
        lock.check(ResourceAccess.rows("SELECT 1", 3))

    assert read_file(tmp_path / "behavior.lock.json")["GET /a"] == [
        "rows: up to 100 from SELECT 1",
        "sql: SELECT 1",
        "sql: SELECT 2",
    ]


def test_two_guards_that_save_to_one_file_both_keep_their_entries(tmp_path: Path) -> None:
    first = make(tmp_path, LEARN)
    second = make(tmp_path, LEARN)
    first.start()
    second.start()
    with first.scope("GET /a"):
        first.check(SELECT_1)
        first.check(ResourceAccess.rows("SELECT 1", 5))
    with second.scope("GET /a"):
        second.check(SELECT_2)
        second.check(ResourceAccess.rows("SELECT 1", 500))
    with second.scope("GET /b"):
        second.check(SELECT_1)
    first.stop()
    second.stop()

    assert read_file(tmp_path / "behavior.lock.json") == {
        "$format": ["2"],
        "GET /a": ["rows: up to 1000 from SELECT 1", "sql: SELECT 1", "sql: SELECT 2"],
        "GET /b": ["sql: SELECT 1"],
    }


def _record_in_a_process(folder: str, number: int) -> None:
    lock = BehaviorLock(mode=LEARN, base_path=folder, check_http_clients=False)
    with lock, lock.scope(f"GET /worker/{number}"):
        for index in range(20):
            lock.check(ResourceAccess.sql(f"SELECT {number}, {index}"))


def test_processes_that_save_at_the_same_time_lose_nothing(tmp_path: Path) -> None:
    context = multiprocessing.get_context("spawn")
    workers = [context.Process(target=_record_in_a_process, args=(str(tmp_path), number)) for number in range(6)]
    for worker in workers:
        worker.start()
    for worker in workers:
        worker.join(60)

    assert [worker.exitcode for worker in workers] == [0] * 6
    content = read_file(tmp_path / "behavior.lock.json")
    assert sorted(key for key in content if not key.startswith("$")) == [f"GET /worker/{n}" for n in range(6)]
    assert all(len(content[f"GET /worker/{n}"]) == 20 for n in range(6))


def test_the_other_modes_never_write_the_profile(tmp_path: Path) -> None:
    path = write_profile(tmp_path, PROFILE)
    before = path.read_bytes()

    for mode in (OFF, AUDIT, ENFORCE):
        with make(tmp_path, mode) as lock, lock.scope("GET /a", AUDIT if mode is ENFORCE else None):
            lock.check(SELECT_2)

    assert path.read_bytes() == before


# ---- The approved file ----


def test_approved_accesses_are_allowed_like_the_profile(tmp_path: Path) -> None:
    write_profile(tmp_path, PROFILE)
    write_profile(tmp_path, {"GET /a": ["sql: SELECT 2"], "GET /c": ["sql: SELECT 1"]}, "approved.json")

    with make(tmp_path, ENFORCE, approved_path="approved.json") as lock:
        with lock.scope("GET /a"):
            lock.check(SELECT_1)
            lock.check(SELECT_2)
        with lock.scope("GET /c"):
            lock.check(SELECT_1)
            with pytest.raises(GuardViolationError):
                lock.check(SELECT_2)


def test_learn_does_not_read_the_approved_file(tmp_path: Path) -> None:
    write_profile(tmp_path, {"GET /a": ["sql: SELECT 2"]}, "approved.json")

    with make(tmp_path, LEARN, approved_path="approved.json") as lock, lock.scope("GET /a"):
        lock.check(SELECT_1)

    # The approved access is not in the recorded file. So it stays visible that the tests do not cover it.
    assert read_file(tmp_path / "behavior.lock.json")["GET /a"] == ["sql: SELECT 1"]


def test_missing_approved_file_is_a_warning(tmp_path: Path, caplog: pytest.LogCaptureFixture) -> None:
    write_profile(tmp_path, PROFILE)

    with caplog.at_level(logging.WARNING, "behaviorlock"):
        make(tmp_path, ENFORCE, approved_path="approved.json").start()

    assert "found no approved file at" in caplog.text


def test_approved_file_with_a_mistake_stops_the_guard(tmp_path: Path) -> None:
    write_profile(tmp_path, PROFILE)
    (tmp_path / "approved.json").write_text('{"GET /a": ["sql SELECT 2"]}')

    with pytest.raises(ProfileFileError, match=r"approved\.json"):
        make(tmp_path, AUDIT, approved_path="approved.json")


# ---- The pending file ----


def test_violations_go_to_the_pending_file(tmp_path: Path) -> None:
    write_profile(tmp_path, PROFILE)

    with make(tmp_path, AUDIT, pending_path="pending.json") as lock:
        with lock.scope("GET /a"):
            lock.check(SELECT_1)
            lock.check(SELECT_2)
            lock.check(SELECT_2)
        with lock.scope("GET /new"):
            lock.check(ResourceAccess.http("GET", "https://evil.example"))

    assert read_file(tmp_path / "pending.json") == {
        "$format": ["2"],
        "GET /a": ["sql: SELECT 2"],
        "GET /new": ["http: GET https://evil.example"],
    }


def test_a_pending_file_can_be_used_as_the_approved_file(tmp_path: Path) -> None:
    write_profile(tmp_path, PROFILE)
    with make(tmp_path, AUDIT, pending_path="pending.json") as lock, lock.scope("GET /a"):
        lock.check(SELECT_2)

    (tmp_path / "pending.json").rename(tmp_path / "approved.json")
    with make(tmp_path, ENFORCE, approved_path="approved.json") as lock, lock.scope("GET /a"):
        lock.check(SELECT_2)


def test_pending_file_keeps_at_most_the_limit_of_one_endpoint(tmp_path: Path, caplog: pytest.LogCaptureFixture) -> None:
    write_profile(tmp_path, PROFILE)
    dropped: list[tuple[str, bool, int]] = []

    lock = make(
        tmp_path,
        AUDIT,
        pending_path="pending.json",
        pending_limit=10,
        pending_limit_per_endpoint=3,
        on_dropped=lambda endpoint, endpoint_full, count: dropped.append((endpoint, endpoint_full, count)),
    )
    with caplog.at_level(logging.WARNING, "behaviorlock"), lock:
        with lock.scope("GET /a"):
            for number in range(8):
                lock.check(ResourceAccess.sql(f"SELECT {number + 10}"))
        with lock.scope("GET /b"):
            lock.check(SELECT_2)

    content = read_file(tmp_path / "pending.json")
    assert content["GET /a"] == ["sql: SELECT 10", "sql: SELECT 11", "sql: SELECT 12"]
    assert content["GET /b"] == ["sql: SELECT 2"]
    assert content["$dropped"] == ["GET /a: 5 accesses"]
    assert dropped == [("GET /a", True, 1)] * 5
    assert caplog.text.count("has reached its limit of 3 accesses") == 1


def test_pending_file_keeps_at_most_the_limit_of_all_endpoints(tmp_path: Path) -> None:
    write_profile(tmp_path, PROFILE)

    with make(tmp_path, AUDIT, pending_path="pending.json", pending_limit=4) as lock:
        for number in range(7):
            with lock.scope(f"GET /e{number}"):
                lock.check(SELECT_2)

    content = read_file(tmp_path / "pending.json")
    assert [key for key in content if not key.startswith("$")] == ["GET /e0", "GET /e1", "GET /e2", "GET /e3"]
    assert content["$dropped"] == ["GET /e4: 1 access", "GET /e5: 1 access", "GET /e6: 1 access"]


def test_two_guards_share_one_pending_file(tmp_path: Path) -> None:
    write_profile(tmp_path, PROFILE)
    first = make(tmp_path, AUDIT, pending_path="pending.json")
    second = make(tmp_path, AUDIT, pending_path="pending.json")
    first.start()
    second.start()

    with first.scope("GET /a"):
        first.check(SELECT_2)
    first.pending.write()
    with second.scope("GET /a"):
        second.check(ResourceAccess.sql("SELECT 3"))
    second.pending.write()
    first.stop()
    second.stop()

    assert read_file(tmp_path / "pending.json")["GET /a"] == ["sql: SELECT 2", "sql: SELECT 3"]


def test_pending_path_can_name_the_process(tmp_path: Path) -> None:
    import os

    write_profile(tmp_path, PROFILE)
    with make(tmp_path, AUDIT, pending_path="pending-{pid}.json") as lock, lock.scope("GET /a"):
        lock.check(SELECT_2)

    assert (tmp_path / f"pending-{os.getpid()}.json").exists()


def test_no_pending_file_without_a_path_and_none_in_learn_mode(tmp_path: Path) -> None:
    write_profile(tmp_path, PROFILE)
    with make(tmp_path, AUDIT) as lock, lock.scope("GET /a"):
        lock.check(SELECT_2)
    with make(tmp_path, LEARN, pending_path="pending.json") as lock, lock.scope("GET /a"):
        lock.check(ResourceAccess.sql("SELECT 3"))

    assert sorted(path.name for path in tmp_path.iterdir() if not path.name.endswith(".lock")) == ["behavior.lock.json"]


# ---- The mode of a running app ----


def test_mode_changes_between_off_audit_and_enforce(tmp_path: Path, caplog: pytest.LogCaptureFixture) -> None:
    write_profile(tmp_path, PROFILE)
    sink = CollectingSink()

    with (
        caplog.at_level(logging.WARNING, "behaviorlock"),
        make(tmp_path, OFF, sinks=[sink]) as lock,
        lock.scope("GET /a"),
    ):
        lock.check(SELECT_2)
        assert sink.items == []

        assert lock.change_mode(AUDIT)
        lock.check(SELECT_2)
        assert [violation.blocked for violation in sink.items] == [False]

        # The change applies to a request that is already running.
        assert lock.change_mode(ENFORCE)
        with pytest.raises(GuardViolationError):
            lock.check(SELECT_2)

        assert lock.change_mode(OFF)
        lock.check(SELECT_2)

    assert "BehaviorLock mode changed from Off to Audit" in caplog.text
    assert "BehaviorLock mode changed from Audit to Enforce" in caplog.text


def test_change_to_enforce_is_refused_without_a_profile(tmp_path: Path, caplog: pytest.LogCaptureFixture) -> None:
    with caplog.at_level(logging.ERROR, "behaviorlock"), make(tmp_path, AUDIT) as lock:
        assert not lock.change_mode(ENFORCE)
        assert not lock.change_mode(ENFORCE)
        assert lock.settings.mode is AUDIT

    # The refusal is in the log once, not for each try.
    assert caplog.text.count("The change to Enforce was refused") == 1


def test_change_from_and_to_learn_is_refused(tmp_path: Path) -> None:
    write_profile(tmp_path, PROFILE)

    with make(tmp_path, LEARN) as lock:
        assert not lock.change_mode(ENFORCE)
        assert not lock.change_mode(OFF)
        assert lock.change_mode(LEARN)
    with make(tmp_path, AUDIT) as lock:
        assert not lock.change_mode(LEARN)
        assert lock.settings.mode is AUDIT


def test_enforce_limits_changes_while_the_app_runs(tmp_path: Path) -> None:
    write_profile(tmp_path, {"GET /a": ["rows: up to 10 from SELECT 1", "sql: SELECT 1"]})
    over = ResourceAccess.rows("SELECT 1", 11)

    with make(tmp_path, ENFORCE) as lock, lock.scope("GET /a"):
        with pytest.raises(GuardViolationError):
            lock.check(over)
        lock.change_enforce_limits(False)
        lock.check(over)
        with pytest.raises(GuardViolationError):
            lock.check(SELECT_2)


# ---- The database ----


@pytest.mark.parametrize(
    ("recorded", "database", "match"),
    [
        ([], "SQLAlchemy/sqlite+pysqlite 2.1", DatabaseMatch.NOT_RECORDED),
        (["SQLAlchemy/sqlite+pysqlite 2.1"], "SQLAlchemy/sqlite+pysqlite 2.1", DatabaseMatch.SAME),
        (["SQLAlchemy/sqlite+pysqlite 2.0"], "SQLAlchemy/sqlite+pysqlite 2.1", DatabaseMatch.OTHER_VERSION),
        (["SQLAlchemy/postgresql+psycopg 2.1"], "SQLAlchemy/sqlite+pysqlite 2.1", DatabaseMatch.OTHER_PROVIDER),
        (
            ["Npgsql.EntityFrameworkCore.PostgreSQL 10.0"],
            "SQLAlchemy/postgresql+psycopg 2.1",
            DatabaseMatch.OTHER_PROVIDER,
        ),
        (["A 1", "SQLAlchemy/sqlite+pysqlite 2.1"], "SQLAlchemy/sqlite+pysqlite 2.1", DatabaseMatch.SAME),
        (["A 1", "SQLAlchemy/sqlite+pysqlite 2.0"], "SQLAlchemy/sqlite+pysqlite 2.1", DatabaseMatch.OTHER_VERSION),
    ],
)
def test_databases_are_compared_by_provider_and_version(
    recorded: list[str], database: str, match: DatabaseMatch
) -> None:
    assert compare_databases(recorded, database) is match


def test_learn_records_the_database(tmp_path: Path) -> None:
    with make(tmp_path, LEARN) as lock:
        assert lock.observe_database("SQLAlchemy/sqlite+pysqlite 2.1") is DatabaseMatch.SAME
        with lock.scope("GET /a"):
            lock.check(SELECT_1)

    assert read_file(tmp_path / "behavior.lock.json")["$database"] == ["SQLAlchemy/sqlite+pysqlite 2.1"]


def test_enforce_does_not_start_with_the_profile_of_another_provider(tmp_path: Path) -> None:
    write_profile(tmp_path, PROFILE, database=["SQLAlchemy/postgresql+psycopg 2.1"])
    lock = make(tmp_path, ENFORCE)
    lock.observe_database("SQLAlchemy/sqlite+pysqlite 2.1")

    with pytest.raises(BehaviorLockError, match="does not fit the database of the app"):
        lock.start()


def test_another_provider_is_an_error_in_audit_mode_and_blocks_the_change_to_enforce(
    tmp_path: Path, caplog: pytest.LogCaptureFixture
) -> None:
    write_profile(tmp_path, PROFILE, database=["SQLAlchemy/postgresql+psycopg 2.1"])

    with caplog.at_level(logging.WARNING, "behaviorlock"), make(tmp_path, AUDIT) as lock:
        # The hook sees the database after the start here.
        assert lock.observe_database("SQLAlchemy/sqlite+pysqlite 2.1") is DatabaseMatch.OTHER_PROVIDER
        assert not lock.change_mode(ENFORCE)

    assert "Each provider writes its own SQL" in caplog.text


def test_another_version_is_a_warning(tmp_path: Path, caplog: pytest.LogCaptureFixture) -> None:
    write_profile(tmp_path, PROFILE, database=["SQLAlchemy/sqlite+pysqlite 2.0"])

    with caplog.at_level(logging.WARNING, "behaviorlock"), make(tmp_path, ENFORCE) as lock:
        assert lock.observe_database("SQLAlchemy/sqlite+pysqlite 2.1") is DatabaseMatch.OTHER_VERSION

    assert "The SQL of the two versions can differ. Record the profile again." in caplog.text


# ---- The endpoints of the app ----


def test_find_unprofiled_names_the_endpoints_without_a_profile(tmp_path: Path) -> None:
    write_profile(tmp_path, PROFILE)
    lock = make(tmp_path, AUDIT)

    assert lock.find_unprofiled(["GET /a", "GET /c", "POST /a", "* /b", "* /d"]) == ["* /d", "GET /c", "POST /a"]


def test_unprofiled_endpoints_are_in_the_log_once(tmp_path: Path, caplog: pytest.LogCaptureFixture) -> None:
    write_profile(tmp_path, PROFILE)

    with caplog.at_level(logging.WARNING, "behaviorlock"), make(tmp_path, ENFORCE) as lock:
        lock.observe_endpoints({"GET /a": None, "GET /c": None, "GET /off": OFF})
        lock.observe_endpoints({"GET /a": None, "GET /c": None, "GET /off": OFF})

    assert caplog.text.count("does not have 1 of the endpoints of the app: GET /c.") == 1


def test_an_enforced_endpoint_needs_a_profile_in_audit_mode(tmp_path: Path) -> None:
    lock = make(tmp_path, AUDIT)
    lock.start()

    with pytest.raises(BehaviorLockError, match="endpoint 'GET /a' has the mode Enforce, but the profile at"):
        lock.observe_endpoints({"GET /a": ENFORCE})
    with pytest.raises(BehaviorLockError):
        lock.observe_endpoints({"GET /a": ENFORCE})


def test_long_list_of_endpoints_is_cut() -> None:
    assert describe_endpoints(["a", "b"]) == "a, b"
    assert describe_endpoints([str(number) for number in range(25)], limit=3) == "0, 1, 2 and 22 more"


# ---- Callers ----


def test_caller_is_recorded_and_checked(tmp_path: Path) -> None:
    with make(tmp_path, LEARN) as lock, lock.scope("GET /admin"):
        lock.caller(signed_in=True, roles=["admin"])

    assert read_file(tmp_path / "behavior.lock.json")["GET /admin"] == ["caller: signed in, role admin"]

    with make(tmp_path, ENFORCE) as lock, lock.scope("GET /admin"):
        lock.caller(signed_in=True, roles=["admin"])
        with pytest.raises(GuardViolationError):
            lock.caller(signed_in=True)
    with make(tmp_path, ENFORCE, check_callers=False) as lock, lock.scope("GET /admin"):
        lock.caller(signed_in=False)
