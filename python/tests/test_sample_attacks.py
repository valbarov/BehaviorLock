"""Each attack on the sample runs with the guard off, to show the harm, and in Enforce mode, to show the stop."""

from __future__ import annotations

import os
from pathlib import Path

import pytest
from sqlalchemy import text

import shop
from behaviorlock import GuardMode
from shop import ATTACKS, LEGAL_REQUESTS, open_shop

OFF, AUDIT, ENFORCE = GuardMode.OFF, GuardMode.AUDIT, GuardMode.ENFORCE


@pytest.mark.parametrize("name", ATTACKS)
def test_attack_is_blocked_and_reported_in_enforce_mode(recorded: Path, name: str) -> None:
    attack = ATTACKS[name]
    with open_shop(ENFORCE, recorded, products=attack.products) as app:
        response = attack.send(app.client)

    assert response.status_code == 403
    assert response.content == b""
    assert app.violations, "no violation was reported"
    assert all(violation.endpoint == attack.endpoint for violation in app.violations)
    assert app.violations[-1].blocked


@pytest.mark.parametrize("name", ATTACKS)
def test_attack_is_reported_but_not_blocked_in_audit_mode(recorded: Path, name: str) -> None:
    attack = ATTACKS[name]
    # The stacked statement ends in an error of the sqlite3 driver, which runs one statement for each call.
    with open_shop(AUDIT, recorded, products=attack.products, server_errors=False) as app:
        response = attack.send(app.client)

    assert response.status_code != 403
    assert app.violations
    assert not any(violation.blocked for violation in app.violations)
    assert {violation.endpoint for violation in app.violations} == {attack.endpoint}


@pytest.mark.parametrize("name", LEGAL_REQUESTS)
def test_legal_request_passes_in_enforce_mode(recorded: Path, name: str) -> None:
    with open_shop(ENFORCE, recorded) as app:
        response = LEGAL_REQUESTS[name](app.client)

    assert response.status_code < 400
    assert app.violations == []


def test_all_legal_requests_pass_in_one_run_of_the_app(recorded: Path) -> None:
    with open_shop(ENFORCE, recorded) as app:
        for name, send in LEGAL_REQUESTS.items():
            assert send(app.client).status_code < 400, name

    assert app.violations == []


# ---- The harm of each attack, with the guard off and in Enforce mode ----


def test_union_injection_leaks_user_emails_only_without_the_guard(recorded: Path) -> None:
    with open_shop(OFF, recorded) as app:
        assert "alice@example.com" in ATTACKS[shop.UNION_READ].send(app.client).text
    with open_shop(ENFORCE, recorded) as app:
        assert "alice@example.com" not in ATTACKS[shop.UNION_READ].send(app.client).text


def test_stacked_statement_is_stopped_by_the_guard_before_the_driver(recorded: Path) -> None:
    # The sqlite3 driver refuses a second statement by itself, so here the harm is an error of the server.
    # Other drivers run it. The guard stops it before any driver sees it.
    with open_shop(OFF, recorded) as app, pytest.raises(Exception, match="one statement at a time"):
        ATTACKS[shop.STACKED_DELETE].send(app.client)

    with open_shop(ENFORCE, recorded) as app:
        assert ATTACKS[shop.STACKED_DELETE].send(app.client).status_code == 403
        assert [str(violation.access) for violation in app.violations] == [
            "sql-batch: SELECT id, name, price FROM products WHERE name LIKE ?"
        ]
        assert LEGAL_REQUESTS["login"](app.client).status_code == 200


def test_login_without_the_password_works_only_without_the_guard(recorded: Path) -> None:
    with open_shop(OFF, recorded) as app:
        assert ATTACKS[shop.LOGIN_BYPASS].send(app.client).json() == {"display_name": "Alice"}
    with open_shop(ENFORCE, recorded) as app:
        assert ATTACKS[shop.LOGIN_BYPASS].send(app.client).status_code == 403


def test_blind_injection_leaks_one_bit_per_request_only_without_the_guard(recorded: Path) -> None:
    # The order of the result says whether a user has an email with this start.
    with open_shop(OFF, recorded) as app:
        assert app.client.get(shop.blind_order_by_url("alice")).json()[0]["name"] == "Laptop"
        assert app.client.get(shop.blind_order_by_url("zed")).json()[0]["name"] == "Phone"
    with open_shop(ENFORCE, recorded) as app:
        assert app.client.get(shop.blind_order_by_url("alice")).status_code == 403
        assert app.client.get(shop.blind_order_by_url("zed")).status_code == 403


def test_mass_assignment_makes_an_admin_only_without_the_guard(recorded: Path) -> None:
    with open_shop(OFF, recorded) as app:
        assert ATTACKS[shop.MASS_ASSIGNMENT].send(app.client).status_code == 204
        assert _is_admin(app, 1)

    with open_shop(ENFORCE, recorded) as app:
        assert ATTACKS[shop.MASS_ASSIGNMENT].send(app.client).status_code == 403
        assert not _is_admin(app, 1)
        # The legal change of the same request was not saved either.
        assert LEGAL_REQUESTS["login"](app.client).json() == {"display_name": "Alice"}


def test_delete_bug_removes_every_order_only_without_the_guard(recorded: Path) -> None:
    with open_shop(OFF, recorded) as app:
        assert ATTACKS[shop.DELETE_ALL_BUG].send(app.client).status_code == 204
        assert app.client.get("/orders/1").status_code == 404
    with open_shop(ENFORCE, recorded) as app:
        assert ATTACKS[shop.DELETE_ALL_BUG].send(app.client).status_code == 403
        assert app.client.get("/orders/1").status_code == 200


def test_debug_switch_leaks_passwords_only_without_the_guard(recorded: Path) -> None:
    with open_shop(OFF, recorded) as app:
        assert "correct-horse" in ATTACKS[shop.DEBUG_SWITCH].send(app.client).text
    with open_shop(ENFORCE, recorded) as app:
        assert "correct-horse" not in ATTACKS[shop.DEBUG_SWITCH].send(app.client).text


@pytest.mark.parametrize(
    ("name", "call"),
    [
        (shop.SSRF_METADATA, "GET http://169.254.169.254"),
        (shop.SSRF_OTHER_PORT, "GET https://hooks.example.com:8443"),
        (shop.EXFILTRATION, "POST https://stats.evil.example"),
    ],
)
def test_unknown_host_is_called_only_without_the_guard(recorded: Path, name: str, call: str) -> None:
    with open_shop(OFF, recorded) as app:
        ATTACKS[name].send(app.client)
        assert call in app.network.calls
    with open_shop(ENFORCE, recorded) as app:
        assert ATTACKS[name].send(app.client).status_code == 403
        assert app.network.calls == []


def test_wildcard_returns_every_product_only_without_the_guard(recorded: Path) -> None:
    attack = ATTACKS[shop.WILDCARD_DUMP]
    with open_shop(OFF, recorded, products=attack.products) as app:
        assert len(attack.send(app.client).json()) == 12
    with open_shop(ENFORCE, recorded, products=attack.products) as app:
        assert attack.send(app.client).status_code == 403
        assert [str(violation.access) for violation in app.violations] == [
            "rows: up to 10 from SELECT id, name, price FROM products WHERE name LIKE ?"
        ]
        # The read stopped at the first row over the limit of 1 row. A report has the number rounded up.
        assert attack.send(app.client).content == b""


def test_a_normal_user_reads_the_orders_of_all_users_only_without_the_guard(recorded: Path) -> None:
    with open_shop(OFF, recorded) as app:
        assert len(ATTACKS[shop.USER_AS_ADMIN].send(app.client).json()) == 2
    with open_shop(ENFORCE, recorded) as app:
        assert ATTACKS[shop.USER_AS_ADMIN].send(app.client).status_code == 403
        assert [str(violation.access) for violation in app.violations] == ["caller: signed in, no role"]


def _is_admin(app: shop.Shop, user_id: int) -> bool:
    """Reads the column from the database of the app, not through the API."""

    async def read() -> bool:
        async with app.engine.connect() as connection:
            row = await connection.execute(text("SELECT is_admin FROM users WHERE id = :id"), {"id": user_id})
            return bool(row.scalar_one())

    return bool(app.client.portal.call(read))  # type: ignore[union-attr]


# ---- What the guard does not stop. These tests keep the limits visible. ----


def test_reading_another_users_order_is_not_detected(recorded: Path) -> None:
    # IDOR: the order of another user has the same SQL shape and the same kind of caller as a legal read.
    with open_shop(ENFORCE, recorded) as app:
        response = app.client.get("/orders/2")

    assert response.json()["user_id"] == 2
    assert app.violations == []


def test_injection_that_keeps_the_shape_is_not_detected_while_the_result_is_small(recorded: Path) -> None:
    # A wildcard in a LIKE value changes the result, but not the statement. The shop has two products, and
    # one legal search returned one row, so the limit is 1 row: the guard sees the attack here only because
    # the shop is so small. With a limit of 10 rows it would pass.
    with open_shop(ENFORCE, recorded) as app:
        response = app.client.get("/products/search?name=" + shop.quote("Lap%"))

    assert response.status_code == 200
    assert app.violations == []


# ---- The profile of the sample in the repository ----

SAMPLE_PROFILE = Path(__file__).parent.parent / "samples" / "sample_api" / "behavior.lock.json"


def test_the_profile_of_the_sample_in_the_repository_is_the_recorded_one(recorded: Path) -> None:
    """
    The profile next to the sample is what the legal requests record. A difference means that the behavior
    of an endpoint changed. Look at the difference, and write the file again with
    BEHAVIORLOCK_UPDATE_SAMPLE_PROFILE=1.
    """
    fresh = (recorded / "behavior.lock.json").read_text(encoding="utf-8")
    if os.environ.get("BEHAVIORLOCK_UPDATE_SAMPLE_PROFILE") == "1":
        SAMPLE_PROFILE.write_text(fresh, encoding="utf-8", newline="\n")

    stored = shop.read_file(SAMPLE_PROFILE)
    recorded_now = shop.read_file(recorded / "behavior.lock.json")
    # Another version of SQLAlchemy can write other SQL. Then only the endpoints are compared.
    if stored["$database"] == recorded_now["$database"]:
        assert recorded_now == stored
    else:
        assert sorted(recorded_now) == sorted(stored)
