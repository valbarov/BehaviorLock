"""Spikes 1 and 2: can SQLAlchemy events carry the guard?

Questions:
1. Is a context variable of the request visible inside `before_cursor_execute`,
   for sync engines, async engines and a sync engine in a worker thread?
2. Does an exception in `before_cursor_execute` stop the command, keep its type,
   and leave the connection usable?
3. Does `after_cursor_execute` give the number of changed rows?
4. What text does the guard see for a list and for a multi-row insert?
5. Can a cursor proxy count the rows that the app reads?

PostgreSQL tests need the test server of docs/development.md on port 35432.

Findings with SQLAlchemy 2.1, psycopg 3.3, asyncpg 0.32 and aiosqlite (2026-12-15):
1. Yes, for all of them. Two async requests at the same time each see their own value.
   Known gap: `loop.run_in_executor` does not copy the context, so the guard sees no request.
2. Yes. The app gets the exception of the guard, not a wrapper, and the same connection and
   transaction go on.
3. Yes, `cursor.rowcount`. It is -1 for a command without a count. A SELECT gives -1 with
   SQLite and the number of rows with psycopg, so the guard must not take it for a write.
4. Each driver has its own parameter style: `?`, `%(name)s` and `$1`. PostgreSQL parameters
   come with a cast, `$1::INTEGER`. The rule that reduces a list of parameters must take a
   parameter with a cast, or each length of an IN list is a new shape.
5. Yes, with a proxy in the place of `context.cursor`, set in `after_cursor_execute`. It
   counts while the app reads. A proxy of the whole connection from `do_connect` fails: the
   PostgreSQL dialects need the connection type of the driver.
"""

import asyncio
import contextvars
import selectors
import socket
import sys

import anyio
import pytest
from sqlalchemy import bindparam, create_engine, event, insert, text
from sqlalchemy import Column, Integer, MetaData, String, Table
from sqlalchemy.ext.asyncio import create_async_engine

endpoint = contextvars.ContextVar("endpoint", default=None)
block = contextvars.ContextVar("block", default=False)

PG = "postgres:test@127.0.0.1:35432/guard"


def _postgres_is_up() -> bool:
    try:
        socket.create_connection(("127.0.0.1", 35432), timeout=1).close()
        return True
    except OSError:
        return False


needs_postgres = pytest.mark.skipif(not _postgres_is_up(), reason="no PostgreSQL on 35432")


class GuardViolation(Exception):
    pass


def run(coroutine):
    """psycopg in async mode cannot use the default event loop of Windows."""
    if sys.platform == "win32":
        return asyncio.run(
            coroutine, loop_factory=lambda: asyncio.SelectorEventLoop(selectors.SelectSelector()))
    return asyncio.run(coroutine)


def guard(engine):
    """Attach the listeners. Returns the list of what they saw."""
    seen = []
    sync_engine = getattr(engine, "sync_engine", engine)

    @event.listens_for(sync_engine, "before_cursor_execute")
    def before(conn, cursor, statement, parameters, context, executemany):
        seen.append(("before", endpoint.get(), statement, parameters, executemany))
        if block.get():
            raise GuardViolation(statement)

    @event.listens_for(sync_engine, "after_cursor_execute")
    def after(conn, cursor, statement, parameters, context, executemany):
        seen.append(("after", endpoint.get(), statement, cursor.rowcount))

    return seen


SYNC_URLS = [
    pytest.param("sqlite://", id="sqlite"),
    pytest.param(f"postgresql+psycopg://{PG}", id="psycopg", marks=needs_postgres),
]
ASYNC_URLS = [
    pytest.param("sqlite+aiosqlite://", id="aiosqlite"),
    pytest.param(f"postgresql+asyncpg://{PG}", id="asyncpg", marks=needs_postgres),
    pytest.param(f"postgresql+psycopg://{PG}", id="psycopg-async", marks=needs_postgres),
]


# ---------- 1. context ----------

@pytest.mark.parametrize("url", SYNC_URLS)
def test_context_is_visible_in_a_sync_engine(url):
    engine = create_engine(url)
    seen = guard(engine)
    endpoint.set("GET /sync")
    with engine.connect() as conn:
        conn.execute(text("SELECT 1"))
    assert seen[0][1] == "GET /sync"


@pytest.mark.parametrize("url", ASYNC_URLS)
def test_context_is_visible_in_an_async_engine(url):
    async def main():
        engine = create_async_engine(url)
        seen = guard(engine)

        async def request(name):
            endpoint.set(name)
            async with engine.connect() as conn:
                await asyncio.sleep(0.01)
                await conn.execute(text("SELECT 1"))

        # Two requests at the same time: each must see its own value.
        await asyncio.gather(request("GET /a"), request("GET /b"))
        await engine.dispose()
        return seen

    seen = run(main())
    names = sorted(entry[1] for entry in seen if entry[0] == "before")
    assert names == ["GET /a", "GET /b"]


def test_context_is_visible_in_a_worker_thread_of_anyio():
    """FastAPI runs a `def` endpoint in a worker thread of anyio."""
    engine = create_engine("sqlite://")
    seen = guard(engine)

    def work():
        with engine.connect() as conn:
            conn.execute(text("SELECT 1"))

    async def main():
        endpoint.set("GET /thread")
        await anyio.to_thread.run_sync(work)

    anyio.run(main)
    assert seen[0][1] == "GET /thread"


def test_context_is_lost_in_run_in_executor():
    """A known gap: `loop.run_in_executor` does not copy the context."""
    engine = create_engine("sqlite://")
    seen = guard(engine)

    def work():
        with engine.connect() as conn:
            conn.execute(text("SELECT 1"))

    async def main():
        endpoint.set("GET /executor")
        await asyncio.get_running_loop().run_in_executor(None, work)

    run(main())
    assert seen[0][1] is None


# ---------- 2. block ----------

@pytest.mark.parametrize("url", SYNC_URLS)
def test_an_exception_stops_the_command_and_the_connection_still_works(url):
    engine = create_engine(url)
    guard(engine)
    with engine.connect() as conn:
        conn.execute(text("DROP TABLE IF EXISTS guarded_spike"))
        conn.execute(text("CREATE TABLE guarded_spike (id INTEGER)"))
        conn.execute(text("INSERT INTO guarded_spike VALUES (1)"))
        conn.commit()

        token = block.set(True)
        with pytest.raises(GuardViolation):  # The type is kept: no wrapper of SQLAlchemy.
            conn.execute(text("DELETE FROM guarded_spike"))
        block.reset(token)

        # Same connection, same transaction: still usable, and the row is there.
        assert conn.execute(text("SELECT COUNT(*) FROM guarded_spike")).scalar() == 1
        conn.execute(text("DROP TABLE guarded_spike"))
        conn.commit()


@pytest.mark.parametrize("url", ASYNC_URLS)
def test_an_exception_stops_the_command_in_an_async_engine(url):
    async def main():
        engine = create_async_engine(url)
        guard(engine)
        async with engine.connect() as conn:
            await conn.execute(text("DROP TABLE IF EXISTS guarded_spike_async"))
            await conn.execute(text("CREATE TABLE guarded_spike_async (id INTEGER)"))
            await conn.execute(text("INSERT INTO guarded_spike_async VALUES (1)"))
            await conn.commit()

            token = block.set(True)
            with pytest.raises(GuardViolation):
                await conn.execute(text("DELETE FROM guarded_spike_async"))
            block.reset(token)

            count = (await conn.execute(text("SELECT COUNT(*) FROM guarded_spike_async"))).scalar()
            await conn.execute(text("DROP TABLE guarded_spike_async"))
            await conn.commit()
        await engine.dispose()
        return count

    assert run(main()) == 1


# ---------- 3. changed rows ----------

@pytest.mark.parametrize("url", SYNC_URLS)
def test_after_cursor_execute_gives_the_changed_rows(url):
    engine = create_engine(url)
    seen = guard(engine)
    with engine.connect() as conn:
        conn.execute(text("DROP TABLE IF EXISTS guarded_rows"))
        conn.execute(text("CREATE TABLE guarded_rows (id INTEGER)"))
        conn.execute(text("INSERT INTO guarded_rows VALUES (1), (2), (3)"))
        conn.execute(text("UPDATE guarded_rows SET id = id + 10 WHERE id > 1"))
        conn.execute(text("SELECT * FROM guarded_rows")).all()
        conn.execute(text("DROP TABLE guarded_rows"))
        conn.commit()

    counts = {entry[2].split()[0]: entry[3] for entry in seen if entry[0] == "after"}
    print("\nrowcount per statement:", counts)
    assert counts["INSERT"] == 3
    assert counts["UPDATE"] == 2


# ---------- 4. the text that the guard sees ----------

@pytest.mark.parametrize("url", SYNC_URLS + [
    pytest.param("sqlite+aiosqlite://", id="aiosqlite"),
    pytest.param(f"postgresql+asyncpg://{PG}", id="asyncpg", marks=needs_postgres),
])
def test_show_the_statement_text(url):
    """No assert on the text: the print shows the parameter style of each driver."""
    table = Table(
        "guarded_text", MetaData(),
        Column("id", Integer, primary_key=True), Column("name", String(50)))

    def work(conn):
        conn.execute(text("DROP TABLE IF EXISTS guarded_text"))
        table.create(conn)
        conn.execute(insert(table), [{"name": "a"}, {"name": "b"}, {"name": "c"}])
        conn.execute(insert(table).returning(table.c.id), [{"name": "d"}, {"name": "e"}])
        conn.execute(table.select().where(table.c.id.in_([1, 2, 3])))
        conn.execute(
            text("SELECT * FROM guarded_text WHERE id IN :ids").bindparams(bindparam("ids", expanding=True)),
            {"ids": [1, 2]})
        conn.execute(text("SELECT * FROM guarded_text WHERE name = :name"), {"name": "a"})
        table.drop(conn)
        conn.commit()

    if "+aiosqlite" in url or "+asyncpg" in url:
        async def main():
            engine = create_async_engine(url)
            seen = guard(engine)
            async with engine.connect() as conn:
                await conn.run_sync(work)
            await engine.dispose()
            return engine, seen
        engine, seen = run(main())
    else:
        engine = create_engine(url)
        seen = guard(engine)
        with engine.connect() as conn:
            work(conn)

    print(f"\n--- {engine.dialect.name}+{engine.dialect.driver}, paramstyle {engine.dialect.paramstyle}")
    for entry in seen:
        if entry[0] == "before" and "guarded_text" in entry[2] and not entry[2].startswith(("DROP", "\nCREATE", "\nDROP")):
            print(f"  executemany={entry[4]!s:5} {' '.join(entry[2].split())}")
            print(f"        parameters: {entry[3]!r}")


# ---------- 5. rows that the app reads ----------

class CursorProxy:
    def __init__(self, cursor, counter):
        self._cursor = cursor
        self._counter = counter

    def __getattr__(self, name):
        return getattr(self._cursor, name)

    def fetchone(self):
        row = self._cursor.fetchone()
        self._counter.append(1)
        return row

    def fetchmany(self, *args, **kwargs):
        rows = self._cursor.fetchmany(*args, **kwargs)
        self._counter.append(len(rows))
        return rows

    def fetchall(self):
        rows = self._cursor.fetchall()
        self._counter.append(len(rows))
        return rows

    def __iter__(self):
        for row in self._cursor:
            self._counter.append(1)
            yield row


def count_rows(engine):
    """Put a proxy in the place of the cursor of the execution context.

    The result object of SQLAlchemy reads its rows from `context.cursor`, so it then reads
    them through the proxy. A proxy of the whole connection from `do_connect` does not work:
    the PostgreSQL dialects need the connection type of the driver, and they fail at connect.
    """
    counter = []
    sync_engine = getattr(engine, "sync_engine", engine)

    @event.listens_for(sync_engine, "after_cursor_execute")
    def after(conn, cursor, statement, parameters, context, executemany):
        context.cursor = CursorProxy(cursor, counter)

    return counter


@pytest.mark.parametrize("url", SYNC_URLS)
def test_a_cursor_proxy_counts_the_rows_of_a_sync_engine(url):
    engine = create_engine(url)
    counter = count_rows(engine)
    with engine.connect() as conn:
        rows = conn.execute(text("SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3")).all()
    assert len(rows) == 3
    print("\nfetch calls:", counter)
    assert sum(counter) >= 3


@pytest.mark.parametrize("url", ASYNC_URLS)
def test_a_cursor_proxy_counts_the_rows_of_an_async_engine(url):
    async def main():
        engine = create_async_engine(url)
        counter = count_rows(engine)
        async with engine.connect() as conn:
            rows = (await conn.execute(text("SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3"))).all()
        await engine.dispose()
        return rows, counter

    rows, counter = run(main())
    assert len(rows) == 3
    print("\nfetch calls:", counter)
    assert sum(counter) >= 3


@pytest.mark.parametrize("url", SYNC_URLS)
def test_a_cursor_proxy_sees_a_partial_read(url):
    """The app reads 2 of 3 rows: the proxy must count while the app reads, not at the end."""
    engine = create_engine(url)
    counter = count_rows(engine)
    with engine.connect() as conn:
        result = conn.execute(text("SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3"))
        result.fetchone()
        result.fetchone()
        seen_after_two = sum(counter)
        result.close()
    print("\nfetch calls after two rows:", counter)
    assert seen_after_two == 2
