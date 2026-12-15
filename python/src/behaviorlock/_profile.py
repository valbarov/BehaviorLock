"""The allowed resource accesses per endpoint. See spec/profile-format.md."""

from __future__ import annotations

import re
import threading
from collections.abc import Callable, Iterable, Mapping

from ._access import MAX_LIMIT, ResourceAccess
from ._text import ordinal

# "rows: up to 100 from SELECT ..." gives the kind "rows", the number 100 and the key "from SELECT ...".
# A command that is not normalized can have line breaks, so the key can have them too.
_LIMIT_ENTRY = re.compile(r"\A(?P<kind>[^:]+): up to (?P<number>[0-9]+) (?P<key>.+)\Z", re.DOTALL)

_NO_LIMIT = 2**63 - 1


def _read_limit(entry: str) -> tuple[tuple[str, str], int] | None:
    # Most entries are not limits, and this test is much cheaper than the full match.
    if ": up to " not in entry:
        return None

    match = _LIMIT_ENTRY.match(entry)
    if match is None:
        return None

    number = int(match.group("number"))
    if number > MAX_LIMIT:
        return None

    return (match.group("kind"), match.group("key")), number


class _Entries:
    """The accesses of one endpoint."""

    __slots__ = ("accesses", "limits")

    def __init__(self) -> None:
        # The accesses that must match word for word, in the form of the profile file.
        self.accesses: set[str] = set()
        # The highest number of each limit.
        self.limits: dict[tuple[str, str], int] = {}

    @property
    def count(self) -> int:
        """The number of accesses. A limit counts as one access."""
        return len(self.accesses) + len(self.limits)

    def add(self, entry: str) -> bool:
        """Adds an entry of a profile file. Returns true when it is new, or a higher limit."""
        limit = _read_limit(entry)
        if limit is not None:
            return self.raise_limit(*limit)
        if entry in self.accesses:
            return False
        self.accesses.add(entry)
        return True

    def takes_place(self, entry: str) -> bool:
        """
        True when the entry would raise the count: a new access, or a limit that is not here.
        A higher number for a limit that is here takes no new place.
        """
        limit = _read_limit(entry)
        return entry not in self.accesses if limit is None else limit[0] not in self.limits

    def allows(self, entry: str) -> bool:
        limit = _read_limit(entry)
        if limit is None:
            return entry in self.accesses
        known = self.limits.get(limit[0])
        return known is not None and limit[1] <= known

    def raise_limit(self, limit: tuple[str, str], number: int) -> bool:
        known = self.limits.get(limit)
        if known is not None and number <= known:
            return False
        self.limits[limit] = number
        return True


class EndpointProfile:
    """
    The allowed resource accesses per endpoint. Thread-safe.

    An access must be in the profile word for word. A limit is the exception: the profile keeps the highest
    number of each limit, and every number up to it is allowed.
    """

    def __init__(self, endpoints: Mapping[str, Iterable[str]] | None = None) -> None:
        """Creates a profile, empty or from the entries of a profile file."""
        self._endpoints: dict[str, _Entries] = {}
        self._databases: set[str] = set()
        self._dropped: dict[str, int] = {}
        self._lock = threading.Lock()

        self.format: int | None = None
        """
        The format of the profile file that this profile was read from. None when it is not known: for a
        missing file, and for a file without endpoints.
        """

        for endpoint, entries in (endpoints or {}).items():
            target = self._get_or_add(endpoint)
            for entry in entries:
                target.add(entry)

    @property
    def databases(self) -> list[str]:
        """
        The databases that the profile was recorded with, sorted. Empty when the recording made no SQL access.
        The guard compares them with the database of the app when the app starts.
        """
        with self._lock:
            return sorted(self._databases, key=ordinal)

    def add_database(self, database: str) -> None:
        with self._lock:
            self._databases.add(database)

    @property
    def dropped_accesses(self) -> dict[str, int]:
        """
        Only for pending accesses: the number of accesses per endpoint that were not stored, because the
        endpoint or the whole store had as many accesses as the options allow. The same access counts each
        time it comes. A number here means that the list of the endpoint is not complete, and often that
        the endpoint was attacked. A pending store of your own must keep these numbers with the accesses.
        """
        with self._lock:
            return {endpoint: self._dropped[endpoint] for endpoint in sorted(self._dropped, key=ordinal)}

    def add_dropped_accesses(self, counts: Mapping[str, int], max_endpoints: int = _NO_LIMIT) -> bool:
        """
        Adds to the numbers of accesses that were not stored. A new endpoint is added only while fewer than
        `max_endpoints` endpoints have a number. Returns true when a number changed.
        """
        with self._lock:
            changed = False
            for endpoint, count in counts.items():
                if count < 0:
                    raise ValueError("The number of dropped accesses cannot be negative.")
                if count > 0 and (endpoint in self._dropped or len(self._dropped) < max_endpoints):
                    # The number stops at the highest number of a limit, as in every implementation.
                    known = self._dropped.get(endpoint, 0)
                    total = min(known + count, MAX_LIMIT)
                    if total != known:
                        self._dropped[endpoint] = total
                        changed = True
            return changed

    def add_endpoint(self, endpoint: str) -> None:
        """Registers an endpoint, also when it touches no resources."""
        with self._lock:
            self._get_or_add(endpoint)

    def allow(self, endpoint: str, access: ResourceAccess) -> None:
        """Adds an access. A limit is raised to the number of the access when that number is higher."""
        with self._lock:
            entries = self._get_or_add(endpoint)
            if access.up_to is None:
                entries.accesses.add(str(access))
            else:
                entries.raise_limit((access.kind, access.key), access.up_to)

    def is_allowed(self, endpoint: str, access: ResourceAccess) -> bool:
        """
        True when the access is in the profile. For a limit: true when the profile has this limit and the
        number of the access is not higher.
        """
        with self._lock:
            entries = self._endpoints.get(endpoint)
            if entries is None:
                return False

            if access.up_to is None:
                return str(access) in entries.accesses

            limit = entries.limits.get((access.kind, access.key))
            return limit is not None and access.up_to <= limit

    def limit_of(self, endpoint: str, limit: ResourceAccess) -> int | None:
        """Returns the highest allowed number of this limit, or None when the profile does not have the limit."""
        with self._lock:
            entries = self._endpoints.get(endpoint)
            return None if entries is None else entries.limits.get((limit.kind, limit.key))

    def has_entry_like(self, endpoint: str, access: ResourceAccess) -> bool:
        """
        True when the profile has an entry that this access can be compared with: for a limit the same limit
        with any number, for another access any access of the same kind.
        """
        with self._lock:
            entries = self._endpoints.get(endpoint)
            if entries is None:
                return False

            if access.up_to is not None:
                return (access.kind, access.key) in entries.limits

            prefix = access.kind + ": "
            return any(known.startswith(prefix) for known in entries.accesses)

    def contains_endpoint(self, endpoint: str) -> bool:
        """True when the profile has this endpoint, also when the endpoint has no accesses."""
        with self._lock:
            return endpoint in self._endpoints

    @property
    def endpoint_keys(self) -> list[str]:
        """The keys of all endpoints, sorted."""
        with self._lock:
            return sorted(self._endpoints, key=ordinal)

    @property
    def endpoint_count(self) -> int:
        """The number of endpoints in the profile. Zero means that nothing was recorded or loaded."""
        with self._lock:
            return len(self._endpoints)

    @property
    def access_count(self) -> int:
        """The number of accesses of all endpoints together. A limit counts as one access."""
        with self._lock:
            return sum(entries.count for entries in self._endpoints.values())

    def access_count_of(self, endpoint: str) -> int:
        """The number of accesses of one endpoint. A limit counts as one access."""
        with self._lock:
            entries = self._endpoints.get(endpoint)
            return 0 if entries is None else entries.count

    def merge(
        self,
        other: EndpointProfile,
        at_most: int = _NO_LIMIT,
        at_most_per_endpoint: int = _NO_LIMIT,
        left_out: Callable[[str, bool], None] | None = None,
    ) -> int:
        """
        Adds all endpoints and accesses of the other profile. Of two limits for the same thing, the higher stays.
        Returns the number of accesses that are new or higher. The dropped accesses are not added.

        With `at_most`, a new access is left out when this profile has that many accesses. With
        `at_most_per_endpoint`, a new access is left out when its endpoint has that many. A higher number for
        a limit that is already here takes no new place, so it is always added. `left_out` gets each access
        that is left out: its endpoint, and true when the endpoint was full, or false when the whole profile
        was full. The accesses are added in the sorted order of the other profile, so the result does not
        depend on the order in which they were collected.
        """
        source = other.to_dict()

        with self._lock:
            count = sum(entries.count for entries in self._endpoints.values())
            added = 0

            for endpoint, accesses in source.items():
                target = self._endpoints.get(endpoint)

                # An endpoint without accesses takes no place.
                if not accesses and target is None and count < at_most:
                    self._get_or_add(endpoint)

                for access in accesses:
                    # The endpoint is added only with its first access. So an endpoint whose accesses are all
                    # left out does not appear as an empty entry.
                    if target is None or target.takes_place(access):
                        endpoint_full = (0 if target is None else target.count) >= at_most_per_endpoint
                        if endpoint_full or count >= at_most:
                            if left_out is not None:
                                left_out(endpoint, endpoint_full)
                            continue

                    if target is None:
                        target = self._get_or_add(endpoint)

                    # A higher limit takes the place of the lower one, so it changes the profile but not the count.
                    before = target.count
                    if target.add(access):
                        added += 1
                        count += target.count - before

            return added

    def copy(self) -> EndpointProfile:
        """Returns a new profile with the endpoints, accesses and dropped accesses of this one, without databases."""
        result = EndpointProfile(self.to_dict())
        result.add_dropped_accesses(self.dropped_accesses)
        return result

    def except_(self, other: EndpointProfile) -> EndpointProfile:
        """
        Returns a new profile with the accesses of this profile that the other profile does not allow.
        The dropped accesses stay: only a person decides that the list of an endpoint is complete.
        """
        rest: dict[str, list[str]] = {}
        for endpoint, accesses in self.to_dict().items():
            left = [access for access in accesses if not other._allows(endpoint, access)]
            if left:
                rest[endpoint] = left

        result = EndpointProfile(rest)
        result.add_dropped_accesses(self.dropped_accesses)
        return result

    def to_dict(self) -> dict[str, list[str]]:
        """The endpoints and their accesses as a sorted copy, so that the saved file gives stable diffs."""
        with self._lock:
            copy: dict[str, list[str]] = {}
            for endpoint in sorted(self._endpoints, key=ordinal):
                entries = self._endpoints[endpoint]
                limits = [str(ResourceAccess(kind, key, number)) for (kind, key), number in entries.limits.items()]
                copy[endpoint] = sorted([*entries.accesses, *limits], key=ordinal)
            return copy

    def _allows(self, endpoint: str, entry: str) -> bool:
        with self._lock:
            entries = self._endpoints.get(endpoint)
            return entries is not None and entries.allows(entry)

    def _get_or_add(self, endpoint: str) -> _Entries:
        entries = self._endpoints.get(endpoint)
        if entries is None:
            entries = self._endpoints[endpoint] = _Entries()
        return entries
