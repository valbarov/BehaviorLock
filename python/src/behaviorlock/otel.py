"""
Counts the violations with OpenTelemetry. It needs the package `opentelemetry-api`.

    metrics = ViolationMetrics()
    lock = BehaviorLock(sinks=[metrics], on_dropped=metrics.dropped)

The names are those of the implementation for .NET, so one dashboard works for both.
"""

from __future__ import annotations

from typing import Any

from opentelemetry import metrics

from ._access import GuardViolation

METER_NAME = "BehaviorLock"
COUNTER_NAME = "behaviorlock.violations"
DROPPED_COUNTER_NAME = "behaviorlock.pending.dropped"
ENDPOINT_TAG = "behaviorlock.endpoint"
KIND_TAG = "behaviorlock.kind"
BLOCKED_TAG = "behaviorlock.blocked"
LIMIT_TAG = "behaviorlock.limit"


class ViolationMetrics:
    """
    A violation sink. It counts every violation in the counter `behaviorlock.violations` of the meter
    `BehaviorLock`. A dashboard then shows how often each endpoint leaves its profile, for example to see
    when Audit mode is quiet enough for Enforce mode.

    The tags are the endpoint, the kind of the access and whether it was blocked. Each of them has few
    values. The key of the access is not a tag: an attacker chooses it, so it has no end of values.
    """

    def __init__(self, meter_provider: Any = None) -> None:
        """`meter_provider` is the provider of OpenTelemetry to use. None means the global one."""
        meter = metrics.get_meter(METER_NAME, meter_provider=meter_provider)
        self._violations = meter.create_counter(
            COUNTER_NAME, unit="{violation}", description="Accesses that are not in the profile of their endpoint."
        )
        self._dropped = meter.create_counter(
            DROPPED_COUNTER_NAME,
            unit="{access}",
            description="Accesses that the pending store did not keep, because of a limit.",
        )

    def report(self, violation: GuardViolation) -> None:
        self._violations.add(
            1,
            {
                ENDPOINT_TAG: violation.endpoint,
                KIND_TAG: violation.access.kind,
                BLOCKED_TAG: violation.blocked,
            },
        )

    def dropped(self, endpoint: str, endpoint_full: bool, count: int) -> None:
        """
        Counts the accesses that the pending store did not keep. Give it to the guard as `on_dropped`. The
        tag `behaviorlock.limit` names the option whose limit was reached.
        """
        limit = "pending_limit_per_endpoint" if endpoint_full else "pending_limit"
        self._dropped.add(count, {ENDPOINT_TAG: endpoint, LIMIT_TAG: limit})
