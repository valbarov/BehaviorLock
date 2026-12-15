from __future__ import annotations

import contextlib
from pathlib import Path
from typing import Any

from opentelemetry.sdk.metrics import MeterProvider
from opentelemetry.sdk.metrics.export import InMemoryMetricReader

from behaviorlock import BehaviorLock, GuardMode, GuardViolationError, ResourceAccess
from behaviorlock.otel import ViolationMetrics
from shop import write_profile


def points(reader: InMemoryMetricReader) -> dict[str, list[tuple[dict[str, Any], int]]]:
    data = reader.get_metrics_data()
    result: dict[str, list[tuple[dict[str, Any], int]]] = {}
    for resource in data.resource_metrics if data else []:
        for scope in resource.scope_metrics:
            assert scope.scope.name == "BehaviorLock"
            for metric in scope.metrics:
                result[metric.name] = sorted(
                    ((dict(point.attributes), point.value) for point in metric.data.data_points),
                    key=lambda item: sorted(item[0].items(), key=str),
                )
    return result


def test_violations_and_dropped_accesses_are_counted_with_the_names_of_the_other_implementation(tmp_path: Path) -> None:
    write_profile(tmp_path, {"GET /a": ["sql: SELECT 1"]})
    reader = InMemoryMetricReader()
    metrics = ViolationMetrics(MeterProvider(metric_readers=[reader]))
    lock = BehaviorLock(
        mode=GuardMode.AUDIT,
        base_path=tmp_path,
        check_http_clients=False,
        pending_path="pending.json",
        pending_limit=2,
        pending_limit_per_endpoint=1,
        sinks=[metrics],
        on_dropped=metrics.dropped,
    )

    with lock:
        with lock.scope("GET /a"):
            lock.check(ResourceAccess.sql("SELECT 1"))
            lock.check(ResourceAccess.sql("SELECT 2"))
            lock.check(ResourceAccess.sql("SELECT 3"))
            lock.check(ResourceAccess.http("GET", "https://evil.example"))
        with lock.scope("GET /a", GuardMode.ENFORCE), contextlib.suppress(GuardViolationError):
            lock.check(ResourceAccess.sql("SELECT 4"))

    counted = points(reader)
    assert counted["behaviorlock.violations"] == [
        ({"behaviorlock.endpoint": "GET /a", "behaviorlock.kind": "http", "behaviorlock.blocked": False}, 1),
        ({"behaviorlock.endpoint": "GET /a", "behaviorlock.kind": "sql", "behaviorlock.blocked": False}, 2),
        ({"behaviorlock.endpoint": "GET /a", "behaviorlock.kind": "sql", "behaviorlock.blocked": True}, 1),
    ]
    assert counted["behaviorlock.pending.dropped"] == [
        ({"behaviorlock.endpoint": "GET /a", "behaviorlock.limit": "pending_limit_per_endpoint"}, 3),
    ]
