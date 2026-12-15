"""
Collects the accesses that are not in the profile and gives them to the pending store. A person reviews
that store. A pending access is either a legal path that the tests do not cover, or an attack.
"""

from __future__ import annotations

import os
import socket
import threading
from collections.abc import Callable
from pathlib import Path
from typing import Protocol

from . import _profile_file
from ._access import GuardViolation
from ._profile import EndpointProfile
from ._profile_file import ProfileFileKind
from ._sinks import logger

WRITE_INTERVAL = 10.0
"""The store is updated at most once per interval, in seconds, and once more when the guard stops."""

DroppedListener = Callable[[str, bool, int], None]
"""Gets the accesses that were not kept: the endpoint, true when the endpoint was full, and their number."""


class PendingStore(Protocol):
    """
    Keeps the pending accesses. All instances of an app can share one store. Give the guard your own store
    to keep the accesses in another place than a JSON file, for example in a database.
    """

    @property
    def location(self) -> str | None:
        """Where the accesses are stored, for log messages. None means that the guard collects none."""

    def load(self) -> EndpointProfile:
        """Loads the stored accesses. Returns an empty profile when none are stored."""

    def update(self, change: Callable[[EndpointProfile], EndpointProfile | None]) -> None:
        """
        Changes the stored accesses in one step: reads them, gives them to `change`, and stores the profile
        that it returns. None means that there is nothing to store. No other instance may store accesses
        between the read and the write. The guard calls this on a background thread, at most every
        10 seconds and when it stops. Keep `EndpointProfile.dropped_accesses` with the accesses.
        """


def expand(path: str) -> str:
    """
    Puts the name of the machine in place of `{machine}` and the id of the process in place of `{pid}`.
    So each instance of an app can have a file of its own in a shared folder. Upper and lower case are the
    same. Every other text stays, also other braces.
    """
    for placeholder, value in (("{machine}", socket.gethostname()), ("{pid}", str(os.getpid()))):
        lower = path.lower()
        start = lower.find(placeholder)
        while start >= 0:
            path = path[:start] + value + path[start + len(placeholder) :]
            lower = path.lower()
            start = lower.find(placeholder, start + len(value))
    return path


class JsonFilePendingStore:
    """
    Stores the pending accesses as a JSON file in the format of the profile. Several processes can write the
    same file. Each update holds a lock file next to the pending file, reads the accesses of the others, and
    adds its own. The lock file has the name of the pending file with `.lock` at the end. It is empty and it stays.
    """

    def __init__(self, path: Path | None, *, lock_timeout: float = 5.0) -> None:
        self._path = path
        self._lock_timeout = lock_timeout

    @property
    def location(self) -> str | None:
        return None if self._path is None else str(self._path)

    def load(self) -> EndpointProfile:
        if self._path is None:
            return EndpointProfile()
        return _profile_file.read(self._path, ProfileFileKind.PENDING) or EndpointProfile()

    def update(self, change: Callable[[EndpointProfile], EndpointProfile | None]) -> None:
        if self._path is not None:
            _profile_file.update(self._path, ProfileFileKind.PENDING, self._lock_timeout, change)


class PendingAccesses:
    """
    A sink that collects the violations for the pending store. It does nothing when the store has no location.

    Several instances of the app can share one store. So this class never writes all that it knows: it adds
    only its new accesses to what the store has in that moment. An entry that a person or another instance
    took out of the store is then not put back.

    Each attack attempt can give a new access. So the store keeps at most `limit` accesses, and at most
    `limit_per_endpoint` of one endpoint. An attack on one endpoint then cannot push out the gaps of the other
    endpoints. An access over a limit is not kept, only counted per endpoint. No entry ever pushes out another
    one, so an attacker cannot remove the entries that are there.
    """

    def __init__(
        self,
        store: PendingStore,
        profile: EndpointProfile,
        limit: int,
        limit_per_endpoint: int,
        on_dropped: DroppedListener | None = None,
    ) -> None:
        self._store = store
        self._profile = profile
        self._limit = limit
        self._limit_per_endpoint = limit_per_endpoint
        self._on_dropped = on_dropped
        self.location = store.location

        # Guards the fields below. A request holds it for a moment only: no work on the store is done inside.
        self._lock = threading.Lock()
        # One update of the store at a time. The timer and the stop of the guard can come together.
        self._store_lock = threading.Lock()

        # What the store had at the last update, and what this instance has collected since.
        # An access in it is not collected again, and its size is compared with the limits.
        self._known = EndpointProfile()
        # The accesses that this instance has collected and not stored yet.
        self._unsaved = EndpointProfile()
        # Per endpoint, the accesses that this instance did not collect because of a limit, since the last
        # update. At most `limit` endpoints: an endpoint key can have a method that the client chose.
        self._dropped: dict[str, int] = {}
        # The endpoints whose limit was logged. Each is logged once. At most `limit` endpoints, as above.
        self._full_endpoints: set[str] = set()

        # True when the store has entries that the profile allows now. The next update takes them out.
        self._clean_up = False
        self._limit_reported = False
        self._failure_reported = False

        self._stop = threading.Event()
        self._thread: threading.Thread | None = None

    def report(self, violation: GuardViolation) -> None:
        if self.location is None:
            return

        endpoint = violation.endpoint
        access = violation.access

        with self._lock:
            if self._known.is_allowed(endpoint, access):
                return

            # A higher number for a limit that is known already takes no new place. So it is always kept.
            if access.up_to is not None and self._known.limit_of(endpoint, access) is not None:
                self._known.allow(endpoint, access)
                self._unsaved.allow(endpoint, access)
                return

            # The check of the endpoint is the cheap one. It comes first, because an attack hits it most.
            # The whole store is counted only as long as its warning was not logged.
            endpoint_full = self._known.access_count_of(endpoint) >= self._limit_per_endpoint
            store_full = (not endpoint_full or not self._limit_reported) and self._known.access_count >= self._limit

            if not endpoint_full and not store_full:
                self._known.allow(endpoint, access)
                self._unsaved.allow(endpoint, access)
                return

            if endpoint in self._dropped or len(self._dropped) < self._limit:
                self._dropped[endpoint] = self._dropped.get(endpoint, 0) + 1

            if endpoint_full and len(self._full_endpoints) < self._limit and endpoint not in self._full_endpoints:
                self._full_endpoints.add(endpoint)
                logger.warning(
                    "The endpoint '%s' has reached its limit of %s accesses in the BehaviorLock pending file %s. "
                    "New accesses of this endpoint are not written, only counted in $dropped. "
                    "Many new accesses of one endpoint are often an attack. Review the file and remove its entries",
                    endpoint,
                    self._limit_per_endpoint,
                    self.location,
                )

            if store_full and not self._limit_reported:
                self._limit_reported = True
                logger.warning(
                    "The BehaviorLock pending file %s is full (%s accesses). "
                    "New accesses are not written. Review the file and remove its entries",
                    self.location,
                    self._limit,
                )

        self._count_dropped(endpoint, endpoint_full, 1)

    def write(self) -> None:
        """Updates the store now, if this instance has something new for it."""
        if self.location is None:
            return

        with self._store_lock:
            with self._lock:
                if self._unsaved.access_count == 0 and not self._dropped and not self._clean_up:
                    return

                # Accesses that come during the update go into a new collection, for the next update.
                unsaved, self._unsaved = self._unsaved, EndpointProfile()
                dropped, self._dropped = self._dropped, {}
                clean_up = self._clean_up

            stored: list[EndpointProfile] = []
            left_out: dict[tuple[str, bool], int] = {}

            def change(current: EndpointProfile) -> EndpointProfile | None:
                # The store can call this more than once. So it changes nothing but its result.
                following = current.except_(self._profile) if clean_up else current.copy()
                removed = following.access_count != current.access_count

                # The limits also hold for the accesses of all instances together. Another instance can
                # have filled the store or an endpoint since the last update. What does not fit is counted.
                not_kept: dict[tuple[str, bool], int] = {}

                def count(endpoint: str, endpoint_full: bool) -> None:
                    not_kept[(endpoint, endpoint_full)] = not_kept.get((endpoint, endpoint_full), 0) + 1

                added = following.merge(unsaved, self._limit, self._limit_per_endpoint, count) > 0

                # The numbers of all instances are added: each counts other requests.
                counts = dict(dropped)
                for (endpoint, _), number in not_kept.items():
                    counts[endpoint] = counts.get(endpoint, 0) + number
                counted = following.add_dropped_accesses(counts, self._limit)

                stored[:] = [following]
                left_out.clear()
                left_out.update(not_kept)
                return following if removed or added or counted else None

            try:
                self._store.update(change)
            except Exception:
                # A read-only file system or a store that is down must not stop the app, and it must not
                # lose what was collected. The next interval tries again.
                with self._lock:
                    self._unsaved.merge(unsaved)
                    for endpoint, number in dropped.items():
                        self._dropped[endpoint] = self._dropped.get(endpoint, 0) + number

                if not self._failure_reported:
                    self._failure_reported = True
                    logger.exception(
                        "BehaviorLock cannot write the pending file %s. It keeps the accesses and tries again",
                        self.location,
                    )
                return

            self._failure_reported = False

            with self._lock:
                self._clean_up = False

                # The store has the accesses of all instances now. A store that is full has dropped a part
                # of the new ones, and with this they also stop to count as known here.
                # The copy is for a store that keeps the profile it was given.
                if stored:
                    known = stored[0].copy()
                    known.merge(self._unsaved)
                    self._known = known

            for (endpoint, endpoint_full), number in left_out.items():
                self._count_dropped(endpoint, endpoint_full, number)

    def start(self) -> None:
        """Reads the entries of earlier runs and starts the thread that updates the store."""
        if self.location is None or self._thread is not None:
            return

        logger.info("BehaviorLock writes accesses that are not in the profile to %s", self.location)
        self._read_earlier_entries()

        self._stop.clear()
        self._thread = threading.Thread(target=self._run, name="behaviorlock-pending", daemon=True)
        self._thread.start()

    def stop(self) -> None:
        """Stops the thread and updates the store one more time."""
        thread, self._thread = self._thread, None
        if thread is not None:
            self._stop.set()
            thread.join(timeout=30)
        self.write()

    def _run(self) -> None:
        while not self._stop.wait(WRITE_INTERVAL):
            self.write()

    def _count_dropped(self, endpoint: str, endpoint_full: bool, count: int) -> None:
        if self._on_dropped is not None:
            self._on_dropped(endpoint, endpoint_full, count)

    def _read_earlier_entries(self) -> None:
        """
        Reads the entries of an earlier run and of the other instances, so that they are not collected again.
        Entries that the profile allows now must leave the store: somebody approved them or added a test.
        This only reads. The first update takes them out.
        """
        try:
            earlier = self._store.load()
        except Exception:
            logger.warning(
                "BehaviorLock cannot read the pending file %s. It cannot see which accesses are in it already",
                self.location,
                exc_info=True,
            )
            return

        rest = earlier.except_(self._profile)

        with self._lock:
            self._clean_up = rest.access_count != earlier.access_count
            rest.merge(self._unsaved)
            self._known = rest


def pending_path(path: str | os.PathLike[str] | None, resolve: Callable[[str], Path]) -> Path | None:
    """The full path of the pending file, with the values in place of the placeholders."""
    return None if path is None else resolve(expand(os.fspath(path)))
