"""
The SQLAlchemy hook on real servers, with each driver. The tests run when these variables name a server:

    BEHAVIORLOCK_TEST_POSTGRES=postgres:test@127.0.0.1:35432/guard
    BEHAVIORLOCK_TEST_MYSQL=root:test@127.0.0.1:33306/guard

docs/development.md of the repository shows how to start the servers.
"""

from __future__ import annotations

import asyncio
import importlib.util
import os
import sys
from pathlib import Path
from typing import Any

import pytest
from sqlalchemy import create_engine, text
from sqlalchemy.ext.asyncio import create_async_engine

import scenario
from behaviorlock import BehaviorLock, GuardMode, GuardViolationError
from behaviorlock._commands import SqlCommandGuard
from shop import CollectingSink

POSTGRES = os.environ.get("BEHAVIORLOCK_TEST_POSTGRES")
MYSQL = os.environ.get("BEHAVIORLOCK_TEST_MYSQL")
KEY = "GET /notes"

# The driver name of SQLAlchemy, the module that must be there, and whether the driver is async.
DRIVERS = [
    ("postgresql+psycopg", "psycopg", False),
    ("postgresql+psycopg2", "psycopg2", False),
    ("postgresql+pg8000", "pg8000", False),
    ("postgresql+asyncpg", "asyncpg", True),
    ("postgresql+psycopg_async", "psycopg", True),
    ("mysql+pymysql", "pymysql", False),
    ("mysql+mysqlconnector", "mysql.connector", False),
    ("mysql+mysqldb", "MySQLdb", False),
    ("mysql+aiomysql", "aiomysql", True),
    ("mysql+asyncmy", "asyncmy", True),
]


def run_async(work: Any) -> Any:
    """Like `asyncio.run`. On Windows the async psycopg needs a selector event loop."""
    if sys.platform != "win32":
        return asyncio.run(work)

    loop = asyncio.SelectorEventLoop()
    try:
        return loop.run_until_complete(work)
    finally:
        loop.close()


def url_of(driver: str) -> str | None:
    server = POSTGRES if driver.startswith("postgresql") else MYSQL
    return None if server is None else f"{driver}://{server}"


def installed(module: str) -> bool:
    try:
        return importlib.util.find_spec(module) is not None
    except ModuleNotFoundError:
        return False


def drivers(want_async: bool | None = None) -> list[Any]:
    return [
        pytest.param(
            driver,
            id=driver,
            marks=pytest.mark.skipif(
                url_of(driver) is None or not installed(module), reason="no server or no driver for this test"
            ),
        )
        for driver, module, is_async in DRIVERS
        if want_async is None or is_async == want_async
    ]


def make(folder: Path, mode: GuardMode, **options: Any) -> tuple[BehaviorLock, CollectingSink]:
    sink = CollectingSink()
    return BehaviorLock(mode=mode, base_path=folder, sinks=[sink], check_http_clients=False, **options), sink


def accesses(sink: CollectingSink) -> list[str]:
    return [str(violation.access) for violation in sink.items]


@pytest.mark.parametrize("driver", drivers(want_async=False))
def test_work_of_another_size_has_the_same_shapes(tmp_path: Path, driver: str) -> None:
    url = url_of(driver)
    assert url is not None

    lock, _ = make(tmp_path, GuardMode.LEARN)
    engine = lock.guard_engine(create_engine(url))
    scenario.create(engine)
    with lock, lock.scope(KEY):
        scenario.work(engine, 2)
        assert len(scenario.inject(engine, "note 1")) == 1
    engine.dispose()

    lock, sink = make(tmp_path, GuardMode.ENFORCE, check_limits=False)
    engine = lock.guard_engine(create_engine(url))
    try:
        with lock, lock.scope(KEY):
            for size in (1, 2, 3, 7):
                scenario.work(engine, size)
            assert accesses(sink) == []

            assert len(scenario.inject(engine, "note 2")) == 1
            for attack in (
                "x' OR '1'='1",
                "x' UNION SELECT stars, title FROM behaviorlock_notes -- ",
                "x'; DELETE FROM behaviorlock_notes; -- ",
            ):
                with pytest.raises(GuardViolationError):
                    scenario.inject(engine, attack)

        assert len(sink.items) >= 3 and all(violation.blocked for violation in sink.items)
        with engine.connect() as connection:
            assert connection.execute(text("SELECT COUNT(*) FROM behaviorlock_notes")).scalar() == 8
    finally:
        scenario.Base.metadata.drop_all(engine)
        engine.dispose()


@pytest.mark.parametrize("driver", drivers(want_async=False))
def test_limits_of_rows_and_changes(tmp_path: Path, driver: str) -> None:
    url = url_of(driver)
    assert url is not None
    query = text("SELECT id FROM behaviorlock_notes WHERE stars >= :stars")
    change = text("UPDATE behaviorlock_notes SET title = 'x' WHERE id <= :id")

    lock, _ = make(tmp_path, GuardMode.LEARN)
    engine = lock.guard_engine(create_engine(url))
    scenario.create(engine)
    with lock, lock.scope(KEY), engine.begin() as connection:
        assert len(connection.execute(query, {"stars": 2}).all()) == 3
        connection.execute(change, {"id": 1})
    engine.dispose()

    lock, sink = make(tmp_path, GuardMode.ENFORCE)
    engine = lock.guard_engine(create_engine(url))
    try:
        with lock, lock.scope(KEY):
            with engine.begin() as connection:
                assert len(connection.execute(query, {"stars": 2}).all()) == 3
                connection.execute(change, {"id": 1})
            assert accesses(sink) == []

            # The limits of the recording are 10 rows read and 1 row changed.
            got: list[Any] = []
            with engine.connect() as connection, pytest.raises(GuardViolationError):
                connection.execute(
                    text("INSERT INTO behaviorlock_notes (title, stars) SELECT title, 2 FROM behaviorlock_notes")
                )
            # Unchecked rows for the test: the scope around this command is turned off.
            with engine.begin() as connection, lock.scope("setup", GuardMode.OFF):
                connection.execute(
                    text("INSERT INTO behaviorlock_notes (title, stars) SELECT title, 2 FROM behaviorlock_notes")
                )
            with engine.connect() as connection, pytest.raises(GuardViolationError):
                got.extend(connection.execute(query, {"stars": 2}).all())
            assert got == []

            with pytest.raises(GuardViolationError), engine.begin() as connection:
                connection.execute(change, {"id": 5})
            with engine.connect() as connection, lock.scope("check", GuardMode.OFF):
                assert (
                    connection.execute(
                        text("SELECT COUNT(*) FROM behaviorlock_notes WHERE title = 'x' AND id <= 5")
                    ).scalar()
                    == 1
                )

        assert [access.split(" from ")[0] for access in accesses(sink)] == [
            "sql: INSERT INTO behaviorlock_notes (title, stars) SELECT title, ? FROM behaviorlock_notes",
            "rows: up to 100",
            "affected: up to 10",
        ]
    finally:
        scenario.Base.metadata.drop_all(engine)
        engine.dispose()


@pytest.mark.parametrize("driver", drivers(want_async=False))
def test_guard_knows_when_the_driver_reads_the_text_for_percent_signs(
    tmp_path: Path, driver: str, monkeypatch: pytest.MonkeyPatch
) -> None:
    """
    `%%` is one percent sign only when the driver reads the text, and `%s` is a parameter only then. The
    guard must decide as the driver does, or a shape would not be what the server runs. So each way to send
    a command is tried: the server gives 3 for `7 % 4` and an error for `7 %% 4`.
    """
    url = url_of(driver)
    assert url is not None
    seen: list[bool] = []
    check = SqlCommandGuard.check

    def spy(self: SqlCommandGuard, sql: str, rules: Any, *, has_parameters: bool, parameter_names: Any = ()) -> Any:
        if "7 %" in sql:
            seen.append(has_parameters)
        return check(self, sql, rules, has_parameters=has_parameters, parameter_names=parameter_names)

    monkeypatch.setattr(SqlCommandGuard, "check", spy)
    lock, _ = make(tmp_path, GuardMode.LEARN)
    engine = lock.guard_engine(create_engine(url))
    if engine.dialect.paramstyle not in ("pyformat", "format"):
        pytest.skip("the driver has no percent parameters")

    def reads(run: Any) -> bool:
        """True when the driver read the text: `%%` then is the operator `%`."""
        with engine.connect() as connection:
            try:
                return bool(run(connection, "SELECT 7 %% 4").scalar() == 3)
            except Exception:
                connection.rollback()
                assert run(connection, "SELECT 7 % 4").scalar() == 3
                return False

    ways = {
        "no parameters": lambda connection, sql: connection.exec_driver_sql(sql),
        "an empty tuple": lambda connection, sql: connection.exec_driver_sql(sql, ()),
        "an empty dict": lambda connection, sql: connection.exec_driver_sql(sql, {}),
        "the option no_parameters": lambda connection, sql: connection.execution_options(
            no_parameters=True
        ).exec_driver_sql(sql),
    }
    try:
        with lock, lock.scope(KEY):
            for name, run in ways.items():
                seen.clear()
                driver_reads = reads(run)
                # The first try is the command with `%%`. The guard saw it before the driver did.
                assert seen[0] == driver_reads, f"{driver}, {name}: the driver reads the text: {driver_reads}"
    finally:
        engine.dispose()


@pytest.mark.parametrize("driver", drivers(want_async=True))
def test_async_driver_is_guarded(tmp_path: Path, driver: str) -> None:
    url = url_of(driver)
    assert url is not None

    async def run(lock: BehaviorLock, size: int, attack: str | None) -> int:
        engine = lock.guard_engine(create_async_engine(url))
        try:
            async with engine.begin() as connection:
                await connection.run_sync(lambda sync: scenario.create(sync.engine))
            with lock.scope(KEY):
                async with engine.connect() as connection:
                    await connection.run_sync(lambda sync: scenario.work(sync.engine, size))
                    value = attack or "note 1"
                    rows = await connection.execute(
                        text(f"SELECT id, title FROM behaviorlock_notes WHERE title = '{value}'")
                    )
                    return len(rows.all())
        finally:
            async with engine.begin() as connection:
                await connection.run_sync(scenario.Base.metadata.drop_all)
            await engine.dispose()

    lock, _ = make(tmp_path, GuardMode.LEARN)
    with lock:
        assert run_async(run(lock, 2, None)) == 1

    lock, sink = make(tmp_path, GuardMode.ENFORCE, check_limits=False)
    with lock:
        assert run_async(run(lock, 5, None)) == 1
        assert accesses(sink) == []
        with pytest.raises(GuardViolationError):
            run_async(run(lock, 3, "x' OR '1'='1"))

    assert accesses(sink) == ["sql: SELECT id, title FROM behaviorlock_notes WHERE title = ? OR ?=?"]
