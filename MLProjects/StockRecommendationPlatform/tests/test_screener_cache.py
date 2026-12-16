"""Stale-while-revalidate cache behind /v1/momentum/sectors and /v1/value/sectors.

A screener rebuild is a ~121-symbol yfinance fan-out (10-60 s), so an expired entry
must be served immediately while ONE background rebuild replaces it — a visitor
should only ever wait when the process has no result at all."""

from __future__ import annotations

import asyncio
import time

import app.main as main_module
from app.main import (
    _SCREENER_LAST_REFRESH_ATTEMPT,
    _TTL_CACHE,
    _screener_cache_get_or_build,
)

KEY = "test_screener"


class _Builder:
    def __init__(self, results=None, fail=False, delay=0.0):
        self.calls = 0
        self.results = results or []
        self.fail = fail
        self.delay = delay

    async def __call__(self) -> dict:
        self.calls += 1
        if self.delay:
            await asyncio.sleep(self.delay)
        if self.fail:
            raise RuntimeError("yahoo down")
        return self.results[self.calls - 1] if self.results else {"n": self.calls}


async def _drain_background_tasks() -> None:
    while main_module._SCREENER_BACKGROUND_TASKS:
        await asyncio.gather(*list(main_module._SCREENER_BACKGROUND_TASKS), return_exceptions=True)


def _make_stale(key: str, value: dict) -> None:
    _TTL_CACHE[key] = (time.monotonic() - 10_000, value)


def test_cold_cache_builds_once_and_caches():
    build = _Builder()

    async def run():
        lock = asyncio.Lock()
        first = await _screener_cache_get_or_build(KEY, lock, build)
        second = await _screener_cache_get_or_build(KEY, lock, build)
        return first, second

    first, second = asyncio.run(run())
    assert first == second == {"n": 1}
    assert build.calls == 1


def test_concurrent_cold_requests_share_one_build():
    build = _Builder(delay=0.05)

    async def run():
        lock = asyncio.Lock()
        return await asyncio.gather(*(_screener_cache_get_or_build(KEY, lock, build) for _ in range(5)))

    results = asyncio.run(run())
    assert build.calls == 1
    assert all(r == {"n": 1} for r in results)


def test_stale_entry_served_immediately_then_refreshed_in_background():
    build = _Builder(results=[{"fresh": True}], delay=0.05)
    _make_stale(KEY, {"stale": True})

    async def run():
        lock = asyncio.Lock()
        served = await _screener_cache_get_or_build(KEY, lock, build)
        assert build.calls in (0, 1)  # build runs in the background, not inline
        await _drain_background_tasks()
        after = await _screener_cache_get_or_build(KEY, lock, build)
        return served, after

    served, after = asyncio.run(run())
    assert served == {"stale": True}
    assert after == {"fresh": True}
    assert build.calls == 1


def test_failed_refresh_keeps_stale_entry_and_throttles_retries():
    build = _Builder(fail=True)
    _make_stale(KEY, {"stale": True})

    async def run():
        lock = asyncio.Lock()
        a = await _screener_cache_get_or_build(KEY, lock, build)
        await _drain_background_tasks()
        b = await _screener_cache_get_or_build(KEY, lock, build)  # within retry window
        await _drain_background_tasks()
        return a, b

    a, b = asyncio.run(run())
    assert a == b == {"stale": True}
    assert build.calls == 1  # second stale hit didn't start another rebuild
    assert KEY in _SCREENER_LAST_REFRESH_ATTEMPT


def test_refresh_retried_after_retry_window(monkeypatch):
    build = _Builder(fail=True)
    _make_stale(KEY, {"stale": True})
    monkeypatch.setattr(main_module, "_SCREENER_REFRESH_RETRY_SECS", 0)

    async def run():
        lock = asyncio.Lock()
        for _ in range(3):
            await _screener_cache_get_or_build(KEY, lock, build)
            await _drain_background_tasks()

    asyncio.run(run())
    assert build.calls == 3


def test_no_refresh_scheduled_while_a_build_holds_the_lock():
    build = _Builder()
    _make_stale(KEY, {"stale": True})

    async def run():
        lock = asyncio.Lock()
        async with lock:
            served = await _screener_cache_get_or_build(KEY, lock, build)
        await _drain_background_tasks()
        return served

    assert asyncio.run(run()) == {"stale": True}
    assert build.calls == 0
    assert KEY not in _SCREENER_LAST_REFRESH_ATTEMPT


def test_startup_warmup_builds_momentum_then_value(monkeypatch):
    order: list[str] = []

    async def fake_momentum() -> dict:
        order.append("momentum")
        return {"rows": [], "fetched_at": None}

    async def fake_value() -> dict:
        order.append("value")
        return {"rows": [], "fetched_at": None}

    monkeypatch.setattr(main_module, "_build_momentum_sectors_cache", fake_momentum)
    monkeypatch.setattr(main_module, "_build_value_sectors_cache", fake_value)

    asyncio.run(main_module._warm_screener_caches())
    assert order == ["momentum", "value"]
    assert "momentum_sectors_all" in _TTL_CACHE
    assert "value_sectors_all" in _TTL_CACHE


def test_startup_warmup_survives_a_failing_builder(monkeypatch):
    async def boom() -> dict:
        raise RuntimeError("yahoo down")

    async def fake_value() -> dict:
        return {"rows": [], "fetched_at": None}

    monkeypatch.setattr(main_module, "_build_momentum_sectors_cache", boom)
    monkeypatch.setattr(main_module, "_build_value_sectors_cache", fake_value)

    asyncio.run(main_module._warm_screener_caches())
    assert "momentum_sectors_all" not in _TTL_CACHE
    assert "value_sectors_all" in _TTL_CACHE
