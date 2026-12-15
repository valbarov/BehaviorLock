"""The SQLAlchemy hook on SQLite, sync and async. The same checks run on real servers in test_real_databases.py."""

from __future__ import annotations

import asyncio
from pathlib import Path
from typing import Any

import pytest
import sqlalchemy
from sqlalchemy import StaticPool, create_engine, text
from sqlalchemy.ext.asyncio import create_async_engine

import scenario
from behaviorlock import BehaviorLock, GuardMode, GuardViolationError, SqlDialect
from behaviorlock.sqlalchemy import describe, dialect_of, guard_engine
from shop import CollectingSink, read_file

OFF, LEARN, AUDIT, ENFORCE = GuardMode.OFF, GuardMode.LEARN, GuardMode.AUDIT, GuardMode.ENFORCE
KEY = "GET /notes"
QUERY = "SELECT id FROM behaviorlock_notes WHERE stars >= :stars"
LIST = "SELECT id FROM behaviorlock_notes WHERE stars >= ?"


def make(folder: Path, mode: GuardMode, **options: Any) -> tuple[BehaviorLock, CollectingSink]:
    sink = CollectingSink()
    return BehaviorLock(mode=mode, base_path=folder, sinks=[sink], check_http_clients=False, **options), sink


def new_engine() -> Any:
    engine = create_engine("sqlite://", poolclass=StaticPool, connect_args={"check_same_thread": False})
    scenario.create(engine)
    return engine


def accesses(sink: CollectingSink) -> list[str]:
    return [str(violation.access) for violation in sink.items]


def test_database_names_the_dialect_the_driver_and_the_version() -> None:
    version = ".".join(sqlalchemy.__version__.split(".")[:2])

    assert describe(create_engine("sqlite://")) == f"SQLAlchemy/sqlite+pysqlite {version}"
    assert describe(create_async_engine("sqlite+aiosqlite://").sync_engine) == f"SQLAlchemy/sqlite+aiosqlite {version}"


def test_dialects_of_sqlalchemy_have_a_dialect_of_the_guard() -> None:
    assert dialect_of("postgresql") is SqlDialect.POSTGRESQL
    assert dialect_of("mysql") is dialect_of("mariadb") is SqlDialect.MYSQL
    assert dialect_of("mssql") is SqlDialect.SQLSERVER
    assert dialect_of("sqlite") is dialect_of("oracle") is SqlDialect.STANDARD
    assert dialect_of("something") is SqlDialect.UNKNOWN


def test_work_of_another_size_has_the_same_shapes(tmp_path: Path) -> None:
    lock, _ = make(tmp_path, LEARN)
    engine = lock.guard_engine(new_engine())
    with lock, lock.scope(KEY):
        scenario.work(engine, 2)

    content = read_file(tmp_path / "behavior.lock.json")
    assert content["$database"] == [describe(engine)]
    recorded = [entry for entry in content[KEY] if entry.startswith("sql: ")]
    assert "sql: INSERT INTO behaviorlock_notes (title, stars) VALUES (?)" in recorded
    assert "sql: SELECT id FROM behaviorlock_notes WHERE title LIKE ?" in recorded

    # Sizes at or under the recorded limits: only the limits depend on the size.
    lock, sink = make(tmp_path, ENFORCE, check_limits=False)
    engine = lock.guard_engine(new_engine())
    with lock, lock.scope(KEY):
        for size in (1, 2, 3, 7):
            scenario.work(engine, size)

    assert accesses(sink) == []


def test_injection_is_blocked_before_the_driver_runs_it(tmp_path: Path) -> None:
    lock, _ = make(tmp_path, LEARN)
    engine = lock.guard_engine(new_engine())
    with lock, lock.scope(KEY):
        assert len(scenario.inject(engine, "note 1")) == 1

    lock, sink = make(tmp_path, ENFORCE)
    engine = lock.guard_engine(new_engine())
    with lock, lock.scope(KEY):
        assert len(scenario.inject(engine, "note 2")) == 1
        with pytest.raises(GuardViolationError):
            scenario.inject(engine, "x' OR '1'='1")
        with pytest.raises(GuardViolationError):
            scenario.inject(engine, "x' UNION SELECT stars, title FROM behaviorlock_notes --")

        ran: list[str] = []
        sqlalchemy.event.listen(engine, "after_cursor_execute", lambda *args: ran.append(args[2]))
        with pytest.raises(GuardViolationError), engine.begin() as connection:
            connection.execute(text("DELETE FROM behaviorlock_notes"))
        assert ran == []

    assert accesses(sink) == [
        "sql: SELECT id, title FROM behaviorlock_notes WHERE title = ? OR ?=?",
        "sql: SELECT id, title FROM behaviorlock_notes WHERE title = ? "
        "UNION SELECT stars, title FROM behaviorlock_notes --'",
        "sql: DELETE FROM behaviorlock_notes",
    ]


def record_limits(folder: Path) -> None:
    lock, _ = make(folder, LEARN)
    engine = lock.guard_engine(new_engine())
    with lock, lock.scope(KEY), engine.begin() as connection:
        assert len(connection.execute(text(QUERY), {"stars": 2}).all()) == 3
        connection.execute(text("UPDATE behaviorlock_notes SET stars = 5 WHERE id <= :id"), {"id": 3})


def test_learn_records_the_rows_and_the_affected_rows(tmp_path: Path) -> None:
    record_limits(tmp_path)

    assert read_file(tmp_path / "behavior.lock.json")[KEY] == [
        "affected: up to 10 from UPDATE behaviorlock_notes SET stars = ? WHERE id <= ?",
        f"rows: up to 10 from {LIST}",
        f"sql: {LIST}",
        "sql: UPDATE behaviorlock_notes SET stars = ? WHERE id <= ?",
    ]


@pytest.mark.parametrize("read", ["all", "iterate", "fetchmany", "fetchone", "scalars", "mappings", "partitions"])
def test_read_over_the_limit_stops_before_the_app_gets_the_rows(tmp_path: Path, read: str) -> None:
    record_limits(tmp_path)
    lock, sink = make(tmp_path, ENFORCE)
    engine = lock.guard_engine(new_engine())
    with engine.begin() as connection:
        connection.execute(
            text("INSERT INTO behaviorlock_notes (title, stars) SELECT title, 9 FROM behaviorlock_notes")
        )
        connection.execute(
            text("INSERT INTO behaviorlock_notes (title, stars) SELECT title, 9 FROM behaviorlock_notes")
        )

    got: list[Any] = []
    with lock, lock.scope(KEY), engine.connect() as connection, pytest.raises(GuardViolationError):
        result = connection.execute(text(QUERY), {"stars": 9})
        if read == "all":
            got.extend(result.all())
        elif read == "iterate":
            for row in result:
                got.append(row)
        elif read == "fetchmany":
            while rows := result.fetchmany(4):
                got.extend(rows)
        elif read == "fetchone":
            while (row := result.fetchone()) is not None:
                got.append(row)
        elif read == "scalars":
            got.extend(result.scalars().all())
        elif read == "mappings":
            got.extend(result.mappings().all())
        else:
            for part in result.partitions(3):
                got.extend(part)

    # The table has 24 rows for the query, and the limit is 10 rows.
    assert len(got) <= 10
    assert accesses(sink) == [f"rows: up to 100 from {LIST}"]


def test_read_at_the_limit_passes(tmp_path: Path) -> None:
    record_limits(tmp_path)
    lock, sink = make(tmp_path, ENFORCE)
    engine = lock.guard_engine(new_engine())
    with lock, lock.scope(KEY), engine.connect() as connection:
        assert len(connection.execute(text(QUERY), {"stars": 0}).all()) == 8
        assert connection.execute(text(QUERY), {"stars": 0}).first() is not None
        connection.execute(text(QUERY), {"stars": 0}).close()

    assert accesses(sink) == []


def test_audit_reports_the_number_of_rows_once(tmp_path: Path) -> None:
    record_limits(tmp_path)
    lock, sink = make(tmp_path, AUDIT)
    engine = lock.guard_engine(new_engine())
    with engine.begin() as connection:
        connection.execute(
            text("INSERT INTO behaviorlock_notes (title, stars) SELECT title, 9 FROM behaviorlock_notes")
        )
        connection.execute(
            text("INSERT INTO behaviorlock_notes (title, stars) SELECT title, 9 FROM behaviorlock_notes")
        )

    with lock, lock.scope(KEY), engine.connect() as connection:
        rows = [row for part in connection.execute(text(QUERY), {"stars": 9}).partitions(5) for row in part]

    assert len(rows) == 24
    assert accesses(sink) == [f"rows: up to 100 from {LIST}"]
    assert not sink.items[0].blocked


def test_change_of_more_rows_than_the_limit_is_blocked_after_the_command(tmp_path: Path) -> None:
    record_limits(tmp_path)
    lock, sink = make(tmp_path, ENFORCE)
    engine = lock.guard_engine(new_engine())
    with engine.begin() as connection:
        connection.execute(
            text("INSERT INTO behaviorlock_notes (title, stars) SELECT title, 9 FROM behaviorlock_notes")
        )

    update = text("UPDATE behaviorlock_notes SET stars = 5 WHERE id <= :id")
    with lock, lock.scope(KEY):
        with engine.begin() as connection:
            connection.execute(update, {"id": 10})
        # The database tells the number only after the command. The exception then stops the commit.
        with pytest.raises(GuardViolationError), engine.begin() as connection:
            connection.execute(update, {"id": 16})

    assert accesses(sink) == ["affected: up to 100 from UPDATE behaviorlock_notes SET stars = ? WHERE id <= ?"]
    with engine.connect() as connection:
        assert connection.execute(text("SELECT COUNT(*) FROM behaviorlock_notes WHERE stars = 5")).scalar() == 10


def test_limits_are_not_blocked_without_enforce_limits_and_not_seen_without_check_limits(tmp_path: Path) -> None:
    record_limits(tmp_path)
    for options, expected in (({"enforce_limits": False}, [False]), ({"check_limits": False}, [])):
        lock, sink = make(tmp_path, ENFORCE, **options)
        engine = lock.guard_engine(new_engine())
        with engine.begin() as connection:
            connection.execute(
                text("INSERT INTO behaviorlock_notes (title, stars) SELECT title, 9 FROM behaviorlock_notes")
            )
        with lock, lock.scope(KEY), engine.begin() as connection:
            connection.execute(text("UPDATE behaviorlock_notes SET stars = 5 WHERE id <= :id"), {"id": 100})
            with pytest.raises(GuardViolationError):
                connection.execute(text("SELECT 1"))

        assert [violation.blocked for violation in sink.items[:-1]] == expected


def test_a_command_outside_a_request_is_not_checked(tmp_path: Path) -> None:
    record_limits(tmp_path)
    lock, sink = make(tmp_path, ENFORCE)
    engine = lock.guard_engine(new_engine())
    with lock, engine.connect() as connection:
        connection.execute(text("SELECT 42")).all()

    assert accesses(sink) == []


def test_off_mode_checks_nothing(tmp_path: Path) -> None:
    lock, sink = make(tmp_path, OFF)
    engine = lock.guard_engine(new_engine())
    with lock, lock.scope(KEY), engine.connect() as connection:
        connection.execute(text("SELECT 42")).all()

    assert accesses(sink) == []


def test_an_engine_is_guarded_once_for_each_guard(tmp_path: Path) -> None:
    lock, sink = make(tmp_path, AUDIT)
    other, other_sink = make(tmp_path, AUDIT)
    engine = new_engine()
    assert guard_engine(lock, engine) is engine
    lock.guard_engine(engine)
    other.guard_engine(engine)

    with lock, other, engine.connect() as connection:
        with lock.scope(KEY):
            connection.execute(text("SELECT 42")).all()
        with other.scope("GET /other"):
            connection.execute(text("SELECT 43")).all()

    assert accesses(sink) == ["sql: SELECT ?"]
    assert [violation.endpoint for violation in other_sink.items] == ["GET /other"]


def test_text_without_parameters_keeps_a_percent_sign(tmp_path: Path) -> None:
    lock, sink = make(tmp_path, AUDIT)
    engine = lock.guard_engine(new_engine())
    with lock, lock.scope(KEY), engine.connect() as connection:
        assert connection.exec_driver_sql("SELECT 7 % 4").scalar() == 3
        assert connection.exec_driver_sql("SELECT 7 % ?", (4,)).scalar() == 3

    assert accesses(sink) == ["sql: SELECT ? % ?"] * 2


def test_async_engine_is_guarded(tmp_path: Path) -> None:
    async def run(lock: BehaviorLock, value: str) -> list[Any]:
        engine = create_async_engine("sqlite+aiosqlite://", poolclass=StaticPool)
        lock.guard_engine(engine)
        async with engine.begin() as connection:
            await connection.run_sync(scenario.Base.metadata.create_all)
            await connection.execute(
                text("INSERT INTO behaviorlock_notes (title, stars) VALUES ('note 1', 1), ('note 2', 2)")
            )
        try:
            with lock.scope(KEY):
                async with engine.connect() as connection:
                    query = f"SELECT id, title FROM behaviorlock_notes WHERE title = '{value}'"
                    streamed = await connection.stream(text(query))
                    return [row async for row in streamed]
        finally:
            await engine.dispose()

    lock, _ = make(tmp_path, LEARN)
    with lock:
        assert len(asyncio.run(run(lock, "note 1"))) == 1

    lock, sink = make(tmp_path, ENFORCE)
    with lock:
        assert len(asyncio.run(run(lock, "note 2"))) == 1
        with pytest.raises(GuardViolationError):
            asyncio.run(run(lock, "x' OR '1'='1"))

    assert accesses(sink) == ["sql: SELECT id, title FROM behaviorlock_notes WHERE title = ? OR ?=?"]
