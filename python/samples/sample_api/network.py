"""The hosts that the sample calls do not exist. So the sample has a network that answers by itself."""

from __future__ import annotations

import httpcore
import httpx


class StubNetwork(httpx.AsyncHTTPTransport):
    """
    A transport of httpx whose connection pool answers 200 without a network. It is the real transport class,
    so the guard checks its requests like those of every other client. `calls` has what was really sent.
    """

    def __init__(self) -> None:
        super().__init__()
        self.calls: list[str] = []
        self._pool = _StubPool(self.calls)  # type: ignore[assignment]


class _StubPool:
    def __init__(self, calls: list[str]) -> None:
        self._calls = calls

    async def handle_async_request(self, request: httpcore.Request) -> httpcore.Response:
        url = request.url
        port = "" if url.port is None else f":{url.port}"
        self._calls.append(f"{request.method.decode()} {url.scheme.decode()}://{url.host.decode()}{port}")
        return httpcore.Response(200, headers=[(b"content-type", b"application/json")], content=b"{}")

    async def aclose(self) -> None:
        pass

    async def __aenter__(self) -> _StubPool:
        return self

    async def __aexit__(self, *error: object) -> None:
        pass
