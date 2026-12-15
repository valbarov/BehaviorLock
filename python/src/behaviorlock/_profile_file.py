"""
Reads and writes a profile as JSON: a map from the endpoint key to its accesses. See spec/profile-format.md.

Each file that the guard writes has the key `$format` first. The recorded profile also has the key
`$database` with the databases it was recorded with. The pending file can have the key `$dropped`.
"""

from __future__ import annotations

import contextlib
import enum
import json
import os
import random
import re
import sys
import tempfile
import time
from collections.abc import Callable, Iterator
from pathlib import Path
from typing import Any

from ._access import MAX_LIMIT
from ._profile import EndpointProfile
from ._text import ordinal

CURRENT_FORMAT = 2
"""
The format that this version writes. It changes when the same code gives other entries, so that an old
profile must be recorded again. It is one number for all implementations of BehaviorLock.
"""

FORMAT_WITHOUT_KEY = 1
"""The format of a file with endpoints and without the key `$format`: version 0.3.0 of .NET and older."""

FORMAT_KEY = "$format"
DATABASE_KEY = "$database"
DROPPED_KEY = "$dropped"
_RESERVED = (FORMAT_KEY, DATABASE_KEY, DROPPED_KEY)

_EXAMPLE = '{ "GET /products": [ "sql: SELECT * FROM Products" ] }'
_BOM = b"\xef\xbb\xbf"
_REPLACE_ATTEMPTS = 20

# "GET /products: 9950 accesses" gives the endpoint "GET /products" and the number 9950.
# An endpoint key can have ": " in it, so the endpoint is all text before the last number.
_DROPPED_LINE = re.compile(r"\A(?P<endpoint>.+): (?P<count>[0-9]+) access(es)?\Z", re.DOTALL)
_LONE_SURROGATE = re.compile(f"[{chr(0xD800)}-{chr(0xDFFF)}]")


class ProfileFileKind(enum.Enum):
    """Which file is read. It chooses the words of an error message."""

    PROFILE = "profile file"
    APPROVED = "approved file"
    PENDING = "pending file"


_ADVICE = {
    ProfileFileKind.PROFILE: "Correct the file, or delete it and record the profile again in Learn mode",
    ProfileFileKind.APPROVED: "Correct the file. It has the format of the profile: " + _EXAMPLE,
    ProfileFileKind.PENDING: "Correct the file, or delete it. The guard then writes a new one",
}


class ProfileFileError(ValueError):
    """The file is not a profile. The message names the file and the problem, and says what to do."""


class _Problem(Exception):
    pass


class _Object(list[tuple[str, Any]]):
    """A JSON object as its pairs, so that a key that is in the file twice is still seen."""


def read(path: str | os.PathLike[str], kind: ProfileFileKind = ProfileFileKind.PROFILE) -> EndpointProfile | None:
    """
    Returns None when the file does not exist. The profile gets the format of the file. A file without the
    key `$format` has the format 1, but only when it has endpoints: a file without them has nothing that an
    older format could have recorded in another way.
    """
    try:
        content = Path(path).read_bytes()
    except FileNotFoundError:
        return None

    try:
        keys, file_format = _parse(content)
    except _Problem as problem:
        raise ProfileFileError(
            f"BehaviorLock cannot read the {kind.value} '{os.fspath(path)}': {problem}. {_ADVICE[kind]}"
        ) from problem.__cause__

    # The keys are taken out of every file, so that they never count as endpoints. This also covers a
    # pending file that a person copies to the approved file.
    keys.pop(FORMAT_KEY, None)
    databases = keys.pop(DATABASE_KEY, [])
    dropped = keys.pop(DROPPED_KEY, [])

    profile = EndpointProfile(keys)
    profile.format = file_format if file_format is not None else (FORMAT_WITHOUT_KEY if keys else None)
    for database in databases:
        profile.add_database(database)

    for line in dropped:
        # A line that a person changed and that has no number is left out.
        match = _DROPPED_LINE.match(line)
        if match is not None and int(match.group("count")) <= MAX_LIMIT:
            profile.add_dropped_accesses({match.group("endpoint"): int(match.group("count"))})

    return profile


def write(path: str | os.PathLike[str], profile: EndpointProfile) -> None:
    """
    Writes the profile. The new content replaces the file in one step, so a reader never gets a half-written
    file.
    """
    # The format comes first, and the other keys in their sorted order, so that a diff stays small.
    content: dict[str, list[str]] = {FORMAT_KEY: [str(CURRENT_FORMAT)]}
    rest = profile.to_dict()
    databases = profile.databases
    if databases:
        rest[DATABASE_KEY] = databases
    dropped = profile.dropped_accesses
    if dropped:
        rest[DROPPED_KEY] = [format_dropped(endpoint, count) for endpoint, count in dropped.items()]
    for key in sorted(rest, key=ordinal):
        content.setdefault(key, rest[key])

    # Quotes and non-ASCII letters in SQL stay readable in the file. Half of a surrogate pair cannot be
    # written as UTF-8, so it is escaped.
    text = json.dumps(content, indent=2, ensure_ascii=False) + "\n"
    text = _LONE_SURROGATE.sub(lambda match: f"\\u{ord(match.group(0)):04x}", text)

    target = Path(path)
    target.parent.mkdir(parents=True, exist_ok=True)
    handle, temporary = tempfile.mkstemp(dir=target.parent, prefix=target.name + ".", suffix=".tmp")
    try:
        with os.fdopen(handle, "w", encoding="utf-8", newline="\n") as file:
            file.write(text)
        os.replace(temporary, target)
    except BaseException:
        # The first error says more than an error of the cleanup, and it is the one that is raised.
        with contextlib.suppress(OSError):
            os.unlink(temporary)
        raise


def format_dropped(endpoint: str, count: int) -> str:
    """Returns one line of `$dropped`, for example `GET /products: 9950 accesses`."""
    return f"{endpoint}: {count} {'access' if count == 1 else 'accesses'}"


def update(
    path: str | os.PathLike[str],
    kind: ProfileFileKind,
    lock_timeout: float,
    change: Callable[[EndpointProfile], EndpointProfile | None],
) -> None:
    """
    Changes the file in one step: reads it, gives the profile to `change`, and writes the profile that it
    returns. None means that there is nothing to write. A lock file next to the file keeps other processes
    out between the read and the write, so several of them can add to the same file.
    """
    target = Path(path)
    target.parent.mkdir(parents=True, exist_ok=True)

    with _hold_lock(Path(os.fspath(target) + ".lock"), lock_timeout):
        stored = read(target, kind) or EndpointProfile()
        changed = change(stored)
        if changed is not None:
            _replace(target, changed)


@contextlib.contextmanager
def _hold_lock(path: Path, timeout: float) -> Iterator[None]:
    """
    Holds the lock file for this caller alone. The operating system gives the lock back when the file closes,
    also when the process dies. So a lock never stays behind, and the file is never deleted: a delete would
    let two callers hold two files with the same name.
    """
    waited_until = time.monotonic() + timeout
    with open(path, "a+b") as file:
        while True:
            try:
                _lock_file(file.fileno())
                break
            except OSError as error:
                if time.monotonic() >= waited_until:
                    raise OSError(
                        f"The lock file '{path}' could not be locked within {timeout:g} seconds. "
                        "Most often another instance holds it."
                    ) from error

            # Each caller waits another time, so that two of them do not try again in the same moment.
            time.sleep(random.uniform(0.01, 0.04))

        try:
            yield
        finally:
            _unlock_file(file.fileno())


if sys.platform == "win32":
    import msvcrt

    def _lock_file(descriptor: int) -> None:
        os.lseek(descriptor, 0, os.SEEK_SET)
        msvcrt.locking(descriptor, msvcrt.LK_NBLCK, 1)

    def _unlock_file(descriptor: int) -> None:
        os.lseek(descriptor, 0, os.SEEK_SET)
        msvcrt.locking(descriptor, msvcrt.LK_UNLCK, 1)

else:
    import fcntl

    def _lock_file(descriptor: int) -> None:
        fcntl.flock(descriptor, fcntl.LOCK_EX | fcntl.LOCK_NB)

    def _unlock_file(descriptor: int) -> None:
        fcntl.flock(descriptor, fcntl.LOCK_UN)


def _replace(target: Path, profile: EndpointProfile) -> None:
    """On Windows the move fails while a reader has the file open. A read is short, so it is tried again."""
    for attempt in range(1, _REPLACE_ATTEMPTS + 1):
        try:
            write(target, profile)
            return
        except PermissionError:
            if attempt == _REPLACE_ATTEMPTS:
                raise
            time.sleep(0.05)


def _parse(content: bytes) -> tuple[dict[str, list[str]], int | None]:
    """
    Reads every key with its list of strings, and the number of `$format`. The rules are those of JSON
    without comments and without a comma after the last item. Each entry of an endpoint must have the form
    `kind: key`. A kind that this version does not know is kept: it matches no access, so it allows nothing.
    """
    # Notepad and other editors on Windows can write a byte order mark at the start of the file.
    if content.startswith(_BOM):
        content = content[len(_BOM) :]

    if not content.strip(b" \t\r\n"):
        raise _Problem("the file is empty. A file without entries has the content {}")

    try:
        text = content.decode("utf-8")
    except UnicodeDecodeError as error:
        raise _Problem("the text is not valid UTF-8. Save the file as UTF-8") from error

    try:
        document = json.loads(text, object_pairs_hook=_Object, parse_constant=_no_constant)
    except json.JSONDecodeError as error:
        raise _Problem(f"it is not valid JSON at line {error.lineno}, position {error.colno}: {error.msg}") from error

    if not isinstance(document, _Object):
        raise _Problem(
            "the file must be a JSON object with a list of entries for each endpoint, "
            f"like {_EXAMPLE}, but it is {_describe(document)}"
        )

    keys: dict[str, list[str]] = {}
    file_format: int | None = None
    for key, value in document:
        if not isinstance(value, list) or isinstance(value, _Object):
            raise _Problem(f"the value of '{key}' must be a list of strings, but it is {_describe(value)}")

        entries: list[str] = []
        for number, entry in enumerate(value, start=1):
            # A line of $dropped that a person changed is left out. It is only a count.
            if entry is None and key == DROPPED_KEY:
                continue

            if not isinstance(entry, str):
                raise _Problem(f"each entry of '{key}' must be a string, but entry {number} is {_describe(entry)}")

            # A reserved key has its own form, and an entry of an endpoint always has a kind.
            if key not in _RESERVED and entry.find(": ") <= 0:
                raise _Problem(
                    f"the entry '{entry}' of '{key}' does not have the form 'kind: key', "
                    "like 'sql: SELECT * FROM Products'"
                )

            entries.append(entry)

        if key in keys:
            raise _Problem(f"the key '{key}' is in the file twice")
        keys[key] = entries

        if key == FORMAT_KEY:
            file_format = _read_format(entries)
            if file_format is None:
                raise _Problem(
                    f'the key {FORMAT_KEY} must have one whole number of 1 or more, like [ "{CURRENT_FORMAT}" ]'
                )

    return keys, file_format


def _no_constant(name: str) -> Any:
    raise _Problem(f"it is not valid JSON: '{name}' is not a JSON value")


def _read_format(values: list[str]) -> int | None:
    if len(values) != 1 or not values[0].isascii() or not values[0].isdigit():
        return None

    number = int(values[0])
    return number if 1 <= number <= 2**31 - 1 else None


def _describe(value: Any) -> str:
    if isinstance(value, _Object):
        return "an object"
    if isinstance(value, list):
        return "a list"
    if isinstance(value, str):
        return "a string"
    if isinstance(value, bool):
        return "true" if value else "false"
    if isinstance(value, (int, float)):
        return "a number"
    return "null"
