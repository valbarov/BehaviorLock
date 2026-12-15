"""Text rules that must be the same in every implementation. See spec/sql-shapes.md, "The characters"."""

from __future__ import annotations

import unicodedata

_ASCII_WHITE_SPACE = " \t\n\v\f\r"


def is_letter(c: str) -> bool:
    """A letter of the Basic Multilingual Plane. A character outside this plane is no letter."""
    if c < "\x80":
        return c.isalpha()
    return c <= "\uffff" and unicodedata.category(c)[0] == "L"


def is_name_char(c: str) -> bool:
    """A letter, a decimal digit of any script in the Basic Multilingual Plane, or an underscore."""
    if c < "\x80":
        return c.isalnum() or c == "_"
    if c > "\uffff":
        return False
    category = unicodedata.category(c)
    return category[0] == "L" or category == "Nd"


def is_white_space(c: str) -> bool:
    """White space as the specification has it. `str.isspace` also takes U+001C to U+001F, so it is not used."""
    if c < "\x80":
        return c in _ASCII_WHITE_SPACE
    return c == "\x85" or (c <= "\uffff" and unicodedata.category(c) in ("Zs", "Zl", "Zp"))


def is_digit(c: str) -> bool:
    return "0" <= c <= "9"


def trim(text: str) -> str:
    """Takes the white space off both ends. `str.strip` takes other characters, so it is not used."""
    start = 0
    end = len(text)
    while start < end and is_white_space(text[start]):
        start += 1
    while end > start and is_white_space(text[end - 1]):
        end -= 1
    return text[start:end]


def fold(text: str) -> str:
    """
    A key to compare two names without regard to case, one character at a time.
    `str.upper` can change one character into two, like the German sharp s, and then two different names
    would be equal.
    """
    if text.isascii():
        return text.upper()
    return "".join(upper if len(upper := c.upper()) == 1 else c for c in text)


def ordinal(text: str) -> bytes:
    """The sort key of the profile file: the order of the UTF-16 code units."""
    return text.encode("utf-16-be", "surrogatepass")
