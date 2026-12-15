"""
Runs the cases of spec/cases/sql-shapes.json. Every implementation of BehaviorLock runs the same file, so
they all give the same SQL shapes. See spec/sql-shapes.md for the format of a case.
"""

from __future__ import annotations

import json
from pathlib import Path
from typing import Any

import pytest

from behaviorlock import CommandShapes, DialectRules, ParameterStyle, SqlDialect, normalize

KNOWN_FORMAT = 1
KNOWN_FIELDS = {
    "group",
    "name",
    "dialects",
    "style",
    "sql",
    "parameters",
    "statements",
    "limit_key",
    "differs_from",
    "same_as",
}

PATH = Path(__file__).resolve().parents[2] / "spec" / "cases" / "sql-shapes.json"


def load() -> list[dict[str, Any]]:
    file = json.loads(PATH.read_text(encoding="utf-8"))
    assert set(file) == {"format", "about", "cases"}
    assert file["format"] == KNOWN_FORMAT, (
        f"The file has the format {file['format']}, and this test knows {KNOWN_FORMAT}."
    )
    return file["cases"]  # type: ignore[no-any-return]


CASES = load()


def shapes_of(case: dict[str, Any], sql: str, dialect: SqlDialect) -> CommandShapes:
    rules = DialectRules.of(dialect, ParameterStyle(case.get("style", "ado")))
    if "parameters" not in case:
        return CommandShapes.create(sql, rules, has_parameters=True)

    # An empty list is a command without parameters. The driver then sends the text as it is.
    names = case["parameters"]
    return CommandShapes.create(sql, rules, has_parameters=bool(names)).with_parameters(sql, names)


def statements_of(case: dict[str, Any], sql: str, dialect: SqlDialect) -> list[str]:
    return [access.key for access in shapes_of(case, sql, dialect).statements]


@pytest.mark.parametrize("index", range(len(CASES)), ids=lambda index: f"{index} {CASES[index]['name']}")
def test_a_shared_case_gives_its_statements(index: int) -> None:
    case = CASES[index]
    # A field with a wrong name must not pass.
    assert set(case) <= KNOWN_FIELDS, set(case) - KNOWN_FIELDS
    assert case["dialects"] and case["statements"]

    for dialect in map(SqlDialect, case["dialects"]):
        shapes = shapes_of(case, case["sql"], dialect)
        statements = [access.key for access in shapes.statements]
        assert statements == case["statements"]

        if "parameters" not in case:
            # Without parameters the case is also a case for the public function.
            assert list(normalize(case["sql"], dialect, ParameterStyle(case.get("style", "ado")))) == statements

        # One statement is a sql access. Each statement of several is a sql-batch access.
        kind = "sql" if len(statements) == 1 else "sql-batch"
        assert all(access.kind == kind for access in shapes.statements)

        # The limits of a command have one key for all its statements.
        assert (len(statements) > 1) == ("limit_key" in case)
        limit_key = f"from {case.get('limit_key', statements[0])}"
        assert shapes.rows.key == limit_key
        assert shapes.affected.key == limit_key

        if "differs_from" in case:
            assert statements_of(case, case["differs_from"], dialect) != statements
        if "same_as" in case:
            assert statements_of(case, case["same_as"], dialect) == statements


def test_the_file_has_cases_for_each_dialect_and_each_style() -> None:
    assert {dialect for case in CASES for dialect in case["dialects"]} == {dialect.value for dialect in SqlDialect}
    assert {case.get("style", "ado") for case in CASES} == {style.value for style in ParameterStyle}
