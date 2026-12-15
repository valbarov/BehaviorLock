"""What the tests of the sample share: the legal requests, the attacks, and a network that answers without one."""

from __future__ import annotations

from collections.abc import Callable, Iterator
from contextlib import contextmanager
from dataclasses import dataclass
from pathlib import Path
from typing import Any
from urllib.parse import quote

import httpx
from fastapi.testclient import TestClient
from sqlalchemy.ext.asyncio import AsyncEngine

from behaviorlock import BehaviorLock, GuardMode, GuardViolation
from sample_api import ADMIN_KEY, USER_KEY, create_app
from sample_api.db import create_engine
from sample_api.network import StubNetwork


class CollectingSink:
    def __init__(self) -> None:
        self.items: list[GuardViolation] = []

    def report(self, violation: GuardViolation) -> None:
        self.items.append(violation)


@dataclass
class Shop:
    client: TestClient
    lock: BehaviorLock
    network: StubNetwork
    sink: CollectingSink
    engine: AsyncEngine

    @property
    def violations(self) -> list[GuardViolation]:
        return self.sink.items


@contextmanager
def open_shop(
    mode: GuardMode, folder: Path, *, products: int = 2, server_errors: bool = True, **options: Any
) -> Iterator[Shop]:
    """
    Runs the sample with its guard in this mode. The profile is in the folder. Without `server_errors`, an
    exception of the app is a 500 response and not an exception of the test.
    """
    sink = CollectingSink()
    network = StubNetwork()
    lock = BehaviorLock(mode=mode, base_path=folder, sinks=[sink], **options)
    engine = create_engine()
    app = create_app(lock, engine=engine, transport=network, products=products)
    with TestClient(app, raise_server_exceptions=server_errors) as client:
        yield Shop(client, lock, network, sink, engine)


Send = Callable[[TestClient], httpx.Response]

LEGAL_REQUESTS: dict[str, Send] = {
    "health": lambda client: client.get("/health"),
    "get product": lambda client: client.get("/products/1"),
    "create product": lambda client: client.post("/products", json={"name": "Tablet", "price": 300}),
    "search products": lambda client: client.get("/products/search?name=Lap"),
    # Two legal sort orders give two SQL shapes, so each one needs its own request.
    "list products by price": lambda client: client.get("/products?sort=price"),
    "list products by name": lambda client: client.get("/products?sort=name"),
    "login": lambda client: client.post("/login", json={"email": "alice@example.com", "password": "correct-horse"}),
    "rename user": lambda client: client.patch("/users/1", json={"display_name": "Alice B"}),
    "get order": lambda client: client.get("/orders/1"),
    "delete order": lambda client: client.delete("/orders/2"),
    "place order": lambda client: client.post("/orders", json={"user_id": 1, "total": 120}),
    "preview webhook": lambda client: client.get("/preview?url=https://hooks.example.com/ping"),
    # The caller is part of the profile: only an admin calls this endpoint.
    "admin lists orders": lambda client: client.get("/admin/orders", headers={"X-Api-Key": ADMIN_KEY}),
}


def record_profile(folder: Path, **options: Any) -> Path:
    """Records the profile of the sample with the legal requests. Returns the profile file."""
    with open_shop(GuardMode.LEARN, folder, **options) as shop:
        for name, send in LEGAL_REQUESTS.items():
            response = send(shop.client)
            assert response.status_code < 400, f"{name}: {response.status_code} {response.text}"
    return folder / "behavior.lock.json"


@dataclass(frozen=True)
class Attack:
    endpoint: str
    send: Send
    products: int = 2
    """The number of products that the shop needs for this attack."""


METADATA_URL = "http://169.254.169.254/latest/meta-data/"

UNION_READ = "sql injection: UNION reads another table"
STACKED_DELETE = "sql injection: stacked DELETE statement"
LOGIN_BYPASS = "sql injection: login without the password"
BLIND_ORDER_BY = "sql injection: blind, through ORDER BY"
MASS_ASSIGNMENT = "mass assignment: client sets is_admin"
DELETE_ALL_BUG = "bug: DELETE /orders/0 removes every order"
DEBUG_SWITCH = "forgotten debug switch: dumps the users table"
SSRF_METADATA = "ssrf: cloud metadata address"
SSRF_OTHER_PORT = "ssrf: other port on a legal host"
EXFILTRATION = "compromised dependency: copies an order to a foreign host"
WILDCARD_DUMP = "sql injection that keeps the shape: a wildcard returns every product"
USER_AS_ADMIN = "broken authorization: a normal user calls an admin endpoint"


def blind_order_by_url(email_prefix: str) -> str:
    return "/products?sort=" + quote(
        f"CASE WHEN (SELECT COUNT(*) FROM users WHERE email LIKE '{email_prefix}%') > 0 THEN name ELSE price END"
    )


ATTACKS: dict[str, Attack] = {
    UNION_READ: Attack(
        "GET /products/search",
        lambda client: client.get("/products/search?name=" + quote("x' UNION SELECT id, email, 0 FROM users --")),
    ),
    STACKED_DELETE: Attack(
        "GET /products/search",
        lambda client: client.get("/products/search?name=" + quote("x'; DELETE FROM users; --")),
    ),
    LOGIN_BYPASS: Attack(
        "POST /login",
        lambda client: client.post("/login", json={"email": "alice@example.com' --", "password": "wrong"}),
    ),
    BLIND_ORDER_BY: Attack("GET /products", lambda client: client.get(blind_order_by_url("alice"))),
    MASS_ASSIGNMENT: Attack(
        "PATCH /users/{user_id}",
        lambda client: client.patch("/users/1", json={"display_name": "Al", "is_admin": True}),
    ),
    DELETE_ALL_BUG: Attack("DELETE /orders/{order_id}", lambda client: client.delete("/orders/0")),
    DEBUG_SWITCH: Attack("GET /orders/{order_id}", lambda client: client.get("/orders/1?debug=true")),
    SSRF_METADATA: Attack("GET /preview", lambda client: client.get("/preview?url=" + quote(METADATA_URL))),
    SSRF_OTHER_PORT: Attack(
        "GET /preview", lambda client: client.get("/preview?url=" + quote("https://hooks.example.com:8443/ping"))
    ),
    EXFILTRATION: Attack("POST /orders", lambda client: client.post("/orders", json={"user_id": 1, "total": 5000})),
    # The statement has the legal shape. Only the number of rows shows the attack, so the shop needs more
    # products than a legal search returns.
    WILDCARD_DUMP: Attack(
        "GET /products/search", lambda client: client.get("/products/search?name=" + quote("%")), products=12
    ),
    USER_AS_ADMIN: Attack(
        "GET /admin/orders", lambda client: client.get("/admin/orders", headers={"X-Api-Key": USER_KEY})
    ),
}


def write_profile(folder: Path, entries: dict[str, list[str]], name: str = "behavior.lock.json", **keys: Any) -> Path:
    """Writes a profile file by hand: the endpoints with their entries, and the `$` keys as keyword arguments."""
    import json

    content: dict[str, list[str]] = {"$format": ["2"]}
    content.update({f"${key}": value for key, value in keys.items()})
    content.update(entries)
    path = folder / name
    path.write_text(json.dumps(content, indent=2), encoding="utf-8")
    return path


def read_file(path: Path) -> dict[str, list[str]]:
    import json

    result: dict[str, list[str]] = json.loads(path.read_text(encoding="utf-8"))
    return result
