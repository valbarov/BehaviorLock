from __future__ import annotations

from pathlib import Path

import pytest

from behaviorlock import BehaviorLockOptions, GuardMode


def test_defaults_are_those_of_the_other_implementation() -> None:
    options = BehaviorLockOptions()

    assert options.mode is GuardMode.AUDIT
    assert options.profile_path == "behavior.lock.json"
    assert options.pending_path is None
    assert options.pending_limit == 1000
    assert options.pending_limit_per_endpoint_or_default == 50
    assert options.allow_learn_in_production
    assert options.check_callers and options.check_http_clients and options.check_limits and options.enforce_limits
    assert options.sql_shape_cache_size == 1000


def test_limit_per_endpoint_is_never_over_the_limit() -> None:
    assert BehaviorLockOptions(pending_limit=20).pending_limit_per_endpoint_or_default == 20
    assert (
        BehaviorLockOptions(pending_limit=20, pending_limit_per_endpoint=5).pending_limit_per_endpoint_or_default == 5
    )


@pytest.mark.parametrize(
    "values",
    [
        {"pending_limit": 0},
        {"pending_limit_per_endpoint": 0},
        {"pending_limit": 10, "pending_limit_per_endpoint": 11},
        {"sql_shape_cache_size": -1},
        {"endpoint_modes": {"GET /x": GuardMode.LEARN}},
    ],
)
def test_wrong_value_is_an_error(values: dict[str, object]) -> None:
    with pytest.raises(ValueError, match=r"BehaviorLock|Learn"):
        BehaviorLockOptions(**values)  # type: ignore[arg-type]


def test_mode_must_be_a_mode() -> None:
    with pytest.raises(TypeError):
        BehaviorLockOptions(mode="Enforce")  # type: ignore[arg-type]


def test_relative_path_is_resolved_against_the_base_path(tmp_path: Path) -> None:
    options = BehaviorLockOptions(base_path=tmp_path)

    assert options.resolve("a.json") == (tmp_path / "a.json").resolve()
    assert options.resolve(tmp_path / "other" / "b.json") == (tmp_path / "other" / "b.json").resolve()


def test_production_is_read_without_case() -> None:
    assert BehaviorLockOptions(environment=" Production ").is_production
    assert not BehaviorLockOptions(environment="staging").is_production
    assert not BehaviorLockOptions().is_production


def test_from_env_reads_each_kind_of_option() -> None:
    options = BehaviorLockOptions.from_env(
        {
            "BEHAVIORLOCK_MODE": "enforce",
            "BEHAVIORLOCK_ENVIRONMENT": "production",
            "BEHAVIORLOCK_ALLOW_LEARN_IN_PRODUCTION": "false",
            "BEHAVIORLOCK_PENDING_PATH": "pending.json",
            "BEHAVIORLOCK_PENDING_LIMIT": " 200 ",
            "BEHAVIORLOCK_PENDING_LIMIT_PER_ENDPOINT": "7",
            "BEHAVIORLOCK_ENFORCE_LIMITS": "0",
            "BEHAVIORLOCK_REQUEST_ID_HEADER": "x-request-id",
            "OTHER": "1",
        },
        profile_path="p.json",
    )

    assert options.mode is GuardMode.ENFORCE
    assert options.is_production and not options.allow_learn_in_production
    assert options.pending_path == "pending.json"
    assert (options.pending_limit, options.pending_limit_per_endpoint) == (200, 7)
    assert not options.enforce_limits and options.check_limits
    assert options.request_id_header == "x-request-id"
    assert options.profile_path == "p.json"


def test_from_env_without_variables_gives_the_defaults() -> None:
    assert BehaviorLockOptions.from_env({}) == BehaviorLockOptions()
    assert BehaviorLockOptions.from_env({"APP_MODE": "Off"}, prefix="APP_").mode is GuardMode.OFF


@pytest.mark.parametrize(
    ("name", "value"),
    [
        ("BEHAVIORLOCK_MODE", "Enforced"),
        ("BEHAVIORLOCK_MODE", ""),
        ("BEHAVIORLOCK_ENFORCE_LIMITS", "nope"),
        ("BEHAVIORLOCK_PENDING_LIMIT", "many"),
        ("BEHAVIORLOCK_PENDING_LIMIT", "0"),
    ],
)
def test_from_env_fails_on_a_value_that_it_cannot_read(name: str, value: str) -> None:
    # A typing mistake must not turn the guard off or leave it in another mode.
    with pytest.raises(ValueError, match="BehaviorLock"):
        BehaviorLockOptions.from_env({name: value})
