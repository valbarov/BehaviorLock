"""
Checks the outbound HTTP calls of the process: httpx, httpx2, urllib3 (so also requests) and aiohttp.

The check is a patch of the class that sends a request, so it also sees a client that a package creates by
itself, and each redirect hop. A hop that the guard blocks is never sent. A client with another transport
class is not seen, for example `httpx.MockTransport` and `httpx.ASGITransport`.
"""

from __future__ import annotations

import functools
import importlib
import importlib.util
import threading
import weakref
from typing import Any

from ._access import ResourceAccess
from ._guard import AccessGuard
from ._sinks import logger

_DEFAULT_PORTS = {"http": 80, "https": 443, "ws": 80, "wss": 443}
_MARK = "__behaviorlock_patch__"

# The guards that check the calls. A guard leaves the set when nothing else holds it.
_guards: weakref.WeakSet[AccessGuard] = weakref.WeakSet()
_lock = threading.Lock()
_patched: set[str] = set()


def guard_http_clients(guard: AccessGuard) -> None:
    """Makes this guard check the outbound calls. `BehaviorLock.start` calls it."""
    with _lock:
        _guards.add(guard)
        for name, patch in _PATCHES.items():
            if name in _patched or importlib.util.find_spec(name) is None:
                continue
            try:
                patch(importlib.import_module(name))
            except Exception:
                # A later version of the client can change the class. Then its calls pass without a check,
                # so say it loudly.
                logger.exception(
                    "BehaviorLock cannot check the outbound calls of '%s': the client does not have the "
                    "class or the method that the guard needs. Its calls are not checked",
                    name,
                )
            _patched.add(name)


def forget(guard: AccessGuard) -> None:
    """Stops the checks of this guard. The patches stay: without a guard they do nothing."""
    with _lock:
        _guards.discard(guard)


def authority(scheme: str, host: str, port: int | None) -> str:
    """
    The target of a call as it is in the profile: the scheme and the host in lower case, and the port only
    when it is not the default port of the scheme. An IPv6 address is in brackets.
    """
    scheme = scheme.lower()
    host = host.lower()
    if ":" in host and not host.startswith("["):
        host = f"[{host}]"
    if port is None or port == _DEFAULT_PORTS.get(scheme):
        return f"{scheme}://{host}"
    return f"{scheme}://{host}:{port}"


def check_call(method: str, scheme: str, host: str, port: int | None) -> None:
    """Checks one outbound call with every guard that is active. Call it from the patch of another client."""
    if not _guards:
        return

    access: ResourceAccess | None = None
    for guard in tuple(_guards):
        if guard.is_active:
            if access is None:
                access = ResourceAccess.http(method.upper(), authority(scheme, host, port))
            guard.check(access)


def _text(value: Any) -> str:
    return value.decode("ascii", "replace") if isinstance(value, (bytes, bytearray)) else str(value)


def _patch_httpx(module: Any) -> None:
    sync_send = module.HTTPTransport.handle_request
    async_send = module.AsyncHTTPTransport.handle_async_request

    def check(request: Any) -> None:
        url = request.url
        # The host in its ASCII form, so that two hosts that look the same have two entries.
        check_call(request.method, url.scheme, _text(url.raw_host), url.port)

    @functools.wraps(sync_send)
    def handle_request(self: Any, request: Any) -> Any:
        check(request)
        return sync_send(self, request)

    @functools.wraps(async_send)
    async def handle_async_request(self: Any, request: Any) -> Any:
        check(request)
        return await async_send(self, request)

    setattr(handle_request, _MARK, True)
    setattr(handle_async_request, _MARK, True)
    module.HTTPTransport.handle_request = handle_request
    module.AsyncHTTPTransport.handle_async_request = handle_async_request


def _patch_urllib3(module: Any) -> None:
    pool_class = importlib.import_module("urllib3.connectionpool").HTTPConnectionPool
    parse_url = importlib.import_module("urllib3.util").parse_url
    urlopen = pool_class.urlopen

    @functools.wraps(urlopen)
    def guarded(self: Any, method: str, url: str, *args: Any, **kwargs: Any) -> Any:
        scheme, host, port = self.scheme, self.host, self.port
        # A plain HTTP call through a proxy has the proxy as the host of the pool, and the full URL here.
        if isinstance(url, str) and "://" in url.split("/", 1)[0] + "//":
            parsed = parse_url(url)
            if parsed.scheme and parsed.host:
                scheme, host, port = parsed.scheme, parsed.host, parsed.port
        check_call(method, scheme, host, port)
        return urlopen(self, method, url, *args, **kwargs)

    setattr(guarded, _MARK, True)
    pool_class.urlopen = guarded


def _patch_aiohttp(module: Any) -> None:
    connect = module.BaseConnector.connect

    @functools.wraps(connect)
    async def guarded(self: Any, req: Any, *args: Any, **kwargs: Any) -> Any:
        url = req.url
        check_call(req.method, url.scheme, url.raw_host or "", url.port)
        return await connect(self, req, *args, **kwargs)

    setattr(guarded, _MARK, True)
    module.BaseConnector.connect = guarded


_PATCHES = {
    "httpx": _patch_httpx,
    "httpx2": _patch_httpx,
    "urllib3": _patch_urllib3,
    "aiohttp": _patch_aiohttp,
}
