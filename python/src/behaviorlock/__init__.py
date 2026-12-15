"""
BehaviorLock records what each endpoint of a web API does in tests, and blocks everything else in production.

This package is the implementation for Python: the guard for FastAPI and Starlette, SQLAlchemy and the HTTP
clients httpx, requests and aiohttp. The rules that it shares with the other implementations are in the
folder `spec` of the repository.
"""

from ._access import GuardViolation, GuardViolationError, ResourceAccess
from ._commands import CommandShapes, SqlCommandGuard
from ._dialect import DialectRules, ParameterStyle, SqlDialect
from ._guard import (
    AccessGuard,
    GuardContext,
    GuardMode,
    LiveSettings,
    ViolationSink,
    effective_mode,
)
from ._lock import BehaviorLock, BehaviorLockError, DatabaseMatch
from ._normalizer import normalize
from ._options import BehaviorLockOptions
from ._pending import PendingStore
from ._profile import EndpointProfile
from ._profile_file import CURRENT_FORMAT, ProfileFileError, ProfileFileKind
from ._profile_file import read as read_profile
from ._profile_file import write as write_profile

__version__ = "0.1.0"

__all__ = [
    "CURRENT_FORMAT",
    "AccessGuard",
    "BehaviorLock",
    "BehaviorLockError",
    "BehaviorLockOptions",
    "CommandShapes",
    "DatabaseMatch",
    "DialectRules",
    "EndpointProfile",
    "GuardContext",
    "GuardMode",
    "GuardViolation",
    "GuardViolationError",
    "LiveSettings",
    "ParameterStyle",
    "PendingStore",
    "ProfileFileError",
    "ProfileFileKind",
    "ResourceAccess",
    "SqlCommandGuard",
    "SqlDialect",
    "ViolationSink",
    "__version__",
    "effective_mode",
    "normalize",
    "read_profile",
    "write_profile",
]
