"""
Runs the sample on http://127.0.0.1:8000. Start it in the folder `python/samples`:

    BEHAVIORLOCK_MODE=Enforce python -m sample_api

The mode comes from BEHAVIORLOCK_MODE, and the default is Audit. The profile is the file `behavior.lock.json`
next to this file. The tests record it.
"""

from pathlib import Path

import uvicorn

from behaviorlock import BehaviorLock, BehaviorLockOptions

from .app import create_app
from .network import StubNetwork

if __name__ == "__main__":
    options = BehaviorLockOptions.from_env(base_path=Path(__file__).parent, pending_path="pending.json")
    uvicorn.run(create_app(BehaviorLock(options), transport=StubNetwork()), host="127.0.0.1", port=8000)
