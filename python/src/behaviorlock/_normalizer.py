"""
Reduces a SQL command to the shapes of its statements. See spec/sql-shapes.md.

A small scanner, not a full SQL parser. Comments and quoted identifiers stay part of the shape, so an
injected comment also changes the shape.

The scanner must find the end of each string exactly where the database finds it. If it does not, it
replaces text by `?` that the database runs as code. Databases differ here, so the rules come from the
dialect. Where the rules of the database are not sure, the scanner reads the text both ways. When the two
ways differ, it does not normalize the command.
"""

from __future__ import annotations

import re
import unicodedata
from collections import Counter

from ._dialect import DialectRules, DollarDigits, ParameterStyle, Reads, SqlDialect
from ._text import fold, is_digit, is_letter, is_name_char, is_white_space, trim

# Marks a parameter while the statement is built. In the result it is '?', like a literal.
# Only lists of parameters are reduced to one placeholder, and the mark tells them from literals.
_PARAMETER = "\x01"

# Marks a whole number like 12 while the statement is built. Its digits follow the mark. In the result it
# is '?', like every literal. Only the rows of a multi-row insert use the digits; see _join_rows.
_NUMBER = "\x02"

_REPLACEMENT = "\ufffd"
_HEX_DIGITS = frozenset("0123456789abcdefABCDEF")

_PARAMETER_LIST = re.compile(r"\( ?\x01(?: ?, ?\x01)+ ?\)")
_PARAMETER_ROWS = re.compile(r"\(\x01\)(?: ?, ?\(\x01\))+")
_NUMBER_WITH_DIGITS = re.compile(r"\x02[0-9]+")

# One row of a multi-row insert: parameters, and then one whole number.
_ROW = r"\( ?\x01(?: ?, ?\x01)* ?, ?\x02[0-9]+ ?\)"
_ROW_PARTS = re.compile(r"\( ?(?P<row>\x01(?: ?, ?\x01)*) ?, ?\x02(?P<position>[0-9]+) ?\)")

# Two or more rows right after VALUES, and no row after them. _values_is_a_word checks the start of the word.
_VALUES = "[Vv][Aa][Ll][Uu][Ee][Ss]"
_NUMBERED_ROWS = re.compile(f"(?:(?<={_VALUES})|(?<={_VALUES} )){_ROW}(?: ?, ?{_ROW})+(?! ?,)")

# A parameter with a cast, like "$1::INTEGER", "%(at)s::TIMESTAMP WITHOUT TIME ZONE" or "$1::NUMERIC(10, 2)".
# At this point each literal is '?' already, so the numbers of a type are '?' too.
_WORD = "[A-Za-z_][A-Za-z0-9_]*"
_TYPE = rf"{_WORD}(?: {_WORD})*(?: ?\( ?\?(?: ?, ?\?)* ?\))?(?:\[\])*"
_ELEMENT = rf"\x01(?:::{_TYPE})?"

# A list of equal elements, and a list of equal rows of such elements. Only what is equal is taken out,
# so no other text ever leaves the shape.
_CAST_LIST = re.compile(rf"\( ?({_ELEMENT})(?: ?, ?\1)+ ?\)")
_CAST_ROWS = re.compile(rf"(\( ?{_ELEMENT}(?: ?, ?{_ELEMENT})* ?\))(?: ?, ?\1)+")

# The same row with casts, at the time when a whole number still has its digits:
# "(\x01::NUMERIC(\x0210, \x022), \x020)".
_TYPE_WITH_DIGITS = rf"{_WORD}(?: {_WORD})*(?: ?\( ?\x02[0-9]+(?: ?, ?\x02[0-9]+)* ?\))?(?:\[\])*"
_CAST_ELEMENT = rf"\x01(?:::{_TYPE_WITH_DIGITS})?"
_CAST_ROW = rf"\( ?{_CAST_ELEMENT}(?: ?, ?{_CAST_ELEMENT})* ?, ?\x02[0-9]+ ?\)"
_CAST_ROW_PARTS = re.compile(rf"\( ?(?P<row>{_CAST_ELEMENT}(?: ?, ?{_CAST_ELEMENT})*) ?, ?\x02(?P<position>[0-9]+) ?\)")
_CAST_NUMBERED_ROWS = re.compile(f"(?:(?<={_VALUES})|(?<={_VALUES} )){_CAST_ROW}(?: ?, ?{_CAST_ROW})+(?! ?,)")

# The parameters that a driver binds by their position. Every other parameter has a name or a number.
_POSITIONAL = frozenset({"?", "%s", "%b", "%t"})

_PLAIN_NAME = re.compile(r"[@:][A-Za-z_][A-Za-z0-9_]*\Z")


def normalize(
    sql: str,
    dialect: SqlDialect = SqlDialect.UNKNOWN,
    style: ParameterStyle = ParameterStyle.ADO,
    *,
    has_parameters: bool = True,
) -> tuple[str, ...]:
    """
    Splits a command into statements and reduces each one to its shape: the SQL text with all literals and
    parameters replaced by `?`. When the scanner cannot be sure where a string or a comment ends, it
    returns the whole command as it is, as one statement.

    This function does not know the parameters of the command. So a name like `@id` counts as a parameter
    wherever the driver could read it as one. The guard checks the names with the parameters of each command.

    `has_parameters` is for the style `pyformat`. Give false when the driver gets the command without
    parameters: it then sends the text as it is, and `%s` is no parameter.
    """
    statements, _ = normalize_with_names(sql, DialectRules.of(dialect, style), has_parameters=has_parameters)
    return statements


def as_it_is(sql: str) -> str:
    """
    The command without any change. It can only match a profile entry with the same text, and the same text
    does the same thing, however the database reads it.
    """
    return trim(sql.replace(_PARAMETER, _REPLACEMENT).replace(_NUMBER, _REPLACEMENT))


def normalize_with_names(
    sql: str, rules: DialectRules, *, has_parameters: bool
) -> tuple[tuple[str, ...], tuple[str, ...]]:
    """
    Like `normalize`, and also returns the names that are parameters only when the command has a parameter
    of that name. `has_parameters` says whether the driver got parameters with the command: only then it
    reads `%s` as a parameter.
    """
    # The marks have no meaning in SQL. In the input they must not look like a parameter or a number.
    if _PARAMETER in sql or _NUMBER in sql:
        sql = sql.replace(_PARAMETER, _REPLACEMENT).replace(_NUMBER, _REPLACEMENT)

    length = len(sql)
    prefixes = rules.parameter_prefixes

    # The statements with their marks, each with the index of its first parameter in the command, and the
    # parameters of the whole command in the order of their marks.
    statements: list[tuple[str, int]] = []
    parameters: list[str] = []
    names: list[str] = []
    current: list[str] = []
    first_parameter = 0
    i = 0

    while i < length:
        c = sql[i]
        following = sql[i + 1] if i + 1 < length else "\0"

        if c == ";":
            text = trim("".join(current))
            current.clear()
            if text:
                statements.append((text, first_parameter))
            first_parameter = len(parameters)
            i += 1

        elif is_white_space(c):
            if current and current[-1][-1] != " ":
                current.append(" ")
            i += 1

        elif c == "'":
            # String literal.
            quoted = _try_find_end_of_quoted(sql, i, "'", rules.backslash_escapes)
            if quoted is None:
                return (as_it_is(sql),), ()
            current.append("?")
            i = quoted

        elif c == '"':
            # Quoted identifier: keep as is. MySQL can read it as a string, so backslashes matter here too.
            quoted = _try_find_end_of_quoted(sql, i, '"', rules.backslash_escapes)
            if quoted is None:
                return (as_it_is(sql),), ()
            current.append(sql[i:quoted])
            i = quoted

        elif c == "`":
            # Quoted identifier of MySQL and SQLite: keep as is.
            end = _end_of_quoted(sql, i, "`", backslash_escapes=False)
            current.append(sql[i:end])
            i = end

        elif c == "[" and rules.bracket_names is not Reads.NO:
            # A name in SQL Server and SQLite: keep as is. A quote or "--" inside it is part of the name.
            # SQL Server reads "]]" as a ']' inside the name, and SQLite ends the name there.
            end = _end_of_quoted(sql, i, "]", backslash_escapes=False)
            if rules.bracket_names is Reads.YES:
                first_close = sql.find("]", i + 1)
                if end != (length if first_close < 0 else first_close + 1):
                    return (as_it_is(sql),), ()
                current.append(sql[i:end])
                i = end
            elif _changes_reading(sql[i:end]):
                # In other databases '[' is a normal character, and the text in it is read as usual.
                return (as_it_is(sql),), ()
            else:
                current.append(c)
                i += 1

        elif c == "-" and following == "-":
            end = _end_of_line(sql, i)
            current.append(sql[i:end])
            i = end

        elif c == "#" and rules.hash_comments is not Reads.NO:
            # A comment in MySQL, an operator or a part of a name in other databases.
            if rules.hash_comments is Reads.UNSURE:
                return (as_it_is(sql),), ()
            end = _end_of_line(sql, i)
            current.append(sql[i:end])
            i = end

        elif c == "/" and following == "*":
            plain = _end_of_comment(sql, i, nested=False)
            nested = _end_of_comment(sql, i, nested=True)
            if rules.nested_comments is Reads.UNSURE and plain != nested:
                return (as_it_is(sql),), ()
            end = nested if rules.nested_comments is Reads.YES else plain
            current.append(sql[i:end])
            i = end

        elif c == "$" and rules.dollar_quotes is not Reads.NO and (quote := _dollar_quote_length(sql, i)) > 0:
            # $$...$$ or $tag$...$tag$ is a string literal in PostgreSQL.
            if rules.dollar_quotes is Reads.UNSURE:
                return (as_it_is(sql),), ()
            close = sql.find(sql[i : i + quote], i + quote)
            i = length if close < 0 else close + quote
            current.append("?")

        elif is_digit(c):
            # Numeric literal. Letters directly after it are not part of it, so they stay in the shape.
            # A whole number keeps its digits after a mark until the statement is done.
            end = _end_of_number(sql, i)
            current.append(_NUMBER + sql[i:end] if end == _skip_digits(sql, i) else "?")
            i = end

        elif c in prefixes and is_name_char(following) and (i == 0 or sql[i - 1] not in "@:"):
            # Parameter: @name, and :name or $name where the drivers use them. Not @@variable and not a ::cast.
            # Npgsql also reads a '.' as part of the name, so @p.x is not the parameter p.
            i += 1
            start = i
            while i < length and (is_name_char(sql[i]) or (sql[i] == "." and rules.names_need_parameters)):
                i += 1
            if rules.names_need_parameters and c != "$":
                names.append(sql[start:i])
            parameters.append(sql[start - 1 : i])
            current.append(_PARAMETER)

        elif c == "$" and is_digit(following) and rules.dollar_digits is not DollarDigits.NAME:
            # $1: a parameter in PostgreSQL, money in SQL Server. Only the digits are part of it.
            start = i
            i = _skip_digits(sql, i + 1)
            if rules.dollar_digits is DollarDigits.PARAMETER:
                parameters.append(sql[start:i])
                current.append(_PARAMETER)
            else:
                current.append("?")

        elif c == "?" and rules.question_marks:
            # The driver binds a value to each '?', and it fails when their number is not the number of values.
            parameters.append(c)
            current.append(_PARAMETER)
            i += 1

        elif c == "%" and rules.percent_parameters:
            # "%%" is one percent sign for the driver. The two stay, so the second one starts no parameter.
            if following == "%":
                current.append("%%")
                i += 2
            elif has_parameters and (end := _end_of_percent_parameter(sql, i)) > 0:
                parameters.append(sql[i:end])
                current.append(_PARAMETER)
                i = end
            else:
                # Without parameters the driver sends the text as it is, and there '%' is an operator.
                current.append(c)
                i += 1

        elif is_letter(c) or c == "_":
            # Keyword or identifier. Digits inside it are kept, for example the alias "t0".
            # All these databases allow '$' inside a name, and there it starts no dollar quote and no parameter.
            end = i
            while end < length and (is_name_char(sql[end]) or sql[end] == "$"):
                end += 1
            current.append(sql[i:end])
            i = end

        else:
            current.append(c)
            i += 1

    text = trim("".join(current))
    if text:
        statements.append((text, first_parameter))

    shapes = tuple(_finish(text, first, parameters, names, rules) for text, first in statements)
    return shapes, _distinct(names)


def _distinct(names: list[str]) -> tuple[str, ...]:
    seen: set[str] = set()
    result = []
    for name in names:
        key = fold(name)
        if key not in seen:
            seen.add(key)
            result.append(name)
    return tuple(result)


def _changes_reading(text: str) -> bool:
    """Whether the text from `[` to its end is read in another way when it is a name."""
    return "'" in text or '"' in text or "`" in text or "--" in text or "/*" in text


def _try_find_end_of_quoted(sql: str, start: int, quote: str, backslash_escapes: Reads) -> int | None:
    """
    Finds the index after the closing quote. Returns None when the database could read the text in two
    ways that end at different places, for example 'a\\'.
    """
    end = _end_of_quoted(sql, start, quote, backslash_escapes=False)

    # Without a backslash both ways of reading are the same.
    if backslash_escapes is Reads.NO or sql.find("\\", start, end) < 0:
        return end

    escaped = _end_of_quoted(sql, start, quote, backslash_escapes=True)
    if backslash_escapes is Reads.UNSURE and escaped != end:
        return None

    return escaped


def _end_of_quoted(sql: str, start: int, quote: str, *, backslash_escapes: bool) -> int:
    """
    Returns the index after the closing quote. A doubled quote is an escaped quote.
    With backslash escapes, a backslash also escapes the character after it.
    """
    length = len(sql)
    i = start + 1
    while i < length:
        c = sql[i]
        if backslash_escapes and c == "\\":
            i += 2
        elif c == quote:
            if i + 1 < length and sql[i + 1] == quote:
                i += 2
            else:
                return i + 1
        else:
            i += 1

    return length


def _end_of_line(sql: str, start: int) -> int:
    line_end = sql.find("\n", start)
    return len(sql) if line_end < 0 else line_end


def _end_of_comment(sql: str, start: int, *, nested: bool) -> int:
    """Returns the index after the comment. A nested comment ends when every inner comment has ended."""
    length = len(sql)
    depth = 1
    i = start + 2
    while i + 1 < length:
        if sql[i] == "*" and sql[i + 1] == "/":
            i += 2
            depth -= 1
            if depth == 0:
                return i
        elif nested and sql[i] == "/" and sql[i + 1] == "*":
            depth += 1
            i += 2
        else:
            i += 1

    return length


def _dollar_quote_length(sql: str, start: int) -> int:
    """Returns the length of `$$` or `$tag$` at this index, or 0 when there is none."""
    length = len(sql)
    i = start + 1
    if i < length and (is_letter(sql[i]) or sql[i] == "_"):
        while i < length and is_name_char(sql[i]):
            i += 1

    return i - start + 1 if i < length and sql[i] == "$" else 0


def _end_of_number(sql: str, start: int) -> int:
    """Returns the index after a number such as 12, 1.5, 1e5, 1.5E-3 or 0x1F."""
    length = len(sql)
    i = start

    if sql[i] == "0" and i + 2 < length and sql[i + 1] in "xX" and sql[i + 2] in _HEX_DIGITS:
        i += 2
        while i < length and sql[i] in _HEX_DIGITS:
            i += 1
        return i

    i = _skip_digits(sql, i)
    if i < length and sql[i] == ".":
        i = _skip_digits(sql, i + 1)

    if i < length and sql[i] in "eE":
        exponent = i + 1
        if exponent < length and sql[exponent] in "+-":
            exponent += 1
        if exponent < length and is_digit(sql[exponent]):
            i = _skip_digits(sql, exponent)

    return i


def _skip_digits(sql: str, i: int) -> int:
    length = len(sql)
    while i < length and is_digit(sql[i]):
        i += 1
    return i


def _end_of_percent_parameter(sql: str, start: int) -> int:
    """
    Returns the index after `%s` or `%(name)s` at this index, or 0 when there is none. psycopg also takes
    `b` and `t` in the place of `s`. A driver that does not know them fails, so the command never runs.

    The name has only the characters of a name. A driver takes more, but then code like a query could be
    the "name" when the caller is wrong about what the driver reads. Other text stays in the shape as it is.
    """
    length = len(sql)
    i = start + 1
    if i < length and sql[i] == "(":
        close = i + 1
        while close < length and is_name_char(sql[close]):
            close += 1
        if close == i + 1 or close >= length or sql[close] != ")":
            return 0
        i = close + 1

    return i + 1 if i < length and sql[i] in "sbt" else 0


def _finish(text: str, first_parameter: int, parameters: list[str], names: list[str], rules: DialectRules) -> str:
    """Gives the shape of a statement that has its marks still in it."""
    if _NUMBER in text:
        original = text
        rows, join = (_CAST_NUMBERED_ROWS, _join_cast_rows) if rules.casts else (_NUMBERED_ROWS, _join_rows)
        text = rows.sub(lambda match: join(match, original, first_parameter, parameters, names), original)
        text = _NUMBER_WITH_DIGITS.sub("?", text)

    # "IN (@a, @b, @c)" and multi-row "VALUES (@a), (@b)" must not depend on the number of parameters.
    # Lists with a literal are kept: a literal can come from an attacker, who could add a value or a row.
    if rules.casts:
        text = _CAST_LIST.sub(r"(\1)", text)
        text = _CAST_ROWS.sub(r"\1", text)
    else:
        text = _PARAMETER_LIST.sub(f"({_PARAMETER})", text)
        text = _PARAMETER_ROWS.sub(f"({_PARAMETER})", text)

    return text.replace(_PARAMETER, "?")


def _join_rows(
    match: re.Match[str], statement: str, first_parameter: int, parameters: list[str], names: list[str]
) -> str:
    """
    Joins the rows of a multi-row insert of EF Core for SQL Server into one row, so the number of new rows
    does not change the shape. EF Core sends `MERGE [T] USING (VALUES (@p0, @p1, 0), (@p2, @p3, 1)) AS i ...`,
    and each row ends with its position as a number. Lists with a literal are kept as a rule, because an
    attacker who writes a literal could add a value or a row. So the rows are joined only when all of this
    holds:

    - The list follows `VALUES` directly and has two rows or more.
    - Each row has the same number of parameters and then one whole number, and the numbers are 0, 1, 2 and
      so on, in this order.
    - Each parameter is a plain name like `@p0` and is in the whole command only once. An injection into a
      position can write a row, but its parameters must then be names that the command has nowhere else.

    The joined row keeps the number of parameters and ends with the position `0`, as in `(?, ?, 0)`. A
    literal is always `?` in a shape, so no other text gives this row. Each name goes to `names`, so the
    shape counts only when the command has a parameter of each name. A name that the command does not have
    could be a variable of the database.
    """
    unchanged = match.group(0)
    if not _values_is_a_word(statement, match.start()):
        return unchanged

    rows = [(part.group("row"), part.group("position")) for part in _ROW_PARTS.finditer(unchanged)]
    width = rows[0][0].count(_PARAMETER)
    for index, (row, position) in enumerate(rows):
        if position != str(index) or row.count(_PARAMETER) != width:
            return unchanged

    first = first_parameter + statement.count(_PARAMETER, 0, match.start())
    row_names = parameters[first : first + width * len(rows)]
    if not all(_PLAIN_NAME.match(name) for name in row_names):
        return unchanged

    # The prefix does not count: the drivers find "@p0" and ":p0" with the same name.
    uses = Counter(name[1:].upper() if _PLAIN_NAME.match(name) else name for name in parameters)
    if any(uses[name[1:].upper()] != 1 for name in row_names):
        return unchanged

    names.extend(name[1:] for name in row_names)
    return f"({', '.join(_PARAMETER * width)}, 0)"


def _join_cast_rows(
    match: re.Match[str], statement: str, first_parameter: int, parameters: list[str], names: list[str]
) -> str:
    """
    The rule of `_join_rows` for the parameter styles of the Python drivers. SQLAlchemy inserts several rows
    with `INSERT ... SELECT ... FROM (VALUES (%(a__0)s, %(b__0)s, 0), (%(a__1)s, %(b__1)s, 1)) AS ...`, and
    a parameter can have a cast, as in `$1::VARCHAR`. The rows are joined only when all of this holds:

    - The list follows `VALUES` directly and has two rows or more.
    - Each row has the same text before its number, so the same number of parameters with the same casts.
    - The numbers are 0, 1, 2 and so on, in this order.
    - Each parameter with a name or a number, like `%(a__0)s`, `:a` or `$1`, is in the whole command only
      once. A parameter that the driver binds by its position, like `?` and `%s`, needs no such check:
      one more of them in the text makes the driver fail, because the app gave one value too few.

    The joined row is the first row, and it ends with the position `0`.
    """
    unchanged = match.group(0)
    if not _values_is_a_word(statement, match.start()):
        return unchanged

    rows = [(part.group("row"), part.group("position")) for part in _CAST_ROW_PARTS.finditer(unchanged)]
    first_row = rows[0][0]
    for index, (row, position) in enumerate(rows):
        if position != str(index) or row != first_row:
            return unchanged

    first = first_parameter + statement.count(_PARAMETER, 0, match.start())
    row_parameters = parameters[first : first + unchanged.count(_PARAMETER)]

    # The prefix and the case of a plain name do not count, as in _join_rows. Every other text counts as it is.
    def key(parameter: str) -> str:
        return parameter[1:].upper() if _PLAIN_NAME.match(parameter) else parameter

    uses = Counter(key(parameter) for parameter in parameters)
    for parameter in row_parameters:
        if parameter not in _POSITIONAL and uses[key(parameter)] != 1:
            return unchanged

    names.extend(parameter[1:] for parameter in row_parameters if _PLAIN_NAME.match(parameter))
    return f"({first_row}, 0)"


def _values_is_a_word(statement: str, start: int) -> bool:
    """Whether the word before this index is VALUES, and not the end of a longer word like MYVALUES."""
    end = start - 1 if statement[start - 1] == " " else start
    before = end - len("VALUES") - 1
    return before < 0 or not _is_word_char(statement[before])


def _is_word_char(c: str) -> bool:
    """What the regular expressions of .NET take as a character of a word, so that both give the same rows."""
    if c < "\x80":
        return c.isalnum() or c == "_"
    if c > "\uffff":
        return False
    if c in "\u200c\u200d":
        return True
    category = unicodedata.category(c)
    return category[0] == "L" or category in ("Mn", "Nd", "Pc")
