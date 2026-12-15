from __future__ import annotations

import os
from pathlib import Path

import pytest

import shop


def pytest_sessionfinish(session: pytest.Session, exitstatus: int) -> None:
    """
    With BEHAVIORLOCK_TEST_NO_SKIP=1 a skipped test fails the run. A test without its server or its driver
    is skipped, so a wrong variable name in the CI workflow would turn the real database tests off without
    a sign.
    """
    reporter = session.config.pluginmanager.get_plugin("terminalreporter")
    skipped = reporter.stats.get("skipped", []) if reporter is not None else []
    if skipped and os.environ.get("BEHAVIORLOCK_TEST_NO_SKIP") == "1" and exitstatus == 0:
        reporter.write_line(f"{len(skipped)} tests were skipped. Every test must run here.", red=True)
        session.exitstatus = pytest.ExitCode.TESTS_FAILED


@pytest.fixture(scope="session")
def recorded(tmp_path_factory: pytest.TempPathFactory) -> Path:
    """The folder with the profile of the sample, recorded once with the legal requests."""
    folder = tmp_path_factory.mktemp("profile")
    shop.record_profile(folder)
    return folder
