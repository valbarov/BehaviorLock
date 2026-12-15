"""Spike 4: can a plain ASGI middleware carry the guard in a FastAPI app?

Questions:
1. Does the middleware know the route of the request, though it runs before routing?
2. Is the request context visible in endpoints, dependencies, worker threads and
   background tasks, also behind a `BaseHTTPMiddleware`?
3. Can the middleware turn a violation into a 403, also when the app catches the exception?
4. Can it stop a response that is larger than a limit?
5. Where can the guard check the caller before the endpoint runs?

Findings with FastAPI 0.168 and Starlette 1.10 (2026-12-15):
1. Yes, but only after routing, and the full template needs an internal of FastAPI. See
   `route_template`. The guard needs tests with the oldest and the newest FastAPI it allows.
2. Yes: dependencies, async and sync endpoints, background tasks, and the code of a
   `BaseHTTPMiddleware` after `call_next`. Before `call_next` there is no route yet.
3. Yes. The guard holds back the start of the response until the first body message, so it
   can still answer 403 when the app caught the exception.
4. Yes. A response over the limit gets a 403 when nothing was sent. A stream that passes the
   limit later is cut: the client never gets more bytes than the limit.
5. FastAPI has no place for the signed-in user, so the app must tell the guard, for example
   with a call in its sign-in dependency. The check before the endpoint needs a wrapper of the
   endpoint. Way A, a route class, is public API but the app must name it. Way B changes
   `route.dependant.call` and needs no change in the app, but it is an internal of FastAPI.
   Apps with `AuthenticationMiddleware` need nothing: the guard reads `scope["user"]`.
"""

import contextvars
import functools
import inspect

import pytest
from fastapi import APIRouter, BackgroundTasks, Depends, FastAPI, Request
from fastapi.responses import StreamingResponse
from fastapi.routing import APIRoute
from fastapi.testclient import TestClient
from starlette.authentication import AuthCredentials, AuthenticationBackend, SimpleUser
from starlette.middleware.authentication import AuthenticationMiddleware
from starlette.routing import Match


class GuardViolation(Exception):
    pass


class Context:
    def __init__(self, scope):
        self.scope = scope
        self.blocked = False
        self.caller = None
        self.log = []

    @property
    def key(self):
        return f"{self.scope['method']} {route_template(self.scope)}"


current = contextvars.ContextVar("guard_context", default=None)


def route_template(scope):
    """The route template of the request, or None before routing.

    Found with FastAPI 0.168 and Starlette 1.10:
    - Routing writes `scope["route"]` into the same dict that the middleware holds, so the
      middleware can read it later, at the first access.
    - `scope["route"].path` has no prefix of `include_router`. FastAPI keeps the full path in
      `scope["fastapi"]["effective_route_context"].path`. This is an internal of FastAPI.
    - A mounted app sees only its own path. The mount path is the end of `root_path`.
    - A match of the routes by the middleware itself, before the app runs, does not find a
      route of an included router or of a mounted app. So it is no way to get the key.
    """
    route = scope.get("route")
    if route is None:
        return None
    fastapi_scope = scope.get("fastapi")
    effective = fastapi_scope.get("effective_route_context") if isinstance(fastapi_scope, dict) else None
    path = getattr(effective, "path", None) or getattr(route, "path", None)
    if path is None:
        return None
    mount = scope.get("root_path", "")[len(scope.get("app_root_path", "")):]
    return mount + path


def violation(reason):
    """What a hook does when it blocks an access."""
    context = current.get()
    context.blocked = True
    raise GuardViolation(reason)


class GuardMiddleware:
    """A plain ASGI middleware: no BaseHTTPMiddleware, so no extra task and no buffering."""

    contexts = []  # For the tests only.

    def __init__(self, app, response_limit=None, match_routes_of=None):
        self.app = app
        self.response_limit = response_limit
        self.match_routes_of = match_routes_of

    async def __call__(self, scope, receive, send):
        if scope["type"] != "http":
            await self.app(scope, receive, send)
            return

        context = Context(scope)
        GuardMiddleware.contexts.append(context)
        if self.match_routes_of is not None:
            context.log.append(("own match", own_match(self.match_routes_of, scope)))
        token = current.set(context)

        start = None       # The start message, held back until the first body message.
        started = False    # True when the start message went to the client.
        finished = False   # True when the guard sent its own 403.
        sent = 0

        async def send_403():
            nonlocal finished
            finished = True
            await send({"type": "http.response.start", "status": 403, "headers": [(b"content-length", b"0")]})
            await send({"type": "http.response.body", "body": b""})

        async def guarded_send(message):
            nonlocal start, started, sent
            if finished:
                return
            if message["type"] == "http.response.start":
                start = message
                return
            if message["type"] == "http.response.body":
                body = message.get("body", b"")
                over = self.response_limit is not None and sent + len(body) > self.response_limit
                if context.blocked or over:
                    if not started:
                        await send_403()
                        return
                    raise GuardViolation("response over the limit, connection closed")
                if not started:
                    started = True
                    await send(start)
                sent += len(body)
                context.log.append(("sent", sent))
            await send(message)

        try:
            await self.app(scope, receive, guarded_send)
        except GuardViolation:
            if started:
                raise
            if not finished:
                await send_403()
        finally:
            current.reset(token)


def own_match(app, scope):
    """Find the route before the app runs, with the public `matches` of Starlette."""
    for route in app.routes:
        match, child_scope = route.matches(scope)
        if match == Match.FULL:
            return getattr(child_scope.get("route", route), "path", None)
    return None


def record(place):
    context = current.get()
    if context is None:
        seen.append((place, None))
    else:
        seen.append((place, context.key))


seen = []


@pytest.fixture(autouse=True)
def clean():
    seen.clear()
    GuardMiddleware.contexts.clear()


# ---------- 1. the route ----------

def build_app():
    app = FastAPI()
    v1 = APIRouter(prefix="/v1")
    orders = APIRouter(prefix="/orders")

    @app.get("/products/{product_id}")
    async def product(product_id: int):
        record("endpoint")
        return {"id": product_id}

    @orders.get("/{order_id}")
    async def order(order_id: int):
        record("endpoint")
        return {"id": order_id}

    v1.include_router(orders)
    app.include_router(v1)

    sub = FastAPI()

    @sub.get("/items/{item_id}")
    async def item(item_id: int):
        record("endpoint")
        return {"id": item_id, "root_path": current.get().scope.get("root_path")}

    app.mount("/sub", sub)
    return app


def test_the_route_is_known_when_the_endpoint_runs():
    app = build_app()
    app.add_middleware(GuardMiddleware, match_routes_of=app)
    client = TestClient(app)

    assert client.get("/products/7").status_code == 200
    assert client.get("/v1/orders/8").status_code == 200
    mounted = client.get("/sub/items/9")
    assert mounted.status_code == 200
    assert client.get("/nothing").status_code == 404

    print("\nkey from scope['route'] when the endpoint runs:", seen)
    print("root_path in the mounted app:", mounted.json()["root_path"])
    print("own match before the app runs:", [c.log[0] for c in GuardMiddleware.contexts])
    print("key after the request:", [c.key for c in GuardMiddleware.contexts])
    assert seen == [
        ("endpoint", "GET /products/{product_id}"),
        ("endpoint", "GET /v1/orders/{order_id}"),
        ("endpoint", "GET /sub/items/{item_id}"),
    ]
    # The path of the route alone has no prefix of `include_router`, and no mount path.
    assert GuardMiddleware.contexts[1].scope["route"].path == "/orders/{order_id}"
    assert GuardMiddleware.contexts[2].scope["route"].path == "/items/{item_id}"
    # The match by the middleware itself fails for the included router and the mounted app.
    assert [c.log[0][1] for c in GuardMiddleware.contexts] == ["/products/{product_id}", None, "/sub", None]


# ---------- 2. the context ----------

def test_the_context_is_visible_everywhere_in_a_request():
    app = FastAPI()

    async def sub_dependency():
        record("sub-dependency")
        yield
        record("sub-dependency exit")

    async def dependency(_=Depends(sub_dependency)):
        record("dependency")

    def task():
        record("background task")

    @app.get("/async", dependencies=[Depends(dependency)])
    async def async_endpoint(tasks: BackgroundTasks):
        record("async endpoint")
        tasks.add_task(task)
        return {}

    @app.get("/sync")
    def sync_endpoint():
        record("sync endpoint in a worker thread")
        return {}

    @app.middleware("http")  # A BaseHTTPMiddleware of the app, inside the guard.
    async def inner(request: Request, call_next):
        record("BaseHTTPMiddleware before")
        response = await call_next(request)
        record("BaseHTTPMiddleware after")
        return response

    app.add_middleware(GuardMiddleware)
    client = TestClient(app)
    client.get("/async")
    client.get("/sync")

    print()
    for entry in seen:
        print("  ", entry)
    assert all(key is not None for _, key in seen)
    assert ("dependency", "GET /async") in seen
    assert ("background task", "GET /async") in seen
    assert ("sync endpoint in a worker thread", "GET /sync") in seen


# ---------- 3. a violation becomes a 403 ----------

def test_a_violation_becomes_a_403_also_when_the_app_catches_it():
    app = FastAPI()

    @app.get("/raises")
    async def raises():
        violation("new SQL shape")

    @app.get("/catches")
    async def catches():
        try:
            violation("new SQL shape")
        except Exception:
            pass
        return {"secret": "the endpoint went on"}

    @app.exception_handler(Exception)  # A catch-all handler of the app.
    async def handler(request, error):
        from fastapi.responses import JSONResponse
        return JSONResponse({"error": str(error)}, status_code=500)

    app.add_middleware(GuardMiddleware)
    client = TestClient(app, raise_server_exceptions=False)

    first = client.get("/raises")
    second = client.get("/catches")
    print("\nraises:", first.status_code, first.content, "| catches:", second.status_code, second.content)
    assert (first.status_code, first.content) == (403, b"")
    assert (second.status_code, second.content) == (403, b"")


# ---------- 4. response size ----------

def test_a_response_over_the_limit_is_stopped():
    app = FastAPI()

    @app.get("/small")
    async def small():
        return {"a": 1}

    @app.get("/large")
    async def large():
        return {"data": "x" * 500}

    @app.get("/stream")
    async def stream():
        async def chunks():
            for _ in range(10):
                yield b"y" * 40
        return StreamingResponse(chunks())

    app.add_middleware(GuardMiddleware, response_limit=100)
    client = TestClient(app)

    assert client.get("/small").status_code == 200
    large_response = client.get("/large")
    assert (large_response.status_code, large_response.content) == (403, b"")

    # A stream that passes the limit after its start: the guard raises, the server closes.
    with pytest.raises(GuardViolation):
        client.get("/stream")
    sent = [entry for entry in GuardMiddleware.contexts[-1].log if entry[0] == "sent"]
    print("\nbytes sent of the stream before the stop:", sent)
    assert sent[-1][1] <= 100


# ---------- 5. the caller ----------

def set_caller(*roles):
    """The app calls this in its sign-in dependency. The check can run right here."""
    context = current.get()
    context.caller = "signed in, " + (", ".join(f"role {r}" for r in sorted(roles)) or "no role")
    context.log.append(("caller set at", "dependency"))


def check_caller_before_endpoint():
    context = current.get()
    context.log.append(("caller before endpoint", context.caller or "anonymous"))


def wrap_endpoint(endpoint):
    if inspect.iscoroutinefunction(endpoint):
        @functools.wraps(endpoint)
        async def wrapper(*args, **kwargs):
            check_caller_before_endpoint()
            return await endpoint(*args, **kwargs)
    else:
        @functools.wraps(endpoint)
        def wrapper(*args, **kwargs):
            check_caller_before_endpoint()
            return endpoint(*args, **kwargs)
    return wrapper


class GuardedRoute(APIRoute):
    """Way A: a route class of the guard. Public API, but the app must name it."""

    def __init__(self, path, endpoint, **kwargs):
        super().__init__(path, wrap_endpoint(endpoint), **kwargs)


def caller_app(route_class=APIRoute):
    app = FastAPI()
    app.router.route_class = route_class

    async def current_user(request: Request):
        record("sign-in dependency")
        if request.headers.get("x-user") == "admin":
            set_caller("admin")
        return request.headers.get("x-user")

    @app.get("/admin/orders")
    async def admin_orders(user=Depends(current_user)):
        record("endpoint")
        return {"user": user}

    @app.get("/public")
    def public():
        record("endpoint")
        return {}

    app.add_middleware(GuardMiddleware)
    return app


def test_way_a_a_route_class_checks_the_caller_after_the_dependencies():
    client = TestClient(caller_app(GuardedRoute))
    assert client.get("/admin/orders", headers={"x-user": "admin"}).json() == {"user": "admin"}
    assert client.get("/public").status_code == 200

    logs = [c.log for c in GuardMiddleware.contexts]
    print("\nroute class:", logs)
    assert logs[0] == [("caller set at", "dependency"), ("caller before endpoint", "signed in, role admin"), ("sent", 16)]
    assert logs[1][0] == ("caller before endpoint", "anonymous")


def test_way_b_wrap_the_endpoints_of_an_app_that_is_already_built():
    """Way B: no change in the app. It uses `route.dependant.call`, an internal of FastAPI."""
    app = caller_app()
    wrapped = 0
    for route in app.routes:
        dependant = getattr(route, "dependant", None)
        if dependant is not None and dependant.call is not None:
            dependant.call = wrap_endpoint(dependant.call)
            wrapped += 1
    client = TestClient(app)
    assert client.get("/admin/orders", headers={"x-user": "admin"}).json() == {"user": "admin"}
    assert client.get("/public").status_code == 200

    logs = [c.log for c in GuardMiddleware.contexts]
    print("\ndependant.call:", wrapped, "routes wrapped,", logs)
    assert ("caller before endpoint", "signed in, role admin") in logs[0]
    assert ("caller before endpoint", "anonymous") in logs[1]


def test_the_user_of_the_authentication_middleware_is_visible_to_the_guard():
    """Apps with sign-in as middleware: the guard reads `scope['user']` and `scope['auth']`."""

    class Backend(AuthenticationBackend):
        async def authenticate(self, connection):
            if "x-user" not in connection.headers:
                return None
            return AuthCredentials(["authenticated", "admin"]), SimpleUser(connection.headers["x-user"])

    app = FastAPI()

    @app.get("/me")
    async def me():
        scope = current.get().scope
        return {"user": scope["user"].display_name, "scopes": scope["auth"].scopes}

    app.add_middleware(AuthenticationMiddleware, backend=Backend())
    app.add_middleware(GuardMiddleware)  # Added last, so it is the outer one.
    client = TestClient(app)
    answer = client.get("/me", headers={"x-user": "alice"}).json()
    print("\n", answer)
    assert answer == {"user": "alice", "scopes": ["authenticated", "admin"]}
