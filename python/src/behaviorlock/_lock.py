"""The guard of one app: its options, its profile, and what happens when the app starts and stops."""

from __future__ import annotations

import atexit
import dataclasses
import enum
import threading
import weakref
from collections.abc import Iterable, Iterator, Mapping
from contextlib import contextmanager
from types import TracebackType
from typing import TYPE_CHECKING, Any

from . import _profile_file
from ._access import ResourceAccess
from ._commands import SqlCommandGuard
from ._guard import AccessGuard, GuardMode, LiveSettings, ViolationSink
from ._options import BehaviorLockOptions
from ._pending import DroppedListener, JsonFilePendingStore, PendingAccesses, PendingStore, pending_path
from ._profile import EndpointProfile
from ._profile_file import CURRENT_FORMAT, ProfileFileError, ProfileFileKind
from ._sinks import LoggingViolationSink, logger

if TYPE_CHECKING:
    from typing_extensions import Self

CHANGES_OF_THE_CURRENT_FORMAT = (
    "a command with several statements now gives a sql-batch entry for each statement, and no sql entry."
)
"""What the current format of the profile file changed. An older profile gets a warning with this text."""


class BehaviorLockError(RuntimeError):
    """The guard cannot start or go on, for example in Enforce mode without a profile."""


class DatabaseMatch(enum.IntEnum):
    """How the database of the app compares with the databases that the profile was recorded with."""

    NOT_RECORDED = 0
    """The profile names no database, so nothing can be compared."""

    SAME = 1
    """Same provider and same version."""

    OTHER_VERSION = 2
    """Same provider, other version. The SQL shapes can differ."""

    OTHER_PROVIDER = 3
    """Other provider. The SQL shapes differ, so no SQL access matches the profile."""


def compare_databases(recorded: Iterable[str], database: str) -> DatabaseMatch:
    """Compares one database with the databases of a profile. The provider is the text before the first space."""
    recorded = list(recorded)
    if not recorded:
        return DatabaseMatch.NOT_RECORDED
    if database in recorded:
        return DatabaseMatch.SAME

    provider = database.split(" ")[0]
    if any(other.split(" ")[0] == provider for other in recorded):
        return DatabaseMatch.OTHER_VERSION
    return DatabaseMatch.OTHER_PROVIDER


class BehaviorLock:
    """
    The guard of one app. Create one, give it to the middleware of the web framework and to the hooks of the
    database library, and record the profile in tests.

        lock = BehaviorLock(mode=GuardMode.AUDIT)
        lock.guard_engine(engine)   # SQLAlchemy
        lock.install(app)           # FastAPI or Starlette
    """

    def __init__(
        self,
        options: BehaviorLockOptions | None = None,
        *,
        sinks: Iterable[ViolationSink] = (),
        pending_store: PendingStore | None = None,
        on_dropped: DroppedListener | None = None,
        **changes: Any,
    ) -> None:
        """
        `options` and the keyword arguments together give the options: `BehaviorLock(mode=GuardMode.ENFORCE)`.
        `sinks` get each violation, next to the log and the pending file. `pending_store` takes the place of
        the pending file. `on_dropped` gets the accesses that the pending store did not keep.
        """
        self.options = dataclasses.replace(options or BehaviorLockOptions(), **changes)
        options = self.options

        self.profile_location = options.resolve(options.profile_path)
        # A file that cannot be read stops the app here, in every mode, with an error that names the file.
        self.profile = _profile_file.read(self.profile_location) or EndpointProfile()

        self.settings = LiveSettings(options.mode, options.enforce_limits)
        self.guard = AccessGuard(self.profile, self.settings, [LoggingViolationSink(), *sinks])
        self.commands = SqlCommandGuard(
            self.guard, shape_cache_size=options.sql_shape_cache_size, check_limits=options.check_limits
        )

        self._add_approved_accesses()

        store = pending_store or JsonFilePendingStore(pending_path(options.pending_path, options.resolve))
        self.pending = PendingAccesses(
            store, self.profile, options.pending_limit, options.pending_limit_per_endpoint_or_default, on_dropped
        )
        self.guard.add_sink(self.pending)

        self._state_lock = threading.RLock()
        self._started = False
        self._at_exit = False

        # The databases that the hooks have seen. Each is compared with the profile once.
        self._databases: dict[str, DatabaseMatch] = {}
        # Why no endpoint can run in Enforce mode with this profile. None when nothing is wrong, or not known yet.
        self._problem: str | None = None
        self._problem_known = False
        # The mode of the last refused change. It is logged once.
        self._refused: GuardMode | None = None
        # The endpoints of the app, when the middleware has given them.
        self._endpoints: Mapping[str, GuardMode | None] | None = None
        self._coverage_logged = False

    # ---- The life of the guard ----

    def start(self) -> None:
        """
        Checks that the guard can run in its mode, and starts its parts. The middleware calls it when the app
        starts, or with the first request. A call for a guard that runs does nothing.

        Raises `BehaviorLockError` in Enforce mode when the profile is missing or empty, has a newer format,
        or was recorded with another database provider. Then no request is served.
        """
        with self._state_lock:
            if self._started:
                return

            self._start()
            self._started = True

            if not self._at_exit:
                self._at_exit = True
                atexit.register(_stop_at_exit, weakref.ref(self))

    def _start(self) -> None:
        mode = self.settings.mode
        self._check_learn_in_production(mode)

        # Off mode compares nothing. The check is made when the mode changes.
        problem = None if mode is GuardMode.OFF else self._find_problem(mode)
        if problem is not None and mode is GuardMode.ENFORCE:
            raise BehaviorLockError(f"BehaviorLock mode is Enforce, but {problem}")

        self._warn_about_empty_profile(mode)
        self._warn_about_format(mode)

        logger.info(
            "BehaviorLock mode is %s; the profile at %s has %s endpoints",
            mode.value,
            self.profile_location,
            self.profile.endpoint_count,
        )

        if self.options.check_http_clients:
            from . import http

            http.guard_http_clients(self.guard)

        self.pending.start()

    def stop(self) -> None:
        """
        Saves the profile in Learn mode, and writes the pending accesses one more time. The middleware calls
        it when the app stops, and the guard calls it when the process ends. A guard that has stopped can
        start again, for example when a test runs the app a second time.
        """
        with self._state_lock:
            if not self._started:
                return
            self._started = False

            try:
                if self.settings.mode is GuardMode.LEARN:
                    self.save()
            finally:
                from . import http

                http.forget(self.guard)
                self.pending.stop()

    close = stop

    def __enter__(self) -> Self:
        self.start()
        return self

    def __exit__(
        self, kind: type[BaseException] | None, error: BaseException | None, trace: TracebackType | None
    ) -> None:
        self.stop()

    def save(self) -> None:
        """
        Adds the recorded profile to the profile file. Several processes can save to the same file, for
        example the workers of one test run: a save holds a lock file next to the profile file, reads the file
        as it is now, and adds the profile to it. Of two limits for the same thing, the higher one stays.
        """
        with self._state_lock:

            def change(stored: EndpointProfile) -> EndpointProfile:
                stored.merge(self.profile)
                for database in self.profile.databases:
                    stored.add_database(database)
                return stored

            location = self.profile_location
            try:
                _profile_file.update(location, ProfileFileKind.PROFILE, 30.0, change)
            except ProfileFileError as error:
                # The file on disk is not changed, so the entries of the other processes stay.
                raise ProfileFileError(
                    "BehaviorLock did not save the recorded profile, and the file "
                    f"'{location}' was not changed. {error}"
                ) from error
            except OSError as error:
                raise OSError(f"BehaviorLock did not save the recorded profile to '{location}'. {error}") from error

            logger.info("BehaviorLock saved the profile to %s", location)

    # ---- What the app calls ----

    def check(self, access: ResourceAccess) -> None:
        """Checks one access of your own code, for a resource that the package does not cover."""
        self.guard.check(access)

    @contextmanager
    def scope(self, name: str, mode: GuardMode | None = None) -> Iterator[None]:
        """Opens a guard context for code outside a request, for example a background job. See `AccessGuard.scope`."""
        with self.guard.scope(name, mode):
            yield

    def caller(self, signed_in: bool, roles: Iterable[str] = (), claims: Iterable[tuple[str, str]] = ()) -> None:
        """
        Tells the guard the kind of caller of the current request. Call it where the app signs the caller in,
        for example in a dependency of FastAPI, before the endpoint touches a resource. Raises
        `GuardViolationError` in Enforce mode when the profile of the endpoint has other kinds of callers only.

        Give only roles and claims with few values. A value that differs for each user, such as the user id,
        gives one kind of caller per user.
        """
        if self.options.check_callers and self.guard.is_active:
            self.guard.check(ResourceAccess.caller(signed_in, roles, claims))

    def guard_engine(self, engine: Any) -> Any:
        """Checks every command of a SQLAlchemy engine, sync or async. Returns the engine."""
        from . import sqlalchemy

        return sqlalchemy.guard_engine(self, engine)

    def install(self, app: Any) -> Any:
        """Adds the middleware of the guard to a FastAPI or Starlette app. Returns the app."""
        from .asgi import BehaviorLockMiddleware

        app.add_middleware(BehaviorLockMiddleware, lock=self)
        return app

    # ---- The settings that can change while the app runs ----

    def change_enforce_limits(self, wanted: bool) -> None:
        """Changes whether a number over a limit is blocked. It applies to the next access."""
        current = self.settings.enforce_limits
        if wanted != current:
            self.settings.enforce_limits = wanted
            # Like a change of the mode, this changes what the guard blocks. So it is a warning too.
            logger.warning("BehaviorLock enforce_limits changed from %s to %s", current, wanted)

    def change_mode(self, wanted: GuardMode) -> bool:
        """
        Changes the global mode of the running app, between Off, Audit and Enforce. It applies to the next
        access, also in a request that is already running. Returns false when the change is refused: the mode
        stays as it is, and the log has an error with the reason. A change that would have stopped the start
        is refused, for example Enforce without a profile.
        """
        with self._state_lock:
            current = self.settings.mode
            if wanted is current:
                self._refused = None
                return True

            reason = self._why_not(current, wanted)
            if reason is not None:
                if self._refused is not wanted:
                    self._refused = wanted
                    logger.error(
                        "BehaviorLock stays in the mode %s. The change to %s was refused: %s",
                        current.value,
                        wanted.value,
                        reason,
                    )
                return False

            self._refused = None
            self.settings.mode = wanted

            # A change of the mode changes what an attacker can do, so it must be easy to find in the log.
            logger.warning("BehaviorLock mode changed from %s to %s", current.value, wanted.value)
            self._warn_about_empty_profile(wanted)
            self._warn_about_unprofiled_endpoints(wanted)
            return True

    def _why_not(self, current: GuardMode, wanted: GuardMode) -> str | None:
        """Returns why the mode cannot change, or None when it can."""
        if current is GuardMode.LEARN:
            return "Learn mode records the profile until the app stops. Start the app again with the new mode."

        # Learn in a running app would allow every access without a report, and it would save the approved
        # accesses into the recorded profile.
        if wanted is GuardMode.LEARN:
            return "a running app can only change between Off, Audit and Enforce. Start the app again for Learn mode."

        # The same checks as on start. Off needs none, so the way to Off is always open.
        if wanted is GuardMode.OFF:
            return None
        problem = self._find_problem(wanted)
        if problem is None:
            return None
        if wanted is GuardMode.ENFORCE:
            return problem

        enforced = self._find_enforced_endpoint()
        return None if enforced is None else f"endpoint '{enforced}' has the mode Enforce, but {problem}"

    # ---- The database ----

    def observe_database(self, database: str) -> DatabaseMatch:
        """
        Records or compares one database of the app. A hook calls it with the provider and its version, for
        example `SQLAlchemy/postgresql+psycopg 2.1`. Each provider writes its own SQL, so a profile that was
        recorded with one provider matches nothing on another one. Learn mode records the provider. The other
        modes compare it with the databases of the profile.
        """
        with self._state_lock:
            known = self._databases.get(database)
            if known is not None:
                return known

            if self.options.mode is GuardMode.LEARN:
                self.profile.add_database(database)
                match = DatabaseMatch.SAME
            else:
                match = compare_databases(self.profile.databases, database)
                if match is DatabaseMatch.OTHER_PROVIDER:
                    # A hook can see its database after the start. The next check of the mode must know it.
                    self._problem_known = False
                    logger.error("BehaviorLock: %s", self._explain(match, database))
                elif match is DatabaseMatch.OTHER_VERSION:
                    logger.warning("BehaviorLock: %s", self._explain(match, database))

            self._databases[database] = match
            return match

    def _explain(self, match: DatabaseMatch, database: str) -> str:
        recorded = " and ".join(f"'{known}'" for known in self.profile.databases)
        if match is DatabaseMatch.OTHER_PROVIDER:
            return (
                f"the profile was recorded with the database provider {recorded}, and the app uses '{database}'. "
                "Each provider writes its own SQL, so no SQL access matches the profile. "
                "Record the profile with the provider that the app uses."
            )
        return (
            f"the profile was recorded with {recorded}, and the app uses '{database}'. "
            "The SQL of the two versions can differ. Record the profile again."
        )

    # ---- The endpoints of the app ----

    def observe_endpoints(self, endpoints: Mapping[str, GuardMode | None]) -> None:
        """
        Takes the endpoints of the app: each key with the own mode of the endpoint, or None. The middleware
        calls it once, when the app has all its routes. An endpoint that takes every method has `*` as the
        method. Raises `BehaviorLockError` when an endpoint has the mode Enforce and no endpoint can run in
        Enforce mode with this profile. Names the endpoints that the profile does not have in the log.
        """
        with self._state_lock:
            if self._endpoints is None:
                self._endpoints = dict(endpoints)

            # This raises for each call, so that no request runs when the start should have failed.
            if self.settings.mode is GuardMode.AUDIT and self._problem is not None:
                enforced = self._find_enforced_endpoint()
                if enforced is not None:
                    raise BehaviorLockError(
                        f"BehaviorLock endpoint '{enforced}' has the mode Enforce, but {self._problem}"
                    )

            self._warn_about_unprofiled_endpoints(self.settings.mode)

    def find_unprofiled(self, endpoints: Iterable[str]) -> list[str]:
        """
        Returns the keys of these endpoints that are not in the profile, sorted. An endpoint that takes every
        method, with `*` as the method, is covered when the profile has it with any method.
        """
        without_method: set[str] | None = None
        unprofiled = set()

        for key in endpoints:
            if not key.startswith("* "):
                if not self.profile.contains_endpoint(key):
                    unprofiled.add(key)
                continue

            if without_method is None:
                without_method = {known.partition(" ")[2] for known in self.profile.endpoint_keys}
            if key.partition(" ")[2] not in without_method:
                unprofiled.add(key)

        return sorted(unprofiled, key=lambda key: key.encode("utf-16-be", "surrogatepass"))

    def _find_enforced_endpoint(self) -> str | None:
        for key, mode in (self._endpoints or {}).items():
            if mode is GuardMode.ENFORCE:
                return key
        return None

    # ---- The checks of the start ----

    def _add_approved_accesses(self) -> None:
        # Learn mode saves the profile. Approved accesses must not get into the recorded file, or nobody could
        # see later that the tests do not cover them. Off mode reads the file: the mode can change to Audit or
        # Enforce while the app runs.
        path = self.options.approved_path
        if path is None or self.options.mode is GuardMode.LEARN:
            return

        location = self.options.resolve(path)
        # A file that cannot be read stops the start in every mode, with an error that names the file.
        # The approved file is written by hand, so a mistake in it is not rare.
        approved = _profile_file.read(location, ProfileFileKind.APPROVED)
        if approved is None:
            logger.warning("BehaviorLock found no approved file at %s. Only the profile is used", location)
            return

        added = self.profile.merge(approved)
        logger.info("BehaviorLock added %s approved accesses from %s", added, location)

    def _check_learn_in_production(self, mode: GuardMode) -> None:
        """
        Learn mode allows every access and adds it to the profile. In production that is most often a wrong
        configuration, and the requests of an attacker would become legal entries. A running app cannot
        change to Learn mode, so a check at the start is enough.
        """
        if mode is not GuardMode.LEARN or not self.options.is_production:
            return

        if not self.options.allow_learn_in_production:
            raise BehaviorLockError(
                "BehaviorLock mode is Learn, but the environment is production and allow_learn_in_production "
                "is false. Learn mode allows every access. Set the mode to Audit or Enforce, and record the "
                "profile in tests."
            )

        # An error and not a warning: the guard protects nothing now.
        logger.error(
            "BehaviorLock mode is Learn in the production environment. Learn mode allows every access and adds it "
            "to the profile at %s, so the guard protects nothing, and the requests of an attacker become legal "
            "entries. Set the mode to Audit or Enforce, and record the profile in tests. To stop such a start, "
            "set allow_learn_in_production to false",
            self.profile_location,
        )

    def _warn_about_format(self, mode: GuardMode) -> None:
        """
        Warns about a profile of an older format, in every mode. Warns about a profile of a newer format in
        the modes that start with it: Enforce mode has stopped the start already.
        """
        file_format = self.profile.format
        if file_format is None or file_format == CURRENT_FORMAT:
            return

        if file_format < CURRENT_FORMAT:
            logger.warning(
                "BehaviorLock: the profile at %s has the format %s, and this version writes the format %s. "
                "Record the profile again: %s With the old profile, Enforce mode can block legal requests. "
                "Delete the file before the recording, because Learn mode adds to the entries in the file",
                self.profile_location,
                file_format,
                CURRENT_FORMAT,
                CHANGES_OF_THE_CURRENT_FORMAT,
            )
        elif mode is not GuardMode.ENFORCE:
            logger.warning(
                "BehaviorLock mode is %s, but %s Enforce mode does not start with this profile",
                mode.value,
                self._newer_format(file_format),
            )

    def _newer_format(self, file_format: int) -> str:
        return (
            f"the profile at '{self.profile_location}' has the format {file_format}, and this version of "
            f"BehaviorLock knows only the formats up to {CURRENT_FORMAT}. A newer version of BehaviorLock recorded "
            "it, and an older version cannot check it safely. Update BehaviorLock, or record the profile again "
            "with this version."
        )

    # A wrong database provider is already in the log, as an error of the database check.
    def _warn_about_empty_profile(self, mode: GuardMode) -> None:
        if mode is GuardMode.AUDIT and self._problem is not None and self.profile.endpoint_count == 0:
            logger.warning("BehaviorLock mode is Audit, but %s", self._problem)

    def _warn_about_unprofiled_endpoints(self, mode: GuardMode) -> None:
        """
        Off and Learn mode check nothing, and an empty profile has a message of its own. An endpoint with the
        mode Off is never checked, so it needs no profile.
        """
        if (
            self._coverage_logged
            or self._endpoints is None
            or mode not in (GuardMode.AUDIT, GuardMode.ENFORCE)
            or self.profile.endpoint_count == 0
        ):
            return

        self._coverage_logged = True
        checked = (key for key, own in self._endpoints.items() if own is not GuardMode.OFF)
        unprofiled = self.find_unprofiled(checked)
        if not unprofiled:
            return

        logger.warning(
            "BehaviorLock: the profile at %s does not have %s of the endpoints of the app: %s. "
            "Enforce mode blocks every SQL command and every outbound call of such an endpoint. "
            "Add a legal request for each of them to the recording",
            self.profile_location,
            len(unprofiled),
            describe_endpoints(unprofiled),
        )

    def _find_problem(self, mode: GuardMode) -> str | None:
        """
        Finds the problem once. Outside Learn mode the profile does not change while the app runs, and the
        app keeps its database. So a later change of the mode costs nothing here.
        """
        if not self._problem_known:
            self._problem = self._look_for_problem(mode)
            self._problem_known = True
        return self._problem

    def _look_for_problem(self, mode: GuardMode) -> str | None:
        if mode is GuardMode.LEARN:
            return None

        # An empty profile allows nothing. Most often the file is missing or the path is wrong.
        if self.profile.endpoint_count == 0:
            return (
                f"the profile at '{self.profile_location}' is missing or empty, so it allows no access. "
                "Record the profile in Learn mode and deploy the file with the app, or correct profile_path."
            )

        file_format = self.profile.format
        if file_format is not None and file_format > CURRENT_FORMAT:
            return self._newer_format(file_format)

        for database, match in self._databases.items():
            if match is DatabaseMatch.OTHER_PROVIDER:
                return (
                    f"the profile at '{self.profile_location}' does not fit the database of the app: "
                    f"{self._explain(match, database)}"
                )

        return None


def describe_endpoints(endpoints: list[str], limit: int = 20) -> str:
    """Joins the keys for a log line. A long list ends with the number of keys that are left out."""
    if len(endpoints) <= limit:
        return ", ".join(endpoints)
    return f"{', '.join(endpoints[:limit])} and {len(endpoints) - limit} more"


def _stop_at_exit(reference: weakref.ReferenceType[BehaviorLock]) -> None:
    lock = reference()
    if lock is not None:
        try:
            lock.stop()
        except Exception:
            logger.exception("BehaviorLock failed when the process ended")
