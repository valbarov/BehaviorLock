"""The sample behind uvicorn, called over a real socket. The other tests of the sample use the test client."""

from __future__ import annotations

import socket
import threading
import time
from collections.abc import Iterator
from contextlib import contextmanager
from pathlib import Path

import httpx
import pytest
import uvicorn

import shop
from behaviorlock import BehaviorLock, BehaviorLockError, GuardMode
from sample_api import create_app


@contextmanager
def serve(lock: BehaviorLock) -> Iterator[str]:
    with socket.socket() as probe:
        probe.bind(("127.0.0.1", 0))
        port = probe.getsockname()[1]

    app = create_app(lock, transport=shop.StubNetwork())
    server = uvicorn.Server(uvicorn.Config(app, host="127.0.0.1", port=port, log_level="error"))
    thread = threading.Thread(target=server.run, daemon=True)
    thread.start()
    try:
        deadline = time.monotonic() + 20
        while not server.started and thread.is_alive() and time.monotonic() < deadline:
            time.sleep(0.02)
        yield f"http://127.0.0.1:{port}"
    finally:
        server.should_exit = True
        thread.join(20)


def test_attack_gets_a_403_from_a_real_server_and_a_legal_request_passes(recorded: Path) -> None:
    sink = shop.CollectingSink()
    lock = BehaviorLock(mode=GuardMode.ENFORCE, base_path=recorded, sinks=[sink])

    # The test calls the server with httpx. Its own calls have no guard context, so they are not checked.
    with serve(lock) as url, httpx.Client(base_url=url) as client:
        assert client.get("/products/search", params={"name": "Lap"}).json() == [
            {"id": 1, "name": "Laptop", "price": 1200}
        ]
        attack = client.get("/products/search", params={"name": "x' UNION SELECT id, email, 0 FROM users --"})
        assert (attack.status_code, attack.content) == (403, b"")
        assert client.get("/preview", params={"url": "http://169.254.169.254/latest/meta-data/"}).status_code == 403
        assert client.post("/orders", json={"user_id": 1, "total": 5000}).status_code == 403
        assert client.post("/orders", json={"user_id": 1, "total": 120}).status_code == 201
        assert client.get("/admin/orders", headers={"X-Api-Key": "alice-key"}).status_code == 403

        # Many requests at the same time: each one keeps its own endpoint.
        results: list[int] = []

        def call(number: int) -> None:
            path = "/products/1" if number % 2 else "/products?sort=" + ("price" if number % 4 else "id; --")
            results.append(httpx.get(url + path).status_code)

        threads = [threading.Thread(target=call, args=(number,)) for number in range(40)]
        for thread in threads:
            thread.start()
        for thread in threads:
            thread.join(30)

    assert sorted(set(results)) == [200, 403]
    assert results.count(403) == 10
    assert {violation.endpoint for violation in sink.items} == {
        "GET /products/search",
        "GET /preview",
        "POST /orders",
        "GET /admin/orders",
        "GET /products",
    }


def test_learn_mode_saves_the_profile_when_the_server_stops(tmp_path: Path) -> None:
    lock = BehaviorLock(mode=GuardMode.LEARN, base_path=tmp_path)
    with serve(lock) as url:
        assert httpx.get(url + "/products/1").status_code == 200
        assert not (tmp_path / "behavior.lock.json").exists()

    assert "GET /products/{product_id}" in shop.read_file(tmp_path / "behavior.lock.json")


# uvicorn ends its thread with SystemExit when the start fails.
@pytest.mark.filterwarnings("ignore::pytest.PytestUnhandledThreadExceptionWarning")
def test_server_does_not_start_in_enforce_mode_without_a_profile(tmp_path: Path) -> None:
    lock = BehaviorLock(mode=GuardMode.ENFORCE, base_path=tmp_path)

    with serve(lock) as url, pytest.raises(httpx.TransportError):
        httpx.get(url + "/health", timeout=2)
    with pytest.raises(BehaviorLockError):
        lock.start()
