"""The outbound calls of httpx, httpx2, requests, urllib3 and aiohttp, against real servers on this machine."""

from __future__ import annotations

import asyncio
import threading
from collections.abc import Iterator
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any
from urllib.parse import unquote

import aiohttp
import httpx
import pytest
import requests
import urllib3

from behaviorlock import BehaviorLock, GuardMode, GuardViolationError
from behaviorlock.http import authority
from shop import CollectingSink, read_file, write_profile

try:
    import httpx2
except ImportError:
    httpx2 = None

LEARN, AUDIT, ENFORCE = GuardMode.LEARN, GuardMode.AUDIT, GuardMode.ENFORCE
KEY = "GET /report"


class Server:
    """A small HTTP server. `/redirect?to=<url>` answers 302, every other path answers 200."""

    def __init__(self) -> None:
        hits = self.hits = []  # type: list[str]

        class Handler(BaseHTTPRequestHandler):
            def do_GET(self) -> None:
                hits.append(self.path)
                if self.path.startswith("/redirect?to="):
                    self.send_response(302)
                    # Some clients send the address in the query with percent escapes.
                    self.send_header("Location", unquote(self.path.split("=", 1)[1]))
                    self.send_header("Content-Length", "0")
                    self.end_headers()
                    return
                self.send_response(200)
                self.send_header("Content-Length", "2")
                self.end_headers()
                self.wfile.write(b"ok")

            do_POST = do_GET

            def log_message(self, *args: Any) -> None:
                pass

        self._server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.port = self._server.server_address[1]
        self.url = f"http://127.0.0.1:{self.port}"
        self.authority = f"http://127.0.0.1:{self.port}"
        threading.Thread(target=self._server.serve_forever, args=(0.01,), daemon=True).start()

    def close(self) -> None:
        self._server.shutdown()
        self._server.server_close()


@pytest.fixture
def legal() -> Iterator[Server]:
    server = Server()
    yield server
    server.close()


@pytest.fixture
def other() -> Iterator[Server]:
    server = Server()
    yield server
    server.close()


def get_httpx(url: str) -> int:
    with httpx.Client(follow_redirects=True) as client:
        return client.get(url).status_code


def get_httpx_async(url: str) -> int:
    async def run() -> int:
        async with httpx.AsyncClient(follow_redirects=True) as client:
            return (await client.get(url)).status_code

    return asyncio.run(run())


def get_httpx2(url: str) -> int:
    with httpx2.Client(follow_redirects=True) as client:
        return int(client.get(url).status_code)


def get_httpx2_async(url: str) -> int:
    async def run() -> int:
        async with httpx2.AsyncClient(follow_redirects=True) as client:
            return int((await client.get(url)).status_code)

    return asyncio.run(run())


def get_requests(url: str) -> int:
    with requests.Session() as session:
        return session.get(url, timeout=10).status_code


def get_urllib3(url: str) -> int:
    with urllib3.PoolManager() as pool:
        return int(pool.request("GET", url).status)


def get_aiohttp(url: str) -> int:
    async def run() -> int:
        async with aiohttp.ClientSession() as session, session.get(url) as response:
            return response.status

    return asyncio.run(run())


CLIENTS = {
    "httpx": get_httpx,
    "httpx async": get_httpx_async,
    "requests": get_requests,
    "urllib3": get_urllib3,
    "aiohttp": get_aiohttp,
}
# httpx2 needs a new httpx. The tests with the oldest packages run without it.
if httpx2 is not None:
    CLIENTS.update({"httpx2": get_httpx2, "httpx2 async": get_httpx2_async})


def make(folder: Path, mode: GuardMode, **options: Any) -> tuple[BehaviorLock, CollectingSink]:
    sink = CollectingSink()
    return BehaviorLock(mode=mode, base_path=folder, sinks=[sink], **options), sink


def accesses(sink: CollectingSink) -> list[str]:
    return [str(violation.access) for violation in sink.items]


@pytest.mark.parametrize(
    ("scheme", "host", "port", "expected"),
    [
        ("https", "api.example.com", None, "https://api.example.com"),
        ("HTTPS", "API.Example.COM", 443, "https://api.example.com"),
        ("https", "api.example.com", 8443, "https://api.example.com:8443"),
        ("http", "api.example.com", 80, "http://api.example.com"),
        ("http", "api.example.com", 443, "http://api.example.com:443"),
        ("https", "api.example.com", 80, "https://api.example.com:80"),
        ("http", "::1", 8080, "http://[::1]:8080"),
        ("http", "[::1]", None, "http://[::1]"),
        ("http", "169.254.169.254", None, "http://169.254.169.254"),
        ("https", "xn--bcher-kva.example", None, "https://xn--bcher-kva.example"),
    ],
)
def test_authority_is_the_scheme_the_host_and_a_port_that_is_not_the_default(
    scheme: str, host: str, port: int | None, expected: str
) -> None:
    assert authority(scheme, host, port) == expected


@pytest.mark.parametrize("name", CLIENTS)
def test_learn_records_the_call_and_enforce_allows_it(tmp_path: Path, legal: Server, name: str) -> None:
    lock, _ = make(tmp_path, LEARN)
    with lock, lock.scope(KEY):
        assert CLIENTS[name](legal.url + "/a?x=1") == 200

    assert read_file(tmp_path / "behavior.lock.json")[KEY] == [f"http: GET {legal.authority}"]

    lock, sink = make(tmp_path, ENFORCE)
    with lock, lock.scope(KEY):
        assert CLIENTS[name](legal.url + "/another/path") == 200
    assert accesses(sink) == []


@pytest.mark.parametrize("name", CLIENTS)
def test_call_to_another_server_is_blocked_before_it_is_sent(
    tmp_path: Path, legal: Server, other: Server, name: str
) -> None:
    write_profile(tmp_path, {KEY: [f"http: GET {legal.authority}"]})
    lock, sink = make(tmp_path, ENFORCE)

    with lock, lock.scope(KEY), pytest.raises(GuardViolationError):
        CLIENTS[name](other.url + "/secret")

    assert other.hits == []
    assert accesses(sink) == [f"http: GET {other.authority}"]


@pytest.mark.parametrize("name", CLIENTS)
def test_redirect_to_another_server_is_blocked_at_the_hop(
    tmp_path: Path, legal: Server, other: Server, name: str
) -> None:
    write_profile(tmp_path, {KEY: [f"http: GET {legal.authority}"]})
    lock, sink = make(tmp_path, ENFORCE)

    with lock, lock.scope(KEY), pytest.raises(GuardViolationError):
        CLIENTS[name](f"{legal.url}/redirect?to={other.url}/secret")

    assert len(legal.hits) == 1
    assert other.hits == []
    assert accesses(sink) == [f"http: GET {other.authority}"]


@pytest.mark.parametrize("name", CLIENTS)
def test_audit_reports_the_call_and_sends_it(tmp_path: Path, legal: Server, other: Server, name: str) -> None:
    write_profile(tmp_path, {KEY: [f"http: GET {legal.authority}"]})
    lock, sink = make(tmp_path, AUDIT)

    with lock, lock.scope(KEY):
        assert CLIENTS[name](other.url + "/x") == 200

    assert other.hits == ["/x"]
    assert accesses(sink) == [f"http: GET {other.authority}"]


def test_the_method_is_part_of_the_entry(tmp_path: Path, legal: Server) -> None:
    write_profile(tmp_path, {KEY: [f"http: GET {legal.authority}"]})
    lock, sink = make(tmp_path, ENFORCE)

    with lock, lock.scope(KEY), httpx.Client() as client:
        assert client.get(legal.url).status_code == 200
        with pytest.raises(GuardViolationError):
            client.post(legal.url, json={})

    assert accesses(sink) == [f"http: POST {legal.authority}"]


def test_a_client_that_was_created_before_the_guard_is_checked(tmp_path: Path, legal: Server, other: Server) -> None:
    write_profile(tmp_path, {KEY: [f"http: GET {legal.authority}"]})
    with httpx.Client() as client, requests.Session() as session:
        lock, sink = make(tmp_path, ENFORCE)
        with lock, lock.scope(KEY):
            with pytest.raises(GuardViolationError):
                client.get(other.url)
            with pytest.raises(GuardViolationError):
                session.get(other.url, timeout=10)

        # The guard has stopped. Its checks are gone, and the clients work as before.
        with lock.guard.scope(KEY):
            assert client.get(other.url).status_code == 200

    assert len(sink.items) == 2


def test_call_outside_a_request_is_not_checked(tmp_path: Path, legal: Server, other: Server) -> None:
    write_profile(tmp_path, {KEY: [f"http: GET {legal.authority}"]})
    lock, sink = make(tmp_path, ENFORCE)

    with lock:
        assert get_httpx(other.url) == 200
    assert accesses(sink) == []


def test_calls_are_not_checked_without_the_option(tmp_path: Path, legal: Server, other: Server) -> None:
    write_profile(tmp_path, {KEY: [f"http: GET {legal.authority}"]})
    lock, sink = make(tmp_path, ENFORCE, check_http_clients=False)

    with lock, lock.scope(KEY):
        assert get_httpx(other.url) == 200
    assert accesses(sink) == []


def test_two_guards_each_check_their_own_requests(tmp_path: Path, legal: Server, other: Server) -> None:
    write_profile(tmp_path, {KEY: [f"http: GET {legal.authority}"]})
    first, first_sink = make(tmp_path, AUDIT)
    second, second_sink = make(tmp_path, AUDIT)

    with first, second:
        with first.scope(KEY):
            get_httpx(other.url)
        with second.scope("GET /second"):
            get_requests(legal.url)

    assert [violation.endpoint for violation in first_sink.items] == [KEY]
    assert [violation.endpoint for violation in second_sink.items] == ["GET /second"]


def test_a_transport_of_another_class_is_not_seen(tmp_path: Path, legal: Server) -> None:
    # A known limit: the check is in the transport class that sends over the network.
    write_profile(tmp_path, {KEY: [f"http: GET {legal.authority}"]})
    lock, sink = make(tmp_path, ENFORCE)
    transport = httpx.MockTransport(lambda request: httpx.Response(200))

    with lock, lock.scope(KEY), httpx.Client(transport=transport) as client:
        assert client.get("https://not-in-the-profile.example").status_code == 200
    assert accesses(sink) == []
