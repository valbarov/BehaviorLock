"""Spike 5: can a Python audit hook (`sys.addaudithook`, PEP 578) check what .NET cannot?

The .NET guard does not see raw sockets and process start. Python raises an audit event for
`socket.connect` and for `subprocess.Popen`, and a hook can stop the action with an exception.

Questions:
1. Does the hook see the request context, and does its exception stop the connect?
2. Does it see the connects of asyncio, with both event loops of Windows?
3. Does it see each HTTP request? (No: a pooled connection gives one connect for many requests.)
4. Does it see the connects of the database drivers?
5. Can it stop a process start?
6. What does the hook cost?

Run this file alone: a hook cannot be removed from the process.

Findings with Python 3.12 on Windows (2026-12-15):
1. Yes.
2. Only with the selector loop. The default loop of Windows (proactor) connects in C code and
   raises no event. uvloop was not tested here: it does not run on Windows.
3. No. So the hook cannot replace the patches of the HTTP clients.
4. asyncpg: yes, on the selector loop. psycopg: no, libpq connects in C code.
5. Yes.
6. About 0.2 microseconds per audit event with this hook, and about 30 events per request of
   the test client.

So the hook is a second net for new connections of Python code and for process start. It is
not a check per endpoint for pooled connections, and it does not see C code.
"""

import asyncio
import collections
import contextvars
import http.server
import selectors
import socket
import subprocess
import sys
import threading
import time

import pytest

endpoint = contextvars.ContextVar("endpoint", default=None)
blocked_ports = contextvars.ContextVar("blocked_ports", default=frozenset())
block_processes = contextvars.ContextVar("block_processes", default=False)

connects = []
processes = []
counts = collections.Counter()
counting = False


class GuardViolation(Exception):
    pass


def _time_audit_events(n=200_000):
    start = time.perf_counter()
    for _ in range(n):
        sys.audit("behaviorlock.spike")
    return (time.perf_counter() - start) / n * 1e9


NS_WITHOUT_HOOK = _time_audit_events()


def hook(event, args):
    if counting:
        counts[event] += 1
    if event == "socket.connect":
        address = args[1]
        connects.append((endpoint.get(), address))
        if isinstance(address, tuple) and address[1] in blocked_ports.get():
            raise GuardViolation(f"connect to {address}")
    elif event == "subprocess.Popen":
        processes.append((endpoint.get(), args[0]))
        if block_processes.get():
            raise GuardViolation(f"process {args[0]}")


sys.addaudithook(hook)
NS_WITH_HOOK = _time_audit_events()


class Handler(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    hits = 0

    def do_GET(self):
        Handler.hits += 1
        self.send_response(200)
        self.send_header("Content-Length", "2")
        self.end_headers()
        self.wfile.write(b"ok")

    def log_message(self, *args):
        pass


@pytest.fixture()
def server():
    httpd = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    threading.Thread(target=httpd.serve_forever, daemon=True).start()
    connects.clear()
    Handler.hits = 0
    yield httpd.server_address[1]
    httpd.shutdown()


def test_a_sync_connect_is_seen_with_its_context_and_can_be_stopped(server):
    endpoint.set("GET /export")
    socket.create_connection(("127.0.0.1", server)).close()
    assert connects == [("GET /export", ("127.0.0.1", server))]

    token = blocked_ports.set(frozenset({server}))
    with pytest.raises(GuardViolation):  # The type is kept.
        socket.create_connection(("127.0.0.1", server))
    blocked_ports.reset(token)


@pytest.mark.parametrize("loop_name", ["proactor", "selector"])
def test_a_connect_of_asyncio(loop_name, server):
    if sys.platform != "win32" and loop_name == "proactor":
        pytest.skip("Windows only")

    async def main():
        endpoint.set("GET /async-export")
        reader, writer = await asyncio.open_connection("127.0.0.1", server)
        writer.close()
        await writer.wait_closed()

    factory = asyncio.ProactorEventLoop if loop_name == "proactor" else (
        lambda: asyncio.SelectorEventLoop(selectors.SelectSelector()))
    asyncio.run(main(), loop_factory=factory)
    mine = [entry for entry in connects if entry[1] == ("127.0.0.1", server)]
    print(f"\n{loop_name}: {mine}")
    if loop_name == "selector":
        assert mine == [("GET /async-export", ("127.0.0.1", server))]
    else:
        # Finding: the default loop of Windows connects in C code and raises no event.
        assert mine == []


def test_a_pooled_connection_gives_one_connect_for_many_requests(server):
    """So the hook cannot check HTTP calls per endpoint: the second endpoint reuses the socket."""
    import httpx

    with httpx.Client() as client:
        endpoint.set("GET /first")
        client.get(f"http://127.0.0.1:{server}/")
        endpoint.set("GET /second")
        client.get(f"http://127.0.0.1:{server}/")

    mine = [entry for entry in connects if entry[1] == ("127.0.0.1", server)]
    assert Handler.hits == 2
    assert mine == [("GET /first", ("127.0.0.1", server))]


def _postgres_is_up():
    try:
        socket.create_connection(("127.0.0.1", 35432), timeout=1).close()
        return True
    except OSError:
        return False


@pytest.mark.skipif(not _postgres_is_up(), reason="no PostgreSQL on 35432")
def test_show_which_database_drivers_raise_a_connect_event():
    import asyncpg
    import psycopg

    connects.clear()
    psycopg.connect("host=127.0.0.1 port=35432 user=postgres password=test dbname=guard").close()
    from_psycopg = [entry for entry in connects if entry[1][1] == 35432]

    connects.clear()

    async def main():
        connection = await asyncpg.connect("postgresql://postgres:test@127.0.0.1:35432/guard")
        await connection.close()

    asyncio.run(main(), loop_factory=lambda: asyncio.SelectorEventLoop(selectors.SelectSelector()))
    from_asyncpg = [entry for entry in connects if entry[1][1] == 35432]

    print(f"\npsycopg (libpq, C code): {len(from_psycopg)} events, asyncpg on the selector loop: {len(from_asyncpg)} events")


def test_a_process_start_is_seen_and_can_be_stopped():
    endpoint.set("POST /convert")
    processes.clear()
    subprocess.run([sys.executable, "-c", "pass"], check=True)
    assert processes and processes[0][0] == "POST /convert"

    token = block_processes.set(True)
    with pytest.raises(GuardViolation):
        subprocess.run([sys.executable, "-c", "pass"])
    block_processes.reset(token)


def test_show_the_cost_of_the_hook():
    global counting
    from fastapi import FastAPI
    from fastapi.testclient import TestClient

    app = FastAPI()

    @app.get("/x")
    async def x():
        return {}

    client = TestClient(app)
    client.get("/x")  # Warm up: imports and first-use work.
    counts.clear()
    counting = True
    for _ in range(100):
        client.get("/x")
    counting = False

    print(f"\none audit event: {NS_WITHOUT_HOOK:.0f} ns without a hook, {NS_WITH_HOOK:.0f} ns with this hook")
    print("audit events per request of the test client:",
          {name: count / 100 for name, count in counts.most_common(8)})
