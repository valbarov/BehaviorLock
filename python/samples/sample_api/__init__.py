"""A small shop API with deliberate weaknesses. It shows what BehaviorLock stops. Do not copy its code."""

from .app import ADMIN_KEY, USER_KEY, create_app

__all__ = ["ADMIN_KEY", "USER_KEY", "create_app"]
