"""
The guard for an ASGI app with the routing of Starlette, so for Starlette and FastAPI.

The middleware opens a guard context for each request and turns a blocked access into a 403 response with
an empty body. It also checks the size of the response body. Use `BehaviorLock.install`, or add
`BehaviorLockMiddleware` to the app yourself.
"""

from __future__ import annotations

import re
import threading
from collections.abc import Awaitable, Callable, Iterator, MutableMapping
from dataclasses import dataclass
from typing import TYPE_CHECKING, Any, TypeVar

from ._access import GuardViolationError, ResourceAccess
from ._guard import GuardContext, GuardMode, effective_mode, require_endpoint_mode

if TYPE_CHECKING:
    from ._lock import BehaviorLock

Scope = MutableMapping[str, Any]
Message = MutableMapping[str, Any]
Receive = Callable[[], Awaitable[Message]]
Send = Callable[[Message], Awaitable[None]]
App = Callable[[Scope, Receive, Send], Awaitable[None]]

_Endpoint = TypeVar("_Endpoint")

MODE_ATTRIBUTE = "__behaviorlock_mode__"
ANY_METHOD = "*"
WEBSOCKET = "WEBSOCKET"

# The number does not matter here: it only names the limit to look up.
_RESPONSE_SIZE_LIMIT = ResourceAccess.response_size(0)
_REQUEST_ID_CHARACTERS = re.compile(r"[^A-Za-z0-9._-]")


def guard_mode(mode: GuardMode) -> Callable[[_Endpoint], _Endpoint]:
    """
    Gives one endpoint its own mode: Off, Audit or Enforce. Put it under the decorator of the route:

        @app.get("/search")
        @guard_mode(GuardMode.AUDIT)
        async def search(): ...

    Learn is not legal for one endpoint: in production it would allow every access there without a report.
    """
    require_endpoint_mode(mode)

    def decorate(endpoint: _Endpoint) -> _Endpoint:
        setattr(endpoint, MODE_ATTRIBUTE, mode)
        return endpoint

    return decorate


@dataclass(frozen=True)
class RouteEntry:
    """One route of the app, with the full template of its path."""

    template: str
    """The path with its parameters, for example `/v1/orders/{order_id}`, with the paths of all mounts."""

    methods: tuple[str, ...]
    """The HTTP methods in upper case, `("*",)` for a route that takes every method, or `("WEBSOCKET",)`."""

    endpoint: Any
    """The function or the app behind the route."""

    route: Any
    """The route object of the framework."""

    @property
    def keys(self) -> list[str]:
        """The endpoint keys of the route, one for each method."""
        return [f"{method} {self.template}" for method in self.methods]


def iter_routes(app: Any) -> Iterator[RouteEntry]:
    """
    Gives every route of a Starlette or FastAPI app, also the routes of included routers and of mounted
    apps that have routes of their own. A mounted app without routes, like `StaticFiles`, is one route that
    takes every method.
    """
    yield from _walk(getattr(app, "routes", None) or (), "")


def endpoint_keys(app: Any) -> list[str]:
    """
    Returns the keys of all endpoints of the app, sorted. Use it with `BehaviorLock.find_unprofiled` in a
    test, to fail the build when an endpoint has no recorded profile. `HEAD` is left out for a route that
    takes `GET`: Starlette adds it to each such route by itself.
    """
    return sorted({key for entry in iter_routes(app) for key in entry.keys})


def _walk(routes: Any, prefix: str) -> Iterator[RouteEntry]:
    for route in routes:
        # A router that FastAPI includes without a copy of its routes.
        contexts = getattr(route, "effective_route_contexts", None)
        if callable(contexts):
            for context in contexts():
                original = getattr(context, "original_route", None)
                inner = getattr(context, "starlette_route", None) or context
                path = getattr(inner, "path", None)
                if original is not None and isinstance(path, str):
                    yield from _one(original, prefix + path, getattr(context, "methods", None))
            continue

        path = getattr(route, "path", None)
        if isinstance(path, str):
            yield from _one(route, prefix + path, getattr(route, "methods", None))
        elif getattr(route, "routes", None):
            # A route without a path of its own, like a route for a host name.
            yield from _walk(route.routes, prefix)


def _one(route: Any, template: str, methods: Any) -> Iterator[RouteEntry]:
    endpoint = getattr(route, "endpoint", None)
    if endpoint is None:
        mounted = getattr(route, "app", None)
        if mounted is None:
            return
        inner = getattr(route, "routes", None)
        if inner:
            yield from _walk(inner, template.rstrip("/"))
        else:
            yield RouteEntry(template, (ANY_METHOD,), mounted, route)
        return

    if type(route).__name__.endswith("WebSocketRoute") or (methods is None and hasattr(route, "websocket_endpoint")):
        yield RouteEntry(template, (WEBSOCKET,), endpoint, route)
        return

    if not methods:
        yield RouteEntry(template, (ANY_METHOD,), endpoint, route)
        return

    names = sorted({str(method).upper() for method in methods})
    if "GET" in names and "HEAD" in names:
        names.remove("HEAD")
    yield RouteEntry(template, tuple(names), endpoint, route)


class BehaviorLockMiddleware:
    """
    A plain ASGI middleware. Add it as the last middleware of the app, so that it is the first to run: the
    guard then also checks what the other middleware does after the routing. What code does before the
    routing has no endpoint, so it is not checked.
    """

    def __init__(self, app: App, lock: BehaviorLock) -> None:
        self.app = app
        self.lock = lock
        self._templates: dict[int, list[str]] = {}
        self._templates_lock = threading.Lock()
        self._observed = False

    async def __call__(self, scope: Scope, receive: Receive, send: Send) -> None:
        kind = scope["type"]
        if kind == "lifespan":
            await self._lifespan(scope, receive, send)
            return

        if kind not in ("http", "websocket"):
            await self.app(scope, receive, send)
            return

        # An app without lifespan events starts the guard with its first request. A guard that cannot start
        # raises here for each request, so no request runs without it.
        self.lock.start()
        if not self._observed:
            self._observe(scope.get("app"))

        if self.lock.settings.mode is GuardMode.OFF:
            await self.app(scope, receive, send)
        elif kind == "http":
            await self._http(scope, receive, send)
        else:
            await self._websocket(scope, receive, send)

    async def _lifespan(self, scope: Scope, receive: Receive, send: Send) -> None:
        async def guarded_receive() -> Message:
            message = await receive()
            if message["type"] == "lifespan.startup":
                try:
                    self.lock.start()
                    self._observe(scope.get("app"))
                except Exception as error:
                    # The server must hear that the start failed. An exception alone is not enough: some
                    # servers read it as "this app has no lifespan events", and then they serve requests.
                    await send({"type": "lifespan.startup.failed", "message": str(error)})
                    raise
            return message

        async def guarded_send(message: Message) -> None:
            if message["type"] in ("lifespan.shutdown.complete", "lifespan.shutdown.failed"):
                self.lock.stop()
            await send(message)

        await self.app(scope, guarded_receive, guarded_send)

    def _observe(self, app: Any) -> None:
        """Gives the endpoints of the app to the guard, once. An app without routes has none to give."""
        if app is None or not hasattr(app, "routes"):
            return

        modes = self.lock.options.endpoint_modes
        endpoints: dict[str, GuardMode | None] = {}
        for entry in iter_routes(app):
            own = getattr(entry.endpoint, MODE_ATTRIBUTE, None)
            for key in entry.keys:
                endpoints[key] = modes.get(key) or own

        self.lock.observe_endpoints(endpoints)
        self._observed = True

    async def _http(self, scope: Scope, receive: Receive, send: Send) -> None:
        lock = self.lock
        guard = lock.guard
        settings = lock.settings
        profile = lock.profile
        method = str(scope.get("method", "")).upper()
        outer_root = scope.get("root_path", "")
        context = GuardContext(
            resolve=lambda: self._resolve(scope, method, outer_root),
            request_id=_request_id(scope, lock.options.request_id_header),
        )

        held: Message | None = None  # The start of the response. It waits for the first part of the body.
        started = False  # True when the start went to the client.
        refused = False  # True when the guard sent its own 403.
        written = 0
        counts: bool | None = None  # Whether the size of the body is counted. Not known before the routing.
        limit: int | None = None  # The size that no write may pass, or None to stop no write.

        async def refuse() -> None:
            """Answers 403 with an empty body. After the start of the response, only the connection can close."""
            nonlocal refused
            if started:
                assert context.violation is not None
                raise GuardViolationError(context.violation)
            refused = True
            await send({"type": "http.response.start", "status": 403, "headers": [(b"content-length", b"0")]})
            await send({"type": "http.response.body", "body": b""})

        def decide_counting() -> None:
            """
            The size is not needed when limits are off, or when the profile has no size limit for this
            endpoint and the mode is not Learn. Only a request that blocks limits stops a write. The others
            report the size when they have finished.
            """
            nonlocal counts, limit
            counts = False
            endpoint = context.endpoint
            if endpoint is None or not lock.options.check_limits:
                return

            mode = effective_mode(settings.mode, context.mode)
            known = profile.limit_of(endpoint, _RESPONSE_SIZE_LIMIT)
            if mode is GuardMode.OFF or (known is None and mode is not GuardMode.LEARN):
                return

            counts = True
            if mode is GuardMode.ENFORCE and settings.enforce_limits:
                limit = known

        async def guarded_send(message: Message) -> None:
            nonlocal held, started, written
            if refused:
                return

            kind = message["type"]
            if kind == "http.response.start":
                # A response that has started cannot become a 403 any more. So the start waits for the first
                # part of the body: the endpoint has done most of its work by then.
                held = message
                return

            # The guard has blocked an access of this request, and the app caught the exception.
            if context.violation is not None:
                await refuse()
                return

            if kind == "http.response.body":
                if counts is None:
                    decide_counting()

                if counts:
                    total = written + len(message.get("body", b""))
                    if limit is not None and total > limit:
                        try:
                            guard.check(ResourceAccess.response_size(total))
                        except GuardViolationError:
                            await refuse()
                            return
                    written = total

            if not started and held is not None:
                started = True
                await send(held)
            await send(message)

        with guard.use_context(context):
            try:
                await self.app(scope, receive, guarded_send)

                if counts and not refused:
                    guard.check(ResourceAccess.response_size(written))
            except Exception:
                if context.violation is None:
                    raise
                # The guard blocked an access. The exception may be wrapped by other code.
                if started:
                    raise
            finally:
                endpoint = context.endpoint
                if endpoint is not None and effective_mode(settings.mode, context.mode) is GuardMode.LEARN:
                    profile.add_endpoint(endpoint)

            if refused:
                return

            if context.violation is not None:
                await refuse()
            elif held is not None and not started:
                # The app gave a start and no body.
                await send(held)

    async def _websocket(self, scope: Scope, receive: Receive, send: Send) -> None:
        """A blocked access of a WebSocket handler raises in the handler, and the connection closes."""
        lock = self.lock
        outer_root = scope.get("root_path", "")
        context = GuardContext(
            resolve=lambda: self._resolve(scope, WEBSOCKET, outer_root),
            request_id=_request_id(scope, lock.options.request_id_header),
        )

        with lock.guard.use_context(context):
            try:
                await self.app(scope, receive, send)
            finally:
                endpoint = context.endpoint
                if endpoint is not None and effective_mode(lock.settings.mode, context.mode) is GuardMode.LEARN:
                    lock.profile.add_endpoint(endpoint)

    def _resolve(self, scope: Scope, method: str, outer_root: str) -> tuple[str, GuardMode | None] | None:
        """
        Returns the key of the endpoint and its own mode, or None while the routing has not chosen a route.
        The routing writes the route into the scope that the middleware holds.
        """
        route = scope.get("route")
        endpoint = scope.get("endpoint")
        if route is None and endpoint is None:
            return None

        if route is None:
            # An older Starlette does not name the route. The endpoint names it as well.
            route = self._route_of(scope.get("app"), endpoint)
            if route is None:
                return None

        # A mounted app with routes of its own, in which no route took the request.
        if getattr(route, "endpoint", None) is None and getattr(route, "routes", None):
            return None

        # The path fits the route and the method does not: the answer is a 405, and no endpoint runs.
        methods = getattr(route, "methods", None)
        if methods and method != WEBSOCKET and method not in methods:
            return None

        template = self._template(scope, route, outer_root)
        if template is None:
            return None

        key = f"{method} {template}"
        return key, self.lock.options.endpoint_modes.get(key) or getattr(endpoint, MODE_ATTRIBUTE, None)

    def _template(self, scope: Scope, route: Any, outer_root: str) -> str | None:
        templates = self._templates.get(id(route))
        if templates is None:
            templates = self._read_templates(scope.get("app")).get(id(route))

        if templates is not None:
            if len(templates) == 1:
                return templates[0]

            # The same route is in the app more than once, for example a router that is included with two
            # prefixes. The path of the request says which one it is.
            path = _full_path(scope, outer_root)
            for template in templates:
                if _matches(template, path):
                    return template
            return templates[0]

        # The app is not one with the routes of Starlette, or the route is new. The scope still has the
        # path of the route. A mount with a parameter gives its value here and not its name.
        own = getattr(route, "path", None)
        if not isinstance(own, str):
            return None
        mount = str(scope.get("root_path", ""))[len(outer_root) :]
        return own if getattr(route, "endpoint", None) is None else mount + own

    def _read_templates(self, app: Any) -> dict[int, list[str]]:
        """Reads the templates of all routes again. Routes can be added while the app runs."""
        templates: dict[int, list[str]] = {}
        if app is not None:
            for entry in iter_routes(app):
                known = templates.setdefault(id(entry.route), [])
                if entry.template not in known:
                    known.append(entry.template)

        with self._templates_lock:
            self._templates = templates
        return templates

    def _route_of(self, app: Any, endpoint: Any) -> Any:
        if app is None:
            return None
        for entry in iter_routes(app):
            if entry.endpoint is endpoint:
                return entry.route
        return None


def _full_path(scope: Scope, outer_root: str) -> str:
    """The path of the request from the root of the app, also inside a mount."""
    path = str(scope.get("path", ""))
    root = str(scope.get("root_path", ""))
    if root and path.startswith(root):
        return path[len(outer_root) :]
    return root[len(outer_root) :] + path


def _matches(template: str, path: str) -> bool:
    pattern = _patterns.get(template)
    if pattern is None:
        # A parameter takes one part of the path, or the rest of it with the type `path`.
        parts = re.split(r"(\{[^{}]*\})", template)
        text = "".join(
            (".+" if part.endswith(":path}") else "[^/]+") if part.startswith("{") else re.escape(part)
            for part in parts
        )
        pattern = _patterns[template] = re.compile(text + r"/?\Z")
    return pattern.match(path) is not None


_patterns: dict[str, re.Pattern[str]] = {}


def _request_id(scope: Scope, header: str | None) -> str | None:
    if header is None:
        return None

    name = header.lower().encode("latin-1")
    for key, value in scope.get("headers") or ():
        if key.lower() == name:
            # The client chose the value, and it goes into the log.
            text = _REQUEST_ID_CHARACTERS.sub("", value.decode("latin-1"))[:64]
            return text or None
    return None


def find_unprofiled(app: Any, lock: BehaviorLock) -> list[str]:
    """Returns the keys of the endpoints of the app that the profile of the guard does not have."""
    return lock.find_unprofiled(endpoint_keys(app))


__all__ = [
    "BehaviorLockMiddleware",
    "RouteEntry",
    "endpoint_keys",
    "find_unprofiled",
    "guard_mode",
    "iter_routes",
]
