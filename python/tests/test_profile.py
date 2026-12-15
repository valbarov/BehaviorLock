from __future__ import annotations

import pytest

from behaviorlock import EndpointProfile, ResourceAccess
from behaviorlock._access import MAX_LIMIT

GET = "GET /products"
KNOWN = ResourceAccess.sql("SELECT * FROM Products")


def test_an_access_must_be_in_the_profile_word_for_word() -> None:
    profile = EndpointProfile()
    profile.allow(GET, KNOWN)

    assert profile.is_allowed(GET, KNOWN)
    assert not profile.is_allowed(GET, ResourceAccess.sql("SELECT * FROM products"))
    assert not profile.is_allowed(GET, ResourceAccess.sql_batch("SELECT * FROM Products"))
    assert not profile.is_allowed("POST /products", KNOWN)


def test_a_limit_allows_every_number_up_to_it() -> None:
    profile = EndpointProfile()
    profile.allow(GET, ResourceAccess.rows("SELECT ?", 100))

    assert profile.is_allowed(GET, ResourceAccess.rows("SELECT ?", 0))
    assert profile.is_allowed(GET, ResourceAccess.rows("SELECT ?", 100))
    assert not profile.is_allowed(GET, ResourceAccess.rows("SELECT ?", 101))
    assert not profile.is_allowed(GET, ResourceAccess.affected("SELECT ?", 1))
    assert not profile.is_allowed(GET, ResourceAccess.rows("SELECT 1", 1))
    assert profile.limit_of(GET, ResourceAccess.rows("SELECT ?", 0)) == 100
    assert profile.limit_of(GET, ResourceAccess.affected("SELECT ?", 0)) is None


def test_a_limit_only_goes_up() -> None:
    profile = EndpointProfile()
    profile.allow(GET, ResourceAccess.rows("SELECT ?", 100))
    profile.allow(GET, ResourceAccess.rows("SELECT ?", 10))

    assert profile.to_dict() == {GET: ["rows: up to 100 from SELECT ?"]}
    assert profile.access_count == 1


def test_the_entries_of_a_file_give_accesses_and_limits() -> None:
    profile = EndpointProfile(
        {
            GET: [
                "sql: SELECT * FROM Products",
                "rows: up to 10 from SELECT * FROM Products",
                "rows: up to 100 from SELECT * FROM Products",
                # A command that is not normalized can have line breaks.
                "rows: up to 1 from SELECT 'a\nb'",
                # Not a limit: the number is too high, so it is an entry that matches nothing.
                f"rows: up to {MAX_LIMIT + 1} from SELECT 1",
                "new-kind: something",
            ],
            "GET /empty": [],
        }
    )

    assert profile.endpoint_count == 2
    assert profile.contains_endpoint("GET /empty")
    assert profile.is_allowed(GET, KNOWN)
    assert profile.is_allowed(GET, ResourceAccess.rows("SELECT * FROM Products", 100))
    assert profile.is_allowed(GET, ResourceAccess.rows("SELECT 'a\nb'", 1))
    assert not profile.is_allowed(GET, ResourceAccess.rows("SELECT 1", 1))
    assert not profile.has_entry_like(GET, ResourceAccess.rows("SELECT 1", 1))
    assert profile.is_allowed(GET, ResourceAccess("new-kind", "something"))


def test_an_entry_to_compare_with() -> None:
    profile = EndpointProfile()
    profile.allow(GET, ResourceAccess.caller(signed_in=False))
    profile.allow(GET, ResourceAccess.rows("SELECT ?", 10))

    assert profile.has_entry_like(GET, ResourceAccess.caller(signed_in=True))
    assert profile.has_entry_like(GET, ResourceAccess.rows("SELECT ?", 5000))
    assert not profile.has_entry_like(GET, ResourceAccess.rows("SELECT 1", 1))
    assert not profile.has_entry_like(GET, ResourceAccess.http("GET", "https://example.com"))
    assert not profile.has_entry_like("GET /other", ResourceAccess.caller(signed_in=True))


def test_the_copy_is_sorted_by_utf_16_code_units() -> None:
    profile = EndpointProfile()
    # U+FF5E sorts after U+1F600 in UTF-16, and before it by code point.
    for endpoint in ("GET /\uff5e", "GET /\U0001f600", "GET /b", "GET /B", "GET /a"):
        profile.add_endpoint(endpoint)
    profile.allow("GET /a", ResourceAccess.sql("b"))
    profile.allow("GET /a", ResourceAccess.sql("B"))
    profile.allow("GET /a", ResourceAccess.rows("x", 1))

    copy = profile.to_dict()

    assert list(copy) == ["GET /B", "GET /a", "GET /b", "GET /\U0001f600", "GET /\uff5e"]
    assert copy["GET /a"] == ["rows: up to 1 from x", "sql: B", "sql: b"]


def test_merge_keeps_the_higher_limit() -> None:
    profile = EndpointProfile({GET: ["sql: a", "rows: up to 10 from a"]})
    other = EndpointProfile({GET: ["sql: b", "rows: up to 100 from a"], "GET /new": []})

    profile.merge(other)

    assert profile.to_dict() == {"GET /new": [], GET: ["rows: up to 100 from a", "sql: a", "sql: b"]}


def test_the_databases_are_sorted() -> None:
    profile = EndpointProfile()
    profile.add_database("sqlserver")
    profile.add_database("postgresql")
    profile.add_database("sqlserver")

    assert profile.databases == ["postgresql", "sqlserver"]


@pytest.mark.parametrize(
    ("number", "rounded"),
    [(-5, 0), (0, 0), (1, 1), (2, 10), (10, 10), (11, 100), (100, 100), (101, 1000), (10**18, 10**18)],
)
def test_a_limit_is_rounded_up_to_a_power_of_ten(number: int, rounded: int) -> None:
    assert ResourceAccess.rows("SELECT ?", number).rounded_up().up_to == rounded


def test_the_highest_limit_is_the_highest_64_bit_number() -> None:
    assert ResourceAccess.rows("SELECT ?", 10**18 + 1).rounded_up().up_to == MAX_LIMIT
    assert ResourceAccess.rows("SELECT ?", MAX_LIMIT).rounded_up().up_to == MAX_LIMIT


def test_an_access_that_is_no_limit_is_not_rounded() -> None:
    assert KNOWN.rounded_up() is KNOWN


def test_the_text_of_an_access() -> None:
    assert str(KNOWN) == "sql: SELECT * FROM Products"
    assert str(ResourceAccess.sql_batch("DELETE FROM T")) == "sql-batch: DELETE FROM T"
    assert str(ResourceAccess.http("GET", "https://api.example.com")) == "http: GET https://api.example.com"
    assert str(ResourceAccess.rows("SELECT ?", 100)) == "rows: up to 100 from SELECT ?"
    assert str(ResourceAccess.affected("DELETE FROM T", 1)) == "affected: up to 1 from DELETE FROM T"
    assert str(ResourceAccess.response_size(1000)) == "response: up to 1000 bytes"


def test_the_caller() -> None:
    assert ResourceAccess.caller(signed_in=False, roles=["admin"]).key == "anonymous"
    assert ResourceAccess.caller(signed_in=True).key == "signed in, no role"
    assert ResourceAccess.caller(signed_in=True, roles=["support", "admin", "admin"]).key == (
        "signed in, role admin, role support"
    )
    assert (
        ResourceAccess.caller(
            signed_in=True, claims=[("scope", "orders.write orders.read"), ("scope", "orders.read"), ("plan", "pro")]
        ).key
        == "signed in, no role, plan pro, scope orders.read, scope orders.write"
    )
    assert ResourceAccess.caller(signed_in=True, roles=["admin"], claims=[("scope", " ")]).key == (
        "signed in, role admin"
    )
    assert ResourceAccess.caller(signed_in=True).only_checked_when_recorded
    assert ResourceAccess.rows("SELECT ?", 1).only_checked_when_recorded
    assert not KNOWN.only_checked_when_recorded
