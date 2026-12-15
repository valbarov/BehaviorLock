from __future__ import annotations

import json
from pathlib import Path

import pytest

from behaviorlock import (
    CURRENT_FORMAT,
    EndpointProfile,
    ProfileFileError,
    ProfileFileKind,
    ResourceAccess,
    read_profile,
    write_profile,
)


@pytest.fixture
def path(tmp_path: Path) -> Path:
    return tmp_path / "behavior.lock.json"


@pytest.mark.parametrize(
    ("content", "problem"),
    [
        # Python 3.13 and later give the place of the comma, older versions the place after it.
        ('{ "GET /a": [ "sql: SELECT 1", ] }', "it is not valid JSON at line 1, position 3"),
        ('{ "GET /a": [ "sql: SELECT 1" ] } { }', "it is not valid JSON at line 1, position 35"),
        ('{ "GET /a": [ NaN ] }', "it is not valid JSON: 'NaN' is not a JSON value"),
        ('{ "GET /a": [ "sql: SELECT 1" ] } // why', "it is not valid JSON at line 1, position 35"),
        ("", "the file is empty"),
        (" \r\n ", "the file is empty"),
        ('[ "sql: SELECT 1" ]', "the file must be a JSON object with a list of entries for each endpoint"),
        (
            "42",
            "the file must be a JSON object with a list of entries for each endpoint, "
            'like { "GET /products": [ "sql: SELECT * FROM Products" ] }, but it is a number',
        ),
        ('{ "GET /a": [ 1 ] }', "each entry of 'GET /a' must be a string, but entry 1 is a number"),
        ('{ "GET /a": [ "sql: SELECT 1", true ] }', "each entry of 'GET /a' must be a string, but entry 2 is true"),
        ('{ "GET /a": [ "sql: SELECT 1", null ] }', "each entry of 'GET /a' must be a string, but entry 2 is null"),
        ('{ "GET /a": [ [ "sql: SELECT 1" ] ] }', "each entry of 'GET /a' must be a string, but entry 1 is a list"),
        ('{ "GET /a": [ { "sql": "SELECT 1" } ] }', "must be a string, but entry 1 is an object"),
        ('{ "GET /a": null }', "the value of 'GET /a' must be a list of strings, but it is null"),
        ('{ "GET /a": "sql: SELECT 1" }', "the value of 'GET /a' must be a list of strings, but it is a string"),
        ('{ "GET /a": { "sql": "SELECT 1" } }', "the value of 'GET /a' must be a list of strings, but it is an object"),
        ('{ "GET /a": [ "sql SELECT 1" ] }', "the entry 'sql SELECT 1' of 'GET /a' does not have the form 'kind: key'"),
        ('{ "GET /a": [ ": SELECT 1" ] }', "does not have the form 'kind: key'"),
        ('{ "GET /a": [ "" ] }', "the entry '' of 'GET /a' does not have the form 'kind: key'"),
        ('{ "GET /a": [], "GET /a": [] }', "the key 'GET /a' is in the file twice"),
        ('{ "$format": [ "two" ] }', 'the key $format must have one whole number of 1 or more, like [ "2" ]'),
        ('{ "$format": [ "0" ] }', "the key $format must have one whole number"),
        ('{ "$format": [ "2", "3" ] }', "the key $format must have one whole number"),
        ('{ "$format": [] }', "the key $format must have one whole number"),
        ('{ "$format": [ "\u0662" ] }', "the key $format must have one whole number"),
        ('{ "$format": 2 }', "the value of '$format' must be a list of strings, but it is a number"),
    ],
)
def test_a_file_that_is_not_a_profile_gives_an_error_with_its_path_and_the_problem(
    path: Path, content: str, problem: str
) -> None:
    path.write_text(content, encoding="utf-8")

    with pytest.raises(ProfileFileError) as error:
        read_profile(path)

    message = str(error.value)
    assert message.startswith(f"BehaviorLock cannot read the profile file '{path}': ")
    assert problem in message
    assert message.endswith("Correct the file, or delete it and record the profile again in Learn mode")


def test_the_place_of_a_json_error_counts_lines_and_positions_from_1(path: Path) -> None:
    path.write_text('{\n  "GET /a": [\n    "sql: SELECT 1"\n  }\n}\n', encoding="utf-8")

    with pytest.raises(ProfileFileError, match="it is not valid JSON at line 4, position 3: ") as error:
        read_profile(path)

    assert isinstance(error.value.__cause__, json.JSONDecodeError)


def test_a_file_that_is_not_utf_8_gives_an_error(path: Path) -> None:
    path.write_bytes('{ "GET /caf\u00e9": [] }'.encode("latin-1"))

    with pytest.raises(ProfileFileError, match="the text is not valid UTF-8"):
        read_profile(path)


def test_the_approved_file_and_the_pending_file_have_their_own_name_and_advice(path: Path) -> None:
    path.write_text("[]", encoding="utf-8")

    with pytest.raises(ProfileFileError) as approved:
        read_profile(path, ProfileFileKind.APPROVED)
    with pytest.raises(ProfileFileError) as pending:
        read_profile(path, ProfileFileKind.PENDING)

    assert str(approved.value).startswith(f"BehaviorLock cannot read the approved file '{path}': ")
    assert str(approved.value).endswith(
        'Correct the file. It has the format of the profile: { "GET /products": [ "sql: SELECT * FROM Products" ] }'
    )
    assert str(pending.value).startswith(f"BehaviorLock cannot read the pending file '{path}': ")
    assert str(pending.value).endswith("Correct the file, or delete it. The guard then writes a new one")


def test_a_missing_file_gives_no_profile(path: Path) -> None:
    assert read_profile(path) is None


def test_a_file_with_a_byte_order_mark_is_read(path: Path) -> None:
    path.write_text('{ "GET /a": [ "sql: SELECT 1" ] }', encoding="utf-8-sig")
    assert path.read_bytes()[0] == 0xEF

    profile = read_profile(path)

    assert profile is not None
    assert profile.is_allowed("GET /a", ResourceAccess.sql("SELECT 1"))


def test_an_entry_of_an_unknown_kind_is_kept_and_allows_nothing_else(path: Path) -> None:
    path.write_text(
        '{ "GET /a": [ "file: read /etc/passwd", "sql: SELECT 1", "rows: up to many from SELECT 1" ] }',
        encoding="utf-8",
    )

    profile = read_profile(path)

    assert profile is not None
    assert profile.to_dict()["GET /a"] == ["file: read /etc/passwd", "rows: up to many from SELECT 1", "sql: SELECT 1"]
    assert profile.is_allowed("GET /a", ResourceAccess.sql("SELECT 1"))
    assert not profile.is_allowed("GET /a", ResourceAccess.rows("SELECT 1", 1))


def test_a_saved_profile_has_the_format_first_and_reads_it_back(path: Path) -> None:
    recording = EndpointProfile()
    recording.allow("GET /a", ResourceAccess.sql("SELECT 1"))
    recording.add_endpoint("$not-a-reserved-key")
    recording.add_database("postgresql")

    write_profile(path, recording)

    text = path.read_bytes().decode("utf-8")
    assert text == (
        '{\n  "$format": [\n    "2"\n  ],\n  "$database": [\n    "postgresql"\n  ],\n'
        '  "$not-a-reserved-key": [],\n  "GET /a": [\n    "sql: SELECT 1"\n  ]\n}\n'
    )

    loaded = read_profile(path)
    assert loaded is not None
    assert loaded.format == CURRENT_FORMAT == 2
    assert loaded.endpoint_count == 2
    assert loaded.databases == ["postgresql"]
    assert not loaded.contains_endpoint("$format")
    assert not loaded.contains_endpoint("$database")

    # A second save gives the same file, so the key gives no diff.
    write_profile(path, loaded)
    assert path.read_bytes().decode("utf-8") == text
    assert [item.name for item in path.parent.iterdir()] == [path.name]


def test_a_saved_profile_keeps_each_character(path: Path) -> None:
    shape = "SELECT \"N\u00e4me\" FROM T WHERE a = '\U0001f600' -- \ud83d \x00 \u2028 \\ \t\r\n"
    recording = EndpointProfile()
    recording.allow("GET /\u00e4", ResourceAccess.sql(shape))

    write_profile(path, recording)

    text = path.read_bytes().decode("utf-8")
    assert "N\u00e4me" in text  # Letters outside ASCII stay readable.
    assert "\\ud83d" in text  # Half of a surrogate pair cannot be UTF-8.
    loaded = read_profile(path)
    assert loaded is not None
    assert loaded.is_allowed("GET /\u00e4", ResourceAccess.sql(shape))


def test_a_new_file_gets_its_folder(tmp_path: Path) -> None:
    path = tmp_path / "profiles" / "api" / "behavior.lock.json"

    write_profile(path, EndpointProfile())

    assert path.read_text(encoding="utf-8") == '{\n  "$format": [\n    "2"\n  ]\n}\n'


def test_a_file_without_the_key_has_the_format_of_version_0_3_0(path: Path) -> None:
    path.write_text('{ "$database": [ "Npgsql" ], "GET /a": [ "sql: SELECT 1" ] }', encoding="utf-8")

    profile = read_profile(path)

    assert profile is not None
    assert profile.format == 1
    assert profile.is_allowed("GET /a", ResourceAccess.sql("SELECT 1"))


@pytest.mark.parametrize(
    ("content", "file_format"),
    [
        ("{}", None),
        ('{ "$database": [ "Npgsql" ] }', None),
        ('{ "$format": [ "2" ] }', 2),
        ('{ "$format": [ "7" ], "GET /a": [] }', 7),
    ],
)
def test_a_file_without_endpoints_has_a_format_only_when_it_says_it(
    path: Path, content: str, file_format: int | None
) -> None:
    path.write_text(content, encoding="utf-8")

    profile = read_profile(path)

    assert profile is not None
    assert profile.format == file_format


def test_the_keys_of_the_pending_file_are_no_endpoints(path: Path) -> None:
    path.write_text(
        '{ "$format": [ "9" ], "$dropped": [ null, "GET /a: 3 accesses" ], "GET /a": [ "sql: SELECT 1" ] }',
        encoding="utf-8",
    )

    profile = read_profile(path, ProfileFileKind.PENDING)

    assert profile is not None
    assert profile.to_dict() == {"GET /a": ["sql: SELECT 1"]}
    assert profile.format == 9
