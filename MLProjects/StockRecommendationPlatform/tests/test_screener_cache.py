"""Stale-while-revalidate cache behind /v1/momentum/sectors and /v1/value/sectors.

A screener rebuild is a ~121-symbol yfinance fan-out (10-60 s), so an expired entry
must be served immediately while ONE background rebuild replaces it — a visitor
should only ever wait when the process has no result at all."""

from __future__ import annotations

import asyncio
import time

import pytest

import app.main as main_module
from app.main import (
    _SCREENER_BUILD_TASKS,
    _SCREENER_LAST_REFRESH_FAILURE,
    _TTL_CACHE,
    _screener_cache_get_or_build,
)
from app.schemas.agents import MomentumStockRow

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
    assert KEY in _SCREENER_LAST_REFRESH_FAILURE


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


def test_retry_delay_counts_from_the_failure_not_the_start(monkeypatch):
    """A rebuild that takes longer than the retry window must still block retries
    for the full window after it fails."""
    clock = {"now": 1_000.0}
    monkeypatch.setattr(main_module.time, "monotonic", lambda: clock["now"])

    async def slow_failing_build() -> dict:
        clock["now"] += 120  # the rebuild itself outlasts the 60 s retry window
        raise RuntimeError("yahoo down")

    _TTL_CACHE[KEY] = (0.0, {"stale": True})

    async def run():
        lock = asyncio.Lock()
        await _screener_cache_get_or_build(KEY, lock, slow_failing_build)
        await _drain_background_tasks()
        assert _SCREENER_LAST_REFRESH_FAILURE[KEY] == clock["now"]
        clock["now"] += 30  # 30 s after the failure: still inside the window
        await _screener_cache_get_or_build(KEY, lock, slow_failing_build)
        return list(_SCREENER_BUILD_TASKS), len(main_module._SCREENER_BACKGROUND_TASKS)

    in_flight, tasks = asyncio.run(run())
    assert in_flight == [] and tasks == 0


def test_only_one_refresh_in_flight_per_key():
    build = _Builder(results=[{"fresh": True}], delay=0.05)
    _make_stale(KEY, {"stale": True})

    async def run():
        lock = asyncio.Lock()
        async with lock:  # another build holds the lock: refresh is queued, not dropped
            for _ in range(5):
                assert await _screener_cache_get_or_build(KEY, lock, build) == {"stale": True}
            assert set(_SCREENER_BUILD_TASKS) == {KEY}
        await _drain_background_tasks()
        return await _screener_cache_get_or_build(KEY, lock, build)

    assert asyncio.run(run()) == {"fresh": True}
    assert build.calls == 1
    assert _SCREENER_BUILD_TASKS == {}


def _rows(priced: int, total: int = 10, scored: int | None = None) -> dict:
    scored = priced if scored is None else scored
    stocks = [
        MomentumStockRow(
            symbol=f"S{i}",
            close_price=(100.0 if i < priced else None),
            momentum_score=(50.0 if i < scored else None),
        )
        for i in range(total)
    ]
    return {"rows": [("Technology", stocks, {})], "fetched_at": None}


def test_degraded_refresh_keeps_the_better_stale_entry():
    """yfinance failures surface as symbol-only rows, not exceptions — a rebuild that
    lost most prices must not replace a good result."""
    good = _rows(priced=10)
    build = _Builder(results=[_rows(priced=3)])
    _make_stale(KEY, good)

    async def run():
        lock = asyncio.Lock()
        await _screener_cache_get_or_build(KEY, lock, build)
        await _drain_background_tasks()

    asyncio.run(run())
    assert build.calls == 1
    assert _TTL_CACHE[KEY][1] is good
    assert KEY in _SCREENER_LAST_REFRESH_FAILURE


def test_refresh_with_comparable_coverage_replaces_the_entry():
    fresh = _rows(priced=9)
    build = _Builder(results=[fresh])
    _make_stale(KEY, _rows(priced=10))

    async def run():
        lock = asyncio.Lock()
        await _screener_cache_get_or_build(KEY, lock, build)
        await _drain_background_tasks()

    asyncio.run(run())
    assert _TTL_CACHE[KEY][1] is fresh
    assert KEY not in _SCREENER_LAST_REFRESH_FAILURE


def test_refresh_that_keeps_prices_but_loses_scores_is_rejected():
    """A failed history download (momentum) or fundamentals-less .info (value) keeps
    prices but drops the scores — still a degraded rebuild."""
    good = _rows(priced=10, scored=10)
    build = _Builder(results=[_rows(priced=10, scored=2)])
    _make_stale(KEY, good)

    async def run():
        lock = asyncio.Lock()
        await _screener_cache_get_or_build(KEY, lock, build)
        await _drain_background_tasks()

    asyncio.run(run())
    assert _TTL_CACHE[KEY][1] is good
    assert KEY in _SCREENER_LAST_REFRESH_FAILURE


def test_cancelled_request_does_not_cancel_the_build_or_release_the_lock():
    """A client disconnecting mid-build must not cancel the build: its executor work
    would keep running after the lock is released, overlapping the next build."""
    gate = {}

    async def build() -> dict:
        await gate["release"].wait()
        return {"built": True}

    async def run():
        gate["release"] = asyncio.Event()
        lock = asyncio.Lock()
        request = asyncio.create_task(_screener_cache_get_or_build(KEY, lock, build))
        await asyncio.sleep(0.01)
        assert lock.locked()
        request.cancel()
        await asyncio.gather(request, return_exceptions=True)
        assert request.cancelled()
        assert lock.locked()  # the build still owns the lock
        gate["release"].set()
        await _drain_background_tasks()
        return lock.locked()

    assert asyncio.run(run()) is False
    assert _TTL_CACHE[KEY][1] == {"built": True}


def test_build_cancelled_before_it_starts_does_not_leak_its_key():
    build = _Builder()
    _make_stale(KEY, {"stale": True})

    async def run():
        lock = asyncio.Lock()
        await _screener_cache_get_or_build(KEY, lock, build)  # schedules a refresh
        task = _SCREENER_BUILD_TASKS[KEY]
        task.cancel()  # e.g. shutdown, before the task ever ran
        await asyncio.gather(task, return_exceptions=True)

    asyncio.run(run())
    assert build.calls == 0
    assert _SCREENER_BUILD_TASKS == {}


def test_cold_build_failure_reaches_the_request():
    build = _Builder(fail=True)

    async def run():
        await _screener_cache_get_or_build(KEY, asyncio.Lock(), build)

    with pytest.raises(RuntimeError, match="yahoo down"):
        asyncio.run(run())
    assert KEY not in _TTL_CACHE
    assert _SCREENER_BUILD_TASKS == {}


def test_momentum_and_value_builds_share_one_lock():
    """Overlapping yfinance fan-outs lose fundamentals, so the two screeners must
    never build at the same time."""
    assert main_module._VALUE_FETCH_LOCK is main_module._MOMENTUM_FETCH_LOCK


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
