"""The options of the guard."""

from __future__ import annotations

import os
from collections.abc import Mapping
from dataclasses import dataclass, field, fields
from pathlib import Path

from ._guard import GuardMode, require_endpoint_mode

DEFAULT_PENDING_LIMIT_PER_ENDPOINT = 50

_TRUE = ("1", "true", "yes", "on")
_FALSE = ("0", "false", "no", "off")


@dataclass(frozen=True)
class BehaviorLockOptions:
    """The options of the guard. See docs/options.md in the folder `python` of the repository."""

    mode: GuardMode = GuardMode.AUDIT
    """
    The global mode. One endpoint can have its own mode; see `endpoint_modes` and `behaviorlock.asgi.guard_mode`.
    A running app changes it with `BehaviorLock.change_mode`, between Off, Audit and Enforce.
    """

    environment: str | None = None
    """
    The name of the environment, for example `production`. The guard needs it for one thing: Learn mode in
    the environment `production` is most often a mistake. `from_env` reads it from `BEHAVIORLOCK_ENVIRONMENT`.
    """

    allow_learn_in_production: bool = True
    """
    False stops the start when `mode` is Learn and `environment` is `production`. The default is true: the
    guard starts and logs an error. Learn mode allows every access and adds it to the profile, so in
    production the guard then protects nothing, and the requests of an attacker become legal entries.
    """

    profile_path: str | os.PathLike[str] = "behavior.lock.json"
    """The path of the profile file. A relative path is resolved against `base_path`."""

    pending_path: str | os.PathLike[str] | None = None
    """
    The path of the pending file, or None to write none. The guard writes every access that is not in the
    profile to this file, in the format of the profile. A person reviews the file and moves the legal
    accesses to the approved file. Several processes can write the same file. The path can have the
    placeholders `{machine}`, for the name of the machine, and `{pid}`, for the id of the process.
    """

    pending_limit: int = 1000
    """
    The largest number of accesses in the pending file, of all processes together. Each attack attempt can
    give a new access, so the file must not grow without end. Further accesses are still reported, but not
    written. They are counted in the key `$dropped` of the file. Must be 1 or more.
    """

    pending_limit_per_endpoint: int | None = None
    """
    The largest number of accesses of one endpoint in the pending file. So an attack on one endpoint cannot
    fill the whole file. None means 50, or `pending_limit` when that is smaller. A value must be from 1 to
    `pending_limit`.
    """

    approved_path: str | os.PathLike[str] | None = None
    """
    The path of the approved file, or None to use none. It lists accesses that a person reviewed and accepted.
    They are allowed like the accesses of the profile. The recording never changes this file.
    """

    check_callers: bool = True
    """Records and checks the kind of caller that the app reports with `BehaviorLock.caller`."""

    check_http_clients: bool = True
    """Checks the outbound calls of httpx, httpx2, requests, urllib3 and aiohttp, and each redirect hop."""

    check_limits: bool = True
    """
    Records and checks the limits of each endpoint: the rows that the app reads from a SQL command, the rows
    that a SQL command changes, and the size of the response body.
    """

    enforce_limits: bool = True
    """
    False means that a number over a limit is reported, but never blocked, also in Enforce mode. Every other
    access is still blocked. A running app changes it with `BehaviorLock.change_enforce_limits`.
    """

    sql_shape_cache_size: int = 1000
    """The number of SQL command texts whose shapes the guard keeps. Zero turns the cache off."""

    endpoint_modes: Mapping[str, GuardMode] = field(default_factory=dict)
    """The own mode of endpoints, by their key, for example `{"GET /search": GuardMode.AUDIT}`."""

    base_path: str | os.PathLike[str] | None = None
    """The folder for relative paths. None means the current folder at the time the guard is created."""

    request_id_header: str | None = None
    """
    The request header whose value is the id of the request in a report, for example `x-request-id`.
    Only letters, digits, `.`, `_` and `-` of the value are kept, and at most 64 of them.
    """

    def __post_init__(self) -> None:
        if not isinstance(self.mode, GuardMode):
            raise TypeError("BehaviorLock: mode must be a GuardMode.")

        if self.pending_limit < 1:
            raise ValueError(f"BehaviorLock: pending_limit must be 1 or more, but it is {self.pending_limit}.")

        per_endpoint = self.pending_limit_per_endpoint
        if per_endpoint is not None and not 1 <= per_endpoint <= self.pending_limit:
            raise ValueError(
                f"BehaviorLock: pending_limit_per_endpoint must be from 1 to pending_limit ({self.pending_limit}), "
                f"but it is {per_endpoint}."
            )

        if self.sql_shape_cache_size < 0:
            raise ValueError("BehaviorLock: sql_shape_cache_size must be 0 or more.")

        for mode in self.endpoint_modes.values():
            require_endpoint_mode(mode)

    @property
    def pending_limit_per_endpoint_or_default(self) -> int:
        """The value of `pending_limit_per_endpoint` that applies, also when it is not set."""
        if self.pending_limit_per_endpoint is not None:
            return self.pending_limit_per_endpoint
        return min(DEFAULT_PENDING_LIMIT_PER_ENDPOINT, self.pending_limit)

    @property
    def is_production(self) -> bool:
        return self.environment is not None and self.environment.strip().lower() == "production"

    def resolve(self, path: str | os.PathLike[str]) -> Path:
        """The full path of a file of the guard."""
        base = Path(self.base_path) if self.base_path is not None else Path.cwd()
        return (base / Path(path)).resolve()

    @staticmethod
    def from_env(
        environ: Mapping[str, str] | None = None, prefix: str = "BEHAVIORLOCK_", **defaults: object
    ) -> BehaviorLockOptions:
        """
        Reads the options from environment variables: the name of the option in upper case after the prefix,
        for example `BEHAVIORLOCK_MODE=Enforce` and `BEHAVIORLOCK_PENDING_PATH=pending.json`. An option
        without a variable has the value in `defaults`, or its default. `endpoint_modes` has no variable.
        A value that cannot be read is an error, so that a typing mistake does not turn the guard off.
        """
        environ = os.environ if environ is None else environ
        values: dict[str, object] = dict(defaults)

        for option in fields(BehaviorLockOptions):
            name = prefix + option.name.upper()
            text = environ.get(name)
            if text is None or option.name == "endpoint_modes":
                continue

            kind = str(option.type)
            if option.name == "mode":
                values[option.name] = _read_mode(name, text)
            elif kind.startswith("bool"):
                values[option.name] = _read_bool(name, text)
            elif kind.startswith("int"):
                values[option.name] = _read_int(name, text)
            else:
                values[option.name] = text

        return BehaviorLockOptions(**values)  # type: ignore[arg-type]


def _read_mode(name: str, text: str) -> GuardMode:
    for mode in GuardMode:
        if mode.value.lower() == text.strip().lower():
            return mode
    raise ValueError(f"BehaviorLock: {name} must be Off, Learn, Audit or Enforce, but it is '{text}'.")


def _read_bool(name: str, text: str) -> bool:
    value = text.strip().lower()
    if value in _TRUE:
        return True
    if value in _FALSE:
        return False
    raise ValueError(f"BehaviorLock: {name} must be true or false, but it is '{text}'.")


def _read_int(name: str, text: str) -> int:
    try:
        return int(text.strip())
    except ValueError:
        raise ValueError(f"BehaviorLock: {name} must be a whole number, but it is '{text}'.") from None
