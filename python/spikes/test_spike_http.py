"""Spike 3: can the guard check each outbound HTTP call, also each redirect hop?

Two local servers. Server A answers `/go` with a redirect to server B. The port is part of
an `http:` entry, so the hop to B is a new entry. The guard allows A only.

Questions:
1. Does a patch of the transport class see each hop, for every client, also a client that
   a package makes by itself?
2. Is a blocked hop never sent, and does the exception keep its type?
3. Is the request context visible in the patch?
4. Which clients are not covered?

Clients: httpx, httpx2 (its successor, which Starlette now asks for), requests on urllib3,
and aiohttp.

Findings with httpx 0.29, httpx2 2.18, urllib3 2.8, requests 2.34 and aiohttp 3.14 (2026-12-15):
1. Yes for all four. The patch points are `HTTPTransport.handle_request` and
   `AsyncHTTPTransport.handle_async_request` (httpx and httpx2), `HTTPConnectionPool.urlopen`
   (urllib3, so also requests) and `BaseConnector.connect` (aiohttp).
2. Yes. Server B gets no request, and the app gets the exception of the guard.
3. Yes, sync and async.
4. A client with a transport of another class, for example `MockTransport` or `ASGITransport`.
   httpx2 is a package of its own, so it needs its own patch.
"""

import asyncio
import contextvars
import functools
import http.server
import threading

import aiohttp
import httpx
import httpx2
import pytest
import requests
import urllib3

endpoint = contextvars.ContextVar("endpoint", default=None)
allowed = contextvars.ContextVar("allowed", default=None)  # None: allow every call.
calls = []


class GuardViolation(Exception):
    pass


def check(method, scheme, host, port):
    entry = f"{method} {scheme}://{host}:{port}"
    calls.append((endpoint.get(), entry))
    ports = allowed.get()
    if ports is not None and port not in ports:
        raise GuardViolation(entry)


# ---------- the patches ----------

def patch_httpx(module):
    sync_send = module.HTTPTransport.handle_request
    async_send = module.AsyncHTTPTransport.handle_async_request

    @functools.wraps(sync_send)
    def handle_request(self, request):
        url = request.url
        check(request.method, url.scheme, url.host, url.port or (443 if url.scheme == "https" else 80))
        return sync_send(self, request)

    @functools.wraps(async_send)
    async def handle_async_request(self, request):
        url = request.url
        check(request.method, url.scheme, url.host, url.port or (443 if url.scheme == "https" else 80))
        return await async_send(self, request)

    module.HTTPTransport.handle_request = handle_request
    module.AsyncHTTPTransport.handle_async_request = handle_async_request


def patch_urllib3():
    pool_class = urllib3.connectionpool.HTTPConnectionPool
    urlopen = pool_class.urlopen

    @functools.wraps(urlopen)
    def guarded(self, method, url, *args, **kwargs):
        check(method, self.scheme, self.host, self.port or (443 if self.scheme == "https" else 80))
        return urlopen(self, method, url, *args, **kwargs)

    pool_class.urlopen = guarded


def patch_aiohttp():
    connect = aiohttp.BaseConnector.connect

    @functools.wraps(connect)
    async def guarded(self, req, traces, timeout):
        check(req.method, req.url.scheme, req.url.host, req.url.port)
        return await connect(self, req, traces, timeout)

    aiohttp.BaseConnector.connect = guarded


patch_httpx(httpx)
patch_httpx(httpx2)
patch_urllib3()
patch_aiohttp()


# ---------- the two servers ----------

class Server:
    def __init__(self, redirect_to=None):
        self.hits = []
        outer = self

        class Handler(http.server.BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def do_GET(self):
                outer.hits.append(self.path)
                if self.path == "/go" and redirect_to is not None:
                    self.send_response(302)
                    self.send_header("Location", f"http://127.0.0.1:{redirect_to.port}/target")
                    self.send_header("Content-Length", "0")
                    self.end_headers()
                    return
                self.send_response(200)
                self.send_header("Content-Length", "2")
                self.end_headers()
                self.wfile.write(b"ok")

            def log_message(self, *args):
                pass

        self.httpd = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.port = self.httpd.server_address[1]
        threading.Thread(target=self.httpd.serve_forever, daemon=True).start()


@pytest.fixture()
def servers():
    b = Server()
    a = Server(redirect_to=b)
    calls.clear()
    endpoint.set("GET /checkout")
    yield a, b
    allowed.set(None)
    a.httpd.shutdown()
    b.httpd.shutdown()


def entries():
    return [entry for _, entry in calls]


# ---------- httpx and httpx2 ----------

@pytest.mark.parametrize("module", [httpx, httpx2], ids=["httpx", "httpx2"])
def test_sync_client_each_hop_is_checked_and_a_blocked_hop_is_never_sent(module, servers):
    a, b = servers
    allowed.set({a.port})
    with module.Client(follow_redirects=True) as client:
        assert client.get(f"http://127.0.0.1:{a.port}/ok").status_code == 200
        with pytest.raises(GuardViolation):  # The type is kept.
            client.get(f"http://127.0.0.1:{a.port}/go")

    assert entries() == [f"GET http://127.0.0.1:{a.port}"] * 2 + [f"GET http://127.0.0.1:{b.port}"]
    assert b.hits == []  # The hop to B was never sent.
    assert all(name == "GET /checkout" for name, _ in calls)


@pytest.mark.parametrize("module", [httpx, httpx2], ids=["httpx", "httpx2"])
def test_async_client_each_hop_is_checked(module, servers):
    a, b = servers
    allowed.set({a.port})

    async def main():
        async with module.AsyncClient(follow_redirects=True) as client:
            with pytest.raises(GuardViolation):
                await client.get(f"http://127.0.0.1:{a.port}/go")

    asyncio.run(main())
    assert entries() == [f"GET http://127.0.0.1:{a.port}", f"GET http://127.0.0.1:{b.port}"]
    assert b.hits == []
    assert all(name == "GET /checkout" for name, _ in calls)


@pytest.mark.parametrize("module", [httpx, httpx2], ids=["httpx", "httpx2"])
def test_a_client_that_a_package_makes_by_itself_is_covered(module, servers):
    a, b = servers
    allowed.set({a.port})
    with pytest.raises(GuardViolation):
        module.get(f"http://127.0.0.1:{b.port}/target")  # The module makes its own client.
    assert b.hits == []


@pytest.mark.parametrize("module", [httpx, httpx2], ids=["httpx", "httpx2"])
def test_a_transport_of_another_class_is_not_covered(module, servers):
    """A known gap: only the two transport classes of the package are patched."""
    transport = module.MockTransport(lambda request: module.Response(200))
    with module.Client(transport=transport) as client:
        client.get("http://not-in-the-profile.example/")
    assert calls == []


# ---------- requests on urllib3 ----------

def test_requests_each_hop_is_checked(servers):
    a, b = servers
    allowed.set({a.port})
    assert requests.get(f"http://127.0.0.1:{a.port}/ok").status_code == 200
    with pytest.raises(GuardViolation):
        requests.get(f"http://127.0.0.1:{a.port}/go")
    assert entries() == [f"GET http://127.0.0.1:{a.port}"] * 2 + [f"GET http://127.0.0.1:{b.port}"]
    assert b.hits == []


def test_urllib3_alone_each_hop_is_checked(servers):
    a, b = servers
    allowed.set({a.port})
    with pytest.raises(GuardViolation):
        urllib3.PoolManager().request("GET", f"http://127.0.0.1:{a.port}/go")
    assert b.hits == []


# ---------- aiohttp ----------

def test_aiohttp_each_hop_is_checked(servers):
    a, b = servers
    allowed.set({a.port})

    async def main():
        async with aiohttp.ClientSession() as session:
            async with session.get(f"http://127.0.0.1:{a.port}/ok") as response:
                assert response.status == 200
            with pytest.raises(GuardViolation):
                await session.get(f"http://127.0.0.1:{a.port}/go")

    asyncio.run(main())
    assert entries() == [f"GET http://127.0.0.1:{a.port}"] * 2 + [f"GET http://127.0.0.1:{b.port}"]
    assert b.hits == []
    assert all(name == "GET /checkout" for name, _ in calls)
