# Changelog of BehaviorLock for Python

The versions of this package are not the versions of the packages for .NET. A tag for this package starts
with `py-v`.

## Unreleased

## 0.1.0

The first version.

- The guard for FastAPI and Starlette: one profile for each endpoint, and a 403 response for a blocked
  request.
- SQL of SQLAlchemy 2 engines, sync and async, with the parameter styles of the Python drivers.
- Outbound calls of httpx, httpx2, requests, urllib3 and aiohttp, with each redirect hop.
- Callers, with `lock.caller`.
- Limits for the rows that the app reads, the rows that a command changes, and the size of the response.
- The modes `Off`, `Learn`, `Audit` and `Enforce`, the mode of one endpoint, and a change of the mode while
  the app runs.
- The profile file, the approved file and the pending file of the implementation for .NET, in the format 2.
- Scopes for background jobs, your own checks, your own sinks, and metrics for OpenTelemetry.
