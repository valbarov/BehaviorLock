"""The middleware: the endpoint key of each kind of route, the 403 response, the response size, the own mode."""

from __future__ import annotations

import asyncio
import logging
from collections.abc import AsyncIterator, Iterator
from pathlib import Path
from typing import Any

import pytest
import starlette
from fastapi import APIRouter, BackgroundTasks, Depends, FastAPI, WebSocket
from fastapi.responses import PlainTextResponse, StreamingResponse
from fastapi.testclient import TestClient
from starlette.applications import Starlette
from starlette.middleware.base import BaseHTTPMiddleware
from starlette.requests import Request
from starlette.responses import Response
from starlette.routing import Mount, Route

from behaviorlock import BehaviorLock, BehaviorLockError, GuardMode, GuardViolationError, ResourceAccess
from behaviorlock.asgi import BehaviorLockMiddleware, endpoint_keys, find_unprofiled, guard_mode, iter_routes
from shop import CollectingSink, read_file, write_profile

# Starlette 0.33 and later take a path that starts with the root path. Older versions answer 404.
ROOT_PATH_IN_THE_PATH = tuple(int(part) for part in starlette.__version__.split(".")[:2]) >= (0, 33)

OFF, LEARN, AUDIT, ENFORCE = GuardMode.OFF, GuardMode.LEARN, GuardMode.AUDIT, GuardMode.ENFORCE
LEGAL = ResourceAccess.sql("SELECT 1")
OTHER = ResourceAccess.sql("SELECT 2")


def make(folder: Path, mode: GuardMode, **options: Any) -> tuple[BehaviorLock, CollectingSink]:
    sink = CollectingSink()
    return BehaviorLock(mode=mode, base_path=folder, sinks=[sink], check_http_clients=False, **options), sink


def recorded_keys(folder: Path) -> list[str]:
    return [key for key in read_file(folder / "behavior.lock.json") if not key.startswith("$")]


# ---- The key of the endpoint ----


def build_routes(lock: BehaviorLock) -> FastAPI:
    app = FastAPI()
    orders = APIRouter(prefix="/orders")
    items = APIRouter(prefix="/{order_id}/items")
    shared = APIRouter()
    inner = FastAPI()

    def touch() -> str:
        lock.check(LEGAL)
        return "ok"

    @app.get("/")
    def root() -> str:
        return touch()

    @app.get("/sync/{name}")
    def sync(name: str) -> str:
        return touch()

    @app.api_route("/both", methods=["GET", "POST"])
    async def both() -> str:
        return touch()

    @app.get("/files/{file_path:path}")
    async def files(file_path: str) -> str:
        return touch()

    @orders.get("/{order_id}")
    async def order(order_id: int) -> str:
        return touch()

    @items.put("/{item_id}")
    async def item(order_id: int, item_id: int) -> str:
        return touch()

    @shared.get("/ping")
    async def ping() -> str:
        return touch()

    @inner.get("/users/{user_id}")
    async def user(user_id: int) -> str:
        return touch()

    @app.websocket("/ws/{room}")
    async def socket(websocket: WebSocket, room: str) -> None:
        await websocket.accept()
        lock.check(LEGAL)
        await websocket.send_text("hello")
        await websocket.close()

    async def raw(scope: Any, receive: Any, send: Any) -> None:
        lock.check(LEGAL)
        await PlainTextResponse("raw")(scope, receive, send)

    orders.include_router(items)
    app.include_router(orders)
    app.include_router(shared, prefix="/v1")
    app.include_router(shared, prefix="/v2")
    app.mount("/inner", inner)
    app.mount("/raw", raw)
    app.router.routes.append(Mount("/site", routes=[Route("/page/{slug}", lambda request: PlainTextResponse(touch()))]))
    lock.install(app)
    return app


EXPECTED_KEYS = [
    "GET /",
    "GET /both",
    "GET /files/{file_path:path}",
    "GET /inner/users/{user_id}",
    "GET /orders/{order_id}",
    "GET /raw",
    "GET /site/page/{slug}",
    "GET /sync/{name}",
    "GET /v1/ping",
    "GET /v2/ping",
    "POST /both",
    "PUT /orders/{order_id}/items/{item_id}",
    "WEBSOCKET /ws/{room}",
]


def test_each_kind_of_route_has_the_key_of_its_full_template(tmp_path: Path) -> None:
    lock, _ = make(tmp_path, LEARN)
    with TestClient(build_routes(lock)) as client:
        for method, path in [
            ("GET", "/"),
            ("GET", "/sync/a"),
            ("GET", "/sync/b"),
            ("GET", "/both"),
            ("POST", "/both"),
            ("GET", "/files/a/b/c.txt"),
            ("GET", "/orders/7"),
            ("PUT", "/orders/7/items/9"),
            ("GET", "/v1/ping"),
            ("GET", "/v2/ping"),
            ("GET", "/inner/users/3"),
            ("GET", "/raw/anything"),
            ("GET", "/site/page/home"),
        ]:
            response = client.request(method, path)
            assert response.status_code == 200, (method, path, response.text)
        with client.websocket_connect("/ws/blue") as socket:
            assert socket.receive_text() == "hello"

    content = read_file(tmp_path / "behavior.lock.json")
    assert sorted(key for key in content if not key.startswith("$")) == EXPECTED_KEYS
    assert all("sql: SELECT 1" in content[key] for key in EXPECTED_KEYS)


def test_the_routes_of_the_app_have_the_same_keys_as_the_requests(tmp_path: Path) -> None:
    lock, _ = make(tmp_path, OFF)
    app = build_routes(lock)
    documentation = ("/docs", "/docs/oauth2-redirect", "/openapi.json", "/redoc")

    keys = {key for key in endpoint_keys(app) if not key.endswith(documentation)}
    assert keys == (set(EXPECTED_KEYS) - {"GET /raw"}) | {"* /raw"}
    assert {entry.template for entry in iter_routes(app)} >= {"/inner/users/{user_id}", "/site/page/{slug}"}


def test_find_unprofiled_takes_any_method_for_a_mounted_app(tmp_path: Path) -> None:
    write_profile(tmp_path, {"GET /raw": ["sql: SELECT 1"], "GET /": ["sql: SELECT 1"]})
    lock, _ = make(tmp_path, AUDIT)
    unprofiled = find_unprofiled(build_routes(lock), lock)

    assert "* /raw" not in unprofiled and "GET /" not in unprofiled
    assert "GET /orders/{order_id}" in unprofiled


def test_request_without_a_route_has_no_endpoint(tmp_path: Path) -> None:
    lock, sink = make(tmp_path, LEARN)
    with TestClient(build_routes(lock)) as client:
        assert client.get("/nothing").status_code == 404
        assert client.get("/inner/nothing").status_code == 404
        assert client.delete("/both").status_code == 405

    assert not (tmp_path / "behavior.lock.json").exists() or recorded_keys(tmp_path) == []
    assert sink.items == []


def test_head_request_has_its_own_key(tmp_path: Path) -> None:
    lock, _ = make(tmp_path, LEARN)
    app = Starlette(routes=[Route("/page", lambda request: PlainTextResponse("x"))])
    lock.install(app)
    with TestClient(app) as client:
        assert client.head("/page").status_code == 200
        assert client.get("/page").status_code == 200

    assert recorded_keys(tmp_path) == ["GET /page", "HEAD /page"]
    # The list of the endpoints leaves HEAD out: Starlette adds it to each GET route by itself.
    assert endpoint_keys(app) == ["GET /page"]


def test_app_under_a_root_path_keeps_its_keys(tmp_path: Path) -> None:
    lock, _ = make(tmp_path, LEARN)
    with TestClient(build_routes(lock), root_path="/proxy") as client:
        # A server gives the path with the root path or without it. Both are the same endpoint.
        assert client.get("/orders/7").status_code == 200
        if ROOT_PATH_IN_THE_PATH:
            assert client.get("/proxy/orders/8").status_code == 200
            assert client.get("/proxy/inner/users/3").status_code == 200
            assert client.get("/proxy/v2/ping").status_code == 200

    expected = ["GET /inner/users/{user_id}", "GET /orders/{order_id}", "GET /v2/ping"]
    assert recorded_keys(tmp_path) == (expected if ROOT_PATH_IN_THE_PATH else ["GET /orders/{order_id}"])


# ---- Blocking ----


def build_checks(lock: BehaviorLock) -> FastAPI:
    app = FastAPI()

    @app.get("/plain")
    async def plain(sql: str = "SELECT 1") -> str:
        lock.check(ResourceAccess.sql(sql))
        return "ok"

    @app.get("/thread")
    def thread(sql: str = "SELECT 1") -> str:
        lock.check(ResourceAccess.sql(sql))
        return "ok"

    @app.get("/caught")
    async def caught(sql: str = "SELECT 1") -> str:
        try:
            lock.check(ResourceAccess.sql(sql))
        except Exception:
            return "the app hid the violation"
        return "ok"

    def dependency(sql: str = "SELECT 1") -> Iterator[None]:
        lock.check(ResourceAccess.sql(sql))
        yield

    @app.get("/dependency", dependencies=[Depends(dependency)])
    async def with_dependency() -> str:
        return "ok"

    @app.get("/stream")
    async def stream(sql: str = "SELECT 1", first: bool = False) -> StreamingResponse:
        async def parts() -> AsyncIterator[bytes]:
            if first:
                lock.check(ResourceAccess.sql(sql))
            yield b"one"
            lock.check(ResourceAccess.sql(sql))
            yield b"two"

        return StreamingResponse(parts())

    @app.get("/background")
    async def background(tasks: BackgroundTasks, sql: str = "SELECT 1") -> str:
        tasks.add_task(lock.check, ResourceAccess.sql(sql))
        return "ok"

    @app.get("/size")
    async def size(count: int = 5) -> PlainTextResponse:
        lock.check(LEGAL)
        return PlainTextResponse("x" * count)

    @app.get("/audited")
    @guard_mode(AUDIT)
    async def audited(sql: str = "SELECT 1") -> str:
        lock.check(ResourceAccess.sql(sql))
        return "ok"

    @app.get("/unguarded")
    @guard_mode(OFF)
    async def unguarded(sql: str = "SELECT 1") -> str:
        lock.check(ResourceAccess.sql(sql))
        return "ok"

    @app.get("/enforced")
    @guard_mode(ENFORCE)
    async def enforced(sql: str = "SELECT 1") -> str:
        lock.check(ResourceAccess.sql(sql))
        return "ok"

    lock.install(app)
    return app


CHECK_PATHS = [
    "/plain",
    "/thread",
    "/caught",
    "/dependency",
    "/stream",
    "/background",
    "/size",
    "/audited",
    "/unguarded",
    "/enforced",
]


@pytest.fixture
def profile(tmp_path: Path) -> Path:
    lock, _ = make(tmp_path, LEARN)
    with TestClient(build_checks(lock)) as client:
        for path in CHECK_PATHS:
            assert client.get(path).status_code == 200
    return tmp_path


def test_legal_requests_pass(profile: Path) -> None:
    lock, sink = make(profile, ENFORCE)
    with TestClient(build_checks(lock)) as client:
        for path in CHECK_PATHS:
            assert client.get(path).status_code == 200, path

    assert sink.items == []


@pytest.mark.parametrize("path", ["/plain", "/thread", "/caught", "/dependency", "/enforced", "/stream?first=true"])
def test_blocked_access_is_a_403_with_an_empty_body(profile: Path, path: str) -> None:
    lock, sink = make(profile, ENFORCE)
    with TestClient(build_checks(lock)) as client:
        response = client.get(path + ("&" if "?" in path else "?") + "sql=SELECT%202")

    assert response.status_code == 403
    assert response.content == b""
    assert [(violation.blocked, str(violation.access)) for violation in sink.items] == [(True, "sql: SELECT 2")]


def test_violation_after_the_start_of_the_response_closes_the_connection(profile: Path) -> None:
    lock, sink = make(profile, ENFORCE)
    with TestClient(build_checks(lock)) as client, pytest.raises(Exception) as caught:
        client.get("/stream", params={"sql": "SELECT 2"})

    # Older versions of Starlette give the exception inside an exception group.
    errors = [caught.value]
    while errors and not isinstance(errors[0], GuardViolationError):
        errors = [*getattr(errors[0], "exceptions", ()), *errors[1:]]
    assert errors, caught.value
    assert len(sink.items) == 1


def test_violation_in_a_background_task_is_reported(profile: Path) -> None:
    lock, sink = make(profile, ENFORCE)
    with TestClient(build_checks(lock), raise_server_exceptions=False) as client:
        client.get("/background", params={"sql": "SELECT 2"})

    assert [str(violation.access) for violation in sink.items] == ["sql: SELECT 2"]
    assert sink.items[0].endpoint == "GET /background"


def test_audit_reports_and_blocks_nothing(profile: Path) -> None:
    lock, sink = make(profile, AUDIT)
    with TestClient(build_checks(lock)) as client:
        for path in ("/plain", "/thread", "/dependency", "/stream", "/unguarded"):
            assert client.get(path, params={"sql": "SELECT 2"}).status_code == 200

    assert [violation.endpoint for violation in sink.items] == [
        "GET /plain",
        "GET /thread",
        "GET /dependency",
        "GET /stream",
    ]
    assert not any(violation.blocked for violation in sink.items)


def test_off_mode_does_nothing(profile: Path) -> None:
    lock, sink = make(profile, OFF)
    with TestClient(build_checks(lock)) as client:
        assert client.get("/plain", params={"sql": "SELECT 2"}).status_code == 200
        # Off for the whole app wins over the mode of one endpoint.
        assert client.get("/enforced", params={"sql": "SELECT 2"}).status_code == 200

    assert sink.items == []


def test_endpoint_has_its_own_mode(profile: Path) -> None:
    lock, sink = make(profile, ENFORCE)
    with TestClient(build_checks(lock)) as client:
        assert client.get("/audited", params={"sql": "SELECT 2"}).status_code == 200
        assert client.get("/unguarded", params={"sql": "SELECT 3"}).status_code == 200
    assert [(violation.endpoint, violation.blocked) for violation in sink.items] == [("GET /audited", False)]

    lock, sink = make(profile, AUDIT)
    with TestClient(build_checks(lock)) as client:
        assert client.get("/enforced", params={"sql": "SELECT 2"}).status_code == 403
        assert client.get("/plain", params={"sql": "SELECT 2"}).status_code == 200


def test_the_options_give_an_endpoint_its_own_mode(profile: Path) -> None:
    lock, sink = make(profile, ENFORCE, endpoint_modes={"GET /plain": AUDIT, "GET /enforced": OFF})
    with TestClient(build_checks(lock)) as client:
        assert client.get("/plain", params={"sql": "SELECT 2"}).status_code == 200
        # The options win over the decorator.
        assert client.get("/enforced", params={"sql": "SELECT 2"}).status_code == 200
        assert client.get("/thread", params={"sql": "SELECT 2"}).status_code == 403

    assert [violation.endpoint for violation in sink.items] == ["GET /plain", "GET /thread"]


def test_learn_mode_cannot_be_the_mode_of_one_endpoint() -> None:
    with pytest.raises(ValueError, match="Learn"):
        guard_mode(LEARN)


def test_learn_mode_records_every_endpoint_also_one_with_its_own_mode(tmp_path: Path) -> None:
    # So the profile covers the endpoint on the day that its own mode goes away.
    lock, _ = make(tmp_path, LEARN)
    with TestClient(build_checks(lock)) as client:
        client.get("/unguarded")
        client.get("/enforced", params={"sql": "SELECT 9"})

    assert read_file(tmp_path / "behavior.lock.json")["GET /enforced"] == ["response: up to 10 bytes", "sql: SELECT 9"]
    assert recorded_keys(tmp_path) == ["GET /enforced", "GET /unguarded"]


# ---- The size of the response ----


def test_learn_records_the_size_of_the_response(profile: Path) -> None:
    content = read_file(profile / "behavior.lock.json")

    assert "response: up to 10 bytes" in content["GET /size"]
    assert "response: up to 10 bytes" in content["GET /stream"]


def test_response_over_the_limit_is_blocked_before_it_starts(profile: Path) -> None:
    lock, sink = make(profile, ENFORCE)
    with TestClient(build_checks(lock)) as client:
        assert client.get("/size?count=10").text == "x" * 10
        response = client.get("/size?count=11")

    assert (response.status_code, response.content) == (403, b"")
    assert [str(violation.access) for violation in sink.items] == ["response: up to 100 bytes"]


def test_response_over_the_limit_is_reported_in_audit_mode(profile: Path) -> None:
    lock, sink = make(profile, AUDIT)
    with TestClient(build_checks(lock)) as client:
        assert len(client.get("/size?count=500").content) == 500

    assert [(str(violation.access), violation.blocked) for violation in sink.items] == [
        ("response: up to 1000 bytes", False)
    ]


def test_limits_can_be_reported_only_or_not_checked(profile: Path) -> None:
    lock, sink = make(profile, ENFORCE, enforce_limits=False)
    with TestClient(build_checks(lock)) as client:
        assert client.get("/size?count=500").status_code == 200
    assert [violation.blocked for violation in sink.items] == [False]

    lock, sink = make(profile, ENFORCE, check_limits=False)
    with TestClient(build_checks(lock)) as client:
        assert client.get("/size?count=500").status_code == 200
    assert sink.items == []


# ---- The start with the app ----


def test_enforce_without_a_profile_stops_the_start_of_the_app(tmp_path: Path) -> None:
    lock, _ = make(tmp_path, ENFORCE)
    app = build_checks(lock)

    with pytest.raises(BehaviorLockError, match="mode is Enforce"), TestClient(app):
        pass


def test_app_without_lifespan_events_starts_the_guard_with_the_first_request(tmp_path: Path) -> None:
    lock, _ = make(tmp_path, ENFORCE)
    client = TestClient(build_checks(lock))  # No `with`: no lifespan events.

    for _ in range(2):
        with pytest.raises(BehaviorLockError, match="mode is Enforce"):
            client.get("/plain")


def test_enforced_endpoint_without_a_profile_stops_the_start_in_audit_mode(tmp_path: Path) -> None:
    lock, _ = make(tmp_path, AUDIT)

    with (
        pytest.raises(BehaviorLockError, match="endpoint 'GET /enforced' has the mode Enforce"),
        TestClient(build_checks(lock)),
    ):
        pass


def test_the_app_start_names_the_unprofiled_endpoints(tmp_path: Path, caplog: pytest.LogCaptureFixture) -> None:
    write_profile(tmp_path, {"GET /plain": ["sql: SELECT 1"]})
    lock, _ = make(tmp_path, ENFORCE)

    with caplog.at_level(logging.WARNING, "behaviorlock"), TestClient(build_checks(lock)):
        pass

    assert "does not have 12 of the endpoints of the app" in caplog.text
    assert "GET /unguarded" not in caplog.text


def test_guard_saves_the_profile_when_the_app_stops(tmp_path: Path) -> None:
    lock, _ = make(tmp_path, LEARN)
    with TestClient(build_checks(lock)) as client:
        client.get("/plain")
        assert not (tmp_path / "behavior.lock.json").exists()

    assert recorded_keys(tmp_path) == ["GET /plain"]


# ---- Other middleware ----


def test_middleware_after_the_routing_is_checked_and_before_it_is_not(tmp_path: Path) -> None:
    lock, sink = make(tmp_path, AUDIT)
    write_profile(tmp_path, {"GET /plain": ["sql: SELECT 1"]})
    lock, sink = make(tmp_path, AUDIT)
    app = build_checks(lock)

    class Touching(BaseHTTPMiddleware):
        async def dispatch(self, request: Request, call_next: Any) -> Response:
            lock.check(ResourceAccess.sql("SELECT before"))
            response: Response = await call_next(request)
            lock.check(ResourceAccess.sql("SELECT after"))
            return response

    # Added after the guard, so it runs outside it... and the guard is added again to be the outer one.
    app.add_middleware(Touching)
    app.add_middleware(BehaviorLockMiddleware, lock=lock)
    with TestClient(app) as client:
        assert client.get("/plain").status_code == 200

    # Before the routing no endpoint is known, so that access is not checked. See the known limits.
    assert [str(violation.access) for violation in sink.items] == ["sql: SELECT after"]


def test_request_id_comes_from_the_header(profile: Path) -> None:
    lock, sink = make(profile, AUDIT, request_id_header="X-Request-Id")
    with TestClient(build_checks(lock)) as client:
        client.get("/plain", params={"sql": "SELECT 2"}, headers={"x-request-id": "abc-123\r\n evil " + "z" * 100})
        client.get("/plain", params={"sql": "SELECT 3"})

    assert sink.items[0].request_id == "abc-123evil" + "z" * 53
    assert sink.items[1].request_id is None


def test_a_task_of_the_request_and_an_access_of_your_own_kind_are_checked(tmp_path: Path) -> None:
    def build(lock: BehaviorLock) -> FastAPI:
        app = FastAPI()

        @app.get("/files")
        async def files(bucket: str = "reports") -> str:
            async def read() -> None:
                lock.check(ResourceAccess("s3", f"GET {bucket}"))

            await asyncio.create_task(read())
            return "ok"

        lock.install(app)
        return app

    lock, _ = make(tmp_path, LEARN)
    with TestClient(build(lock)) as client:
        client.get("/files")
    assert read_file(tmp_path / "behavior.lock.json")["GET /files"] == ["response: up to 10 bytes", "s3: GET reports"]

    lock, sink = make(tmp_path, ENFORCE)
    with TestClient(build(lock)) as client:
        assert client.get("/files").status_code == 200
        assert client.get("/files?bucket=secrets").status_code == 403
    assert [str(violation.access) for violation in sink.items] == ["s3: GET secrets"]
