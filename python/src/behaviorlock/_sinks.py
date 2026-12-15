"""The sinks of the package: what happens with an access that is not in the profile."""

from __future__ import annotations

import logging

from ._access import GuardViolation

logger = logging.getLogger("behaviorlock")
"""The logger of the package. Violations are warnings of the logger `behaviorlock.violations`."""

_violations = logging.getLogger("behaviorlock.violations")


class LoggingViolationSink:
    """Writes each violation as a warning to the logger `behaviorlock.violations`."""

    def report(self, violation: GuardViolation) -> None:
        action = "blocked" if violation.blocked else "audit only"

        # Most violations have no hint. Their line stays as it was.
        hint = "" if violation.hint is None else f". {violation.hint}"

        # A guard scope has no request. With the id, support can find the line for a user who got a 403.
        if violation.request_id is None:
            _violations.warning(
                "BehaviorLock violation (%s): endpoint '%s' attempted '%s'%s",
                action,
                violation.endpoint,
                violation.access,
                hint,
            )
        else:
            _violations.warning(
                "BehaviorLock violation (%s): endpoint '%s' attempted '%s' in request %s%s",
                action,
                violation.endpoint,
                violation.access,
                violation.request_id,
                hint,
            )
