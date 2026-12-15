from __future__ import annotations

import time

import pytest

import behaviorlock._commands as commands
from behaviorlock import (
    AccessGuard,
    DialectRules,
    EndpointProfile,
    GuardContext,
    GuardMode,
    GuardViolation,
    GuardViolationError,
    LiveSettings,
    ParameterStyle,
    ResourceAccess,
    SqlCommandGuard,
    SqlDialect,
    normalize,
)
from behaviorlock._text import fold, is_letter, is_name_char, is_white_space, trim

GET = "GET /products"
QMARK = DialectRules.of(SqlDialect.STANDARD, ParameterStyle.QMARK)
PYFORMAT = DialectRules.of(SqlDialect.POSTGRESQL, ParameterStyle.PYFORMAT)
NAMED = DialectRules.of(SqlDialect.POSTGRESQL, ParameterStyle.NAMED)


class CollectingSink:
    def __init__(self) -> None:
        self.items: list[GuardViolation] = []

    def report(self, violation: GuardViolation) -> None:
        self.items.append(violation)


class Setup:
    def __init__(self, mode: GuardMode, *, cache: int = 1000, check_limits: bool = True) -> None:
        self.profile = EndpointProfile()
        self.sink = CollectingSink()
        self.settings = LiveSettings(mode)
        self.guard = AccessGuard(self.profile, self.settings, [self.sink])
        self.commands = SqlCommandGuard(self.guard, shape_cache_size=cache, check_limits=check_limits)


@pytest.fixture
def normalized(monkeypatch: pytest.MonkeyPatch) -> list[str]:
    """The texts that the normalizer got."""
    texts: list[str] = []
    real = commands.normalize_with_names

    def counting(sql: str, rules: DialectRules, *, has_parameters: bool) -> tuple[tuple[str, ...], tuple[str, ...]]:
        texts.append(sql)
        return real(sql, rules, has_parameters=has_parameters)

    monkeypatch.setattr(commands, "normalize_with_names", counting)
    return texts


def test_a_command_is_recorded_and_then_enforced() -> None:
    setup = Setup(GuardMode.LEARN)
    with setup.guard.use_context(GuardContext(GET)):
        shapes = setup.commands.check("SELECT * FROM T WHERE Id IN (?, ?)", QMARK, has_parameters=True)
        setup.commands.check_rows(shapes, 42)
        setup.commands.check_affected(shapes, -1)  # Not known for a SELECT.
        batch = setup.commands.check("UPDATE T SET A = ?; DELETE FROM U", QMARK, has_parameters=True)
        setup.commands.check_affected(batch, 3)

    assert setup.profile.to_dict()[GET] == [
        "affected: up to 10 from UPDATE T SET A = ?; DELETE FROM U",
        "rows: up to 100 from SELECT * FROM T WHERE Id IN (?)",
        "sql-batch: DELETE FROM U",
        "sql-batch: UPDATE T SET A = ?",
        "sql: SELECT * FROM T WHERE Id IN (?)",
    ]

    setup.settings.mode = GuardMode.ENFORCE
    with setup.guard.use_context(GuardContext(GET)):
        shapes = setup.commands.check("SELECT * FROM T WHERE Id IN (?, ?, ?)", QMARK, has_parameters=True)
        setup.commands.check_rows(shapes, 100)
        with pytest.raises(GuardViolationError):
            setup.commands.check_rows(shapes, 101)
        with pytest.raises(GuardViolationError):
            setup.commands.check("SELECT * FROM T WHERE Id IN (?, 1)", QMARK, has_parameters=True)
        with pytest.raises(GuardViolationError) as error:
            # A statement that is added to a legal query, here one that the endpoint runs in another command.
            setup.commands.check("SELECT * FROM T WHERE Id IN (?); DELETE FROM U", QMARK, has_parameters=True)

    assert error.value.violation.access == ResourceAccess.sql_batch("SELECT * FROM T WHERE Id IN (?)")
    assert error.value.violation.hint is not None


def test_the_limits_can_be_off() -> None:
    setup = Setup(GuardMode.LEARN, check_limits=False)
    with setup.guard.use_context(GuardContext(GET)):
        shapes = setup.commands.check("DELETE FROM T", QMARK, has_parameters=False)
        setup.commands.check_rows(shapes, 5)
        setup.commands.check_affected(shapes, 5)

    assert setup.profile.to_dict()[GET] == ["sql: DELETE FROM T"]


def test_a_command_that_is_a_name() -> None:
    setup = Setup(GuardMode.LEARN)
    with setup.guard.use_context(GuardContext(GET)):
        shapes = setup.commands.check_name("procedure", " dbo.GetOrders ")
        setup.commands.check_rows(shapes, 3)

    assert setup.profile.to_dict()[GET] == [
        "rows: up to 10 from procedure dbo.GetOrders",
        "sql: procedure dbo.GetOrders",
    ]


def test_percent_parameters_count_only_when_the_driver_reads_them() -> None:
    setup = Setup(GuardMode.LEARN)
    sql = "SELECT * FROM T WHERE A IN (%s, %s)"
    with setup.guard.use_context(GuardContext(GET)):
        setup.commands.check(sql, PYFORMAT, has_parameters=True)
        setup.commands.check(sql, PYFORMAT, has_parameters=False)
        setup.commands.check(sql, PYFORMAT, has_parameters=True)

    assert setup.profile.to_dict()[GET] == [
        "sql: SELECT * FROM T WHERE A IN (%s, %s)",
        "sql: SELECT * FROM T WHERE A IN (?)",
    ]


def test_the_names_are_compared_for_each_command() -> None:
    setup = Setup(GuardMode.LEARN)
    sql = "SELECT * FROM T WHERE A = :a AND B = :B"
    with setup.guard.use_context(GuardContext(GET)):
        setup.commands.check(sql, NAMED, has_parameters=True, parameter_names=["A", ":b"])
        setup.commands.check(sql, NAMED, has_parameters=True, parameter_names=["a"])
        setup.commands.check(sql, NAMED, has_parameters=True, parameter_names=iter(["a", "b", "c"]))

    assert setup.profile.to_dict()[GET] == [
        "sql: SELECT * FROM T WHERE A = :a AND B = :B",
        "sql: SELECT * FROM T WHERE A = ? AND B = ?",
    ]


# The cache of the command texts.


def test_a_command_text_is_normalized_once(normalized: list[str]) -> None:
    setup = Setup(GuardMode.LEARN)
    with setup.guard.use_context(GuardContext(GET)):
        for _ in range(3):
            setup.commands.check("SELECT * FROM T WHERE Id = ?", QMARK, has_parameters=True)

    assert normalized == ["SELECT * FROM T WHERE Id = ?"]


def test_another_text_with_the_same_shape_is_normalized_too(normalized: list[str]) -> None:
    setup = Setup(GuardMode.LEARN)
    with setup.guard.use_context(GuardContext(GET)):
        setup.commands.check("SELECT * FROM T WHERE Id = 1", QMARK, has_parameters=True)
        setup.commands.check("SELECT * FROM T WHERE Id = 2", QMARK, has_parameters=True)

    assert len(normalized) == 2


def test_the_same_text_for_other_rules_is_normalized_too(normalized: list[str]) -> None:
    setup = Setup(GuardMode.LEARN)
    with setup.guard.use_context(GuardContext(GET)):
        setup.commands.check("SELECT ?", QMARK, has_parameters=True)
        setup.commands.check("SELECT ?", PYFORMAT, has_parameters=True)
        setup.commands.check("SELECT ?", PYFORMAT, has_parameters=False)
        setup.commands.check(
            "SELECT ?", DialectRules.of(SqlDialect.STANDARD, ParameterStyle.QMARK), has_parameters=True
        )

    assert len(normalized) == 3


def test_a_known_text_is_still_checked_for_each_endpoint_and_reported_each_time() -> None:
    setup = Setup(GuardMode.LEARN)
    with setup.guard.use_context(GuardContext(GET)):
        setup.commands.check("SELECT 1", QMARK, has_parameters=True)

    setup.settings.mode = GuardMode.AUDIT
    with setup.guard.use_context(GuardContext("GET /other")):
        setup.commands.check("SELECT 1", QMARK, has_parameters=True)
        setup.commands.check("SELECT 1", QMARK, has_parameters=True)

    assert [item.endpoint for item in setup.sink.items] == ["GET /other", "GET /other"]


def test_a_blocked_command_is_not_kept(normalized: list[str]) -> None:
    setup = Setup(GuardMode.ENFORCE)
    with setup.guard.use_context(GuardContext(GET)):
        for _ in range(2):
            with pytest.raises(GuardViolationError):
                setup.commands.check("SELECT 1", QMARK, has_parameters=True)

    assert len(normalized) == 2


def test_a_full_cache_starts_again_from_empty(normalized: list[str]) -> None:
    setup = Setup(GuardMode.LEARN, cache=2)
    with setup.guard.use_context(GuardContext(GET)):
        for text in ("SELECT 1", "SELECT 2", "SELECT 1", "SELECT 3", "SELECT 1"):
            setup.commands.check(text, QMARK, has_parameters=True)

    assert normalized == ["SELECT 1", "SELECT 2", "SELECT 3", "SELECT 1"]


def test_a_very_long_text_is_not_kept(normalized: list[str]) -> None:
    setup = Setup(GuardMode.LEARN)
    text = "SELECT 1 -- " + "x" * 20_000
    with setup.guard.use_context(GuardContext(GET)):
        setup.commands.check(text, QMARK, has_parameters=True)
        setup.commands.check(text, QMARK, has_parameters=True)

    assert len(normalized) == 2


def test_size_zero_turns_the_cache_off(normalized: list[str]) -> None:
    setup = Setup(GuardMode.LEARN, cache=0)
    with setup.guard.use_context(GuardContext(GET)):
        setup.commands.check("SELECT 1", QMARK, has_parameters=True)
        setup.commands.check("SELECT 1", QMARK, has_parameters=True)

    assert len(normalized) == 2


# The rules of the dialects and the styles.


@pytest.mark.parametrize(
    ("paramstyle", "style"),
    [
        ("qmark", ParameterStyle.QMARK),
        ("format", ParameterStyle.PYFORMAT),
        ("pyformat", ParameterStyle.PYFORMAT),
        ("numeric_dollar", ParameterStyle.NUMERIC_DOLLAR),
        ("named", ParameterStyle.NAMED),
        ("numeric", ParameterStyle.NAMED),
    ],
)
def test_the_style_of_a_driver(paramstyle: str, style: ParameterStyle) -> None:
    assert ParameterStyle.of_driver(paramstyle) is style


def test_an_unknown_style_of_a_driver_is_an_error() -> None:
    with pytest.raises(ValueError, match="does not know the parameter style 'ado'"):
        ParameterStyle.of_driver("ado")


def test_the_rules_of_a_dialect_and_a_style_are_one_object() -> None:
    assert DialectRules.of(SqlDialect.MYSQL, ParameterStyle.PYFORMAT) is DialectRules.of(
        SqlDialect.MYSQL, ParameterStyle.PYFORMAT
    )
    assert DialectRules.of(SqlDialect.MYSQL) is DialectRules.of(SqlDialect.MYSQL, ParameterStyle.ADO)


def test_the_marks_of_the_scanner_in_a_command_are_no_parameters() -> None:
    assert normalize("SELECT (\x01, \x01), \x0212", SqlDialect.STANDARD) == ("SELECT (\ufffd, \ufffd), \ufffd?",)


def test_many_rows_take_little_time() -> None:
    rows = ", ".join("(%s::VARCHAR, %s::INTEGER)" for _ in range(5000))
    broken = ", ".join("(%s::VARCHAR, %s::INTEGER" for _ in range(5000))
    start = time.perf_counter()

    assert normalize(f"INSERT INTO T (A, B) VALUES {rows}", SqlDialect.POSTGRESQL, ParameterStyle.PYFORMAT) == (
        "INSERT INTO T (A, B) VALUES (?::VARCHAR, ?::INTEGER)",
    )
    normalize(f"INSERT INTO T (A, B) VALUES {broken}", SqlDialect.POSTGRESQL, ParameterStyle.PYFORMAT)
    normalize("SELECT " + "(" * 20000, SqlDialect.POSTGRESQL, ParameterStyle.PYFORMAT)
    normalize("SELECT %s::" + "a " * 20000, SqlDialect.POSTGRESQL, ParameterStyle.PYFORMAT)

    assert time.perf_counter() - start < 5


# The characters. The specification has these classes, and the methods of `str` differ from them.


def test_white_space() -> None:
    assert all(is_white_space(c) for c in " \t\n\v\f\r\x85\xa0\u2003\u2028\u2029\u3000")
    assert not any(is_white_space(c) for c in "\x1c\x1d\x1e\x1f\u200b\ufeff\x00a")
    assert trim("\u3000\t a b \x85\n") == "a b"
    assert trim("\x1f a \x1f") == "\x1f a \x1f"
    assert trim(" \t ") == ""


def test_letters_and_name_characters() -> None:
    assert all(is_letter(c) for c in "aZ\u00e4\u0416\u4e2d\u02b0")
    assert not any(is_letter(c) for c in "1_\u00b2\u0661\U00010400\U0001f600")
    assert all(is_name_char(c) for c in "aZ9_\u00e4\u0661\uff11")
    assert not any(is_name_char(c) for c in "\u00b2\u00bd\u2460$-\U00010400\U0001d7ce")


def test_names_are_compared_one_character_at_a_time() -> None:
    assert fold("Stra\u00dfe") == "STRA\u00dfE"  # Not STRASSE.
    assert fold("\u00e4\u0436i") == "\u00c4\u0416I"
    assert fold("\ufb01") == "\ufb01"  # The ligature "fi" would be two characters.
