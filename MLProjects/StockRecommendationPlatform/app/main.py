from __future__ import annotations

import asyncio
import json
import time
import uuid
from collections.abc import Awaitable, Callable
from contextlib import asynccontextmanager
from datetime import UTC, date, datetime
from pathlib import Path
from typing import Any

import pandas as pd
import structlog
import yfinance as yf
from fastapi import (
    BackgroundTasks,
    FastAPI,
    HTTPException,
    Query,
    Request,
    WebSocket,
    WebSocketDisconnect,
)
from fastapi.middleware.cors import CORSMiddleware
from fastapi.responses import JSONResponse, StreamingResponse
from slowapi import _rate_limit_exceeded_handler
from slowapi.errors import RateLimitExceeded
from slowapi.middleware import SlowAPIMiddleware
from sqlalchemy import func, select
from sqlalchemy.orm import aliased

import app.error_log as error_log
from app.batch import run_batch_job
from app.config import settings
from app.db.models import AnalysisRun, BatchJob
from app.db.session import get_session, init_engine
from app.ingest import warm_cache
from app.limiter import limiter
from app.middleware import CorrelationIdMiddleware, SecurityHeadersMiddleware
from app.observability import (
    configure_logging,
    configure_otel,
    create_instrumentator,
    get_correlation_id,
)
from app.providers.factory import build_provider
from app.routers import alerts as alerts_router
from app.routers import auth as auth_router
from app.routers import portfolio as portfolio_router
from app.routers import settings as settings_router
from app.routers import watchlists as watchlists_router
from app.schemas.agents import (
    AnalysisHistoryItem,
    AnalysisRunDetail,
    AnalysisRunRequest,
    LiveQuote,
    MarketQuoteRow,
    MomentumSectorsResponse,
    MomentumStockRow,
    SectorMomentum,
    SectorValue,
    SupervisorVerdict,
    ValueSectorsResponse,
    ValueStockRow,
)
from app.schemas.batch import BatchJobRequest, BatchJobResponse, BatchJobStatus
from app.services.claude_service import CLAUDE_MODELS, ClaudeServiceError, get_session_usage
from app.supervisor import Supervisor
from app.universe import COMPOSITION_AS_OF, TOP_10, TOP_100, get_sp500

log = structlog.get_logger(__name__)

# ── Simple TTL cache for expensive provider lookups ───────────────────────────
_TTL_CACHE: dict[str, tuple[float, Any]] = {}
_CACHE_TTL_SECS = 300        # 5 minutes (default: peers, momentum)
_PRICE_HISTORY_TTL_SECS = 60  # 1 minute (price charts — fresher data per analysis)

# Caps concurrent yfinance .info calls in /v1/market/quotes — a 40-symbol Market
# Grid load previously fired all of them at once, which is what trips Yahoo's
# rate limiter (see app/providers/yfinance_provider.py for the same guard on
# the agent-fetch path).
_YF_SUPPLEMENTARY_SEMAPHORE = asyncio.Semaphore(3)
_SUPPLEMENTARY_TTL_SECS = 120       # earnings/market cap/div/exchange/52w/shares change slowly
_SUPPLEMENTARY_FAIL_TTL_SECS = 20   # don't hammer Yahoo while rate-limited, but recover fast


def _cache_get(key: str, ttl: float = _CACHE_TTL_SECS) -> Any | None:
    entry = _TTL_CACHE.get(key)
    if entry and time.monotonic() - entry[0] < ttl:
        return entry[1]
    _TTL_CACHE.pop(key, None)
    return None


def _cache_set(key: str, value: Any) -> None:
    _TTL_CACHE[key] = (time.monotonic(), value)


# ── Stale-while-revalidate cache for the sector screeners ─────────────────────
# A Momentum/Value rebuild fans out ~121 yfinance calls and takes ~10-60 s (longer
# while Yahoo is answering "Invalid Crumb"). With a plain TTL every visitor after the
# 5-minute expiry sat on "Loading…" for that whole rebuild. Instead, once a result
# exists it is always served immediately; an expired one triggers one background
# rebuild that swaps in the fresh result. Only a process with no result at all
# (first request before the startup warm-up finishes) waits for the build.
#
# Every build runs as its own task, one per cache key, that requests only await
# through asyncio.shield(): a client disconnecting can't cancel a build halfway and
# release the build lock while its run_in_executor yfinance calls are still running.
_SCREENER_REFRESH_RETRY_SECS = 60   # after a refresh FAILS, don't start another for this long
# A background rebuild only replaces the current result if it keeps at least this
# share of both the priced and the scored stocks the current result has. yfinance
# failures come back as symbol-only rows or a missing history frame (not exceptions),
# so a Yahoo outage would otherwise "succeed" and swap a good result for a hollow one.
_SCREENER_MIN_COVERAGE_RATIO = 0.8
_SCREENER_LAST_REFRESH_FAILURE: dict[str, float] = {}
_SCREENER_BUILD_TASKS: dict[str, asyncio.Task] = {}
_SCREENER_BACKGROUND_TASKS: set[asyncio.Task] = set()


def _track_background_task(task: asyncio.Task) -> None:
    # Hold a strong reference so the event loop can't garbage-collect a running task.
    _SCREENER_BACKGROUND_TASKS.add(task)
    task.add_done_callback(_SCREENER_BACKGROUND_TASKS.discard)


async def _screener_cache_get_or_build(
    cache_key: str,
    lock: asyncio.Lock,
    build: Callable[[], Awaitable[dict]],
    ttl: float = _CACHE_TTL_SECS,
) -> dict:
    entry = _TTL_CACHE.get(cache_key)
    if entry is not None:
        if time.monotonic() - entry[0] >= ttl and cache_key not in _SCREENER_BUILD_TASKS:
            failed_at = _SCREENER_LAST_REFRESH_FAILURE.get(cache_key)
            if failed_at is None or time.monotonic() - failed_at >= _SCREENER_REFRESH_RETRY_SECS:
                _start_screener_build(cache_key, lock, build, ttl)
        return entry[1]
    return await asyncio.shield(_start_screener_build(cache_key, lock, build, ttl))


def _start_screener_build(
    cache_key: str,
    lock: asyncio.Lock,
    build: Callable[[], Awaitable[dict]],
    ttl: float,
) -> asyncio.Task:
    """Return the key's running build task, starting one if there is none."""
    task = _SCREENER_BUILD_TASKS.get(cache_key)
    if task is not None:
        return task
    task = asyncio.create_task(_run_screener_build(cache_key, lock, build, ttl))
    _SCREENER_BUILD_TASKS[cache_key] = task

    def _done(t: asyncio.Task) -> None:
        # A done-callback, not a finally in the coroutine: it also runs when the task
        # is cancelled before its first step, so the key can't stay marked in flight.
        if _SCREENER_BUILD_TASKS.get(cache_key) is t:
            del _SCREENER_BUILD_TASKS[cache_key]
        if not t.cancelled():
            t.exception()  # mark retrieved: a failed cold build with no waiter left isn't "never retrieved"

    task.add_done_callback(_done)
    _track_background_task(task)
    return task


def _screener_coverage(value: dict) -> tuple[int, int]:
    """(stocks with a price, stocks with a score) in a screener cache entry. The score
    needs history (momentum) or fundamentals (value), so it catches a rebuild that
    still has prices but lost the data the ranking is made from."""
    priced = scored = 0
    for _sector, rows, _etf in value.get("rows") or []:
        for row in rows:
            if getattr(row, "close_price", None) is not None:
                priced += 1
            score = getattr(row, "momentum_score", None)
            if score is None:
                score = getattr(row, "value_score", None)
            if score is not None:
                scored += 1
    return priced, scored


async def _run_screener_build(
    cache_key: str,
    lock: asyncio.Lock,
    build: Callable[[], Awaitable[dict]],
    ttl: float,
) -> dict:
    async with lock:
        entry = _TTL_CACHE.get(cache_key)
        if entry is not None and time.monotonic() - entry[0] < ttl:
            return entry[1]  # refreshed by someone else while we waited for the lock
        try:
            value = await build()
        except Exception as exc:
            if entry is None:
                raise  # cold build: nothing to fall back to, the request gets the error
            _SCREENER_LAST_REFRESH_FAILURE[cache_key] = time.monotonic()
            log.warning("screener_refresh_failed", cache_key=cache_key, error=str(exc))
            return entry[1]  # keep serving the stale entry
        if entry is not None:
            old_priced, old_scored = _screener_coverage(entry[1])
            new_priced, new_scored = _screener_coverage(value)
            if (
                new_priced < old_priced * _SCREENER_MIN_COVERAGE_RATIO
                or new_scored < old_scored * _SCREENER_MIN_COVERAGE_RATIO
            ):
                _SCREENER_LAST_REFRESH_FAILURE[cache_key] = time.monotonic()
                log.warning(
                    "screener_refresh_degraded",
                    cache_key=cache_key,
                    old_priced=old_priced, new_priced=new_priced,
                    old_scored=old_scored, new_scored=new_scored,
                )
                return entry[1]  # keep the better stale entry
        _SCREENER_LAST_REFRESH_FAILURE.pop(cache_key, None)
        _cache_set(cache_key, value)
        return value


async def _warm_screener_caches() -> None:
    # Sequential, not concurrent: overlapping yfinance fan-outs contend for the
    # same session/crumb (see the note in _build_value_sectors_cache).
    for cache_key, lock, build in (
        ("momentum_sectors_all", _MOMENTUM_FETCH_LOCK, _build_momentum_sectors_cache),
        ("value_sectors_all", _VALUE_FETCH_LOCK, _build_value_sectors_cache),
    ):
        try:
            await _screener_cache_get_or_build(cache_key, lock, build)
            log.info("screener_cache_warmed", cache_key=cache_key)
        except Exception as exc:
            log.warning("screener_cache_warm_failed", cache_key=cache_key, error=str(exc))


def _parse_cors_origins(raw: str) -> list[str]:
    if raw.strip() == "*":
        return ["*"]
    return [o.strip() for o in raw.split(",") if o.strip()]


@asynccontextmanager
async def lifespan(app: FastAPI):
    configure_logging()
    configure_otel()
    init_engine()
    if settings.otel_enabled:
        from opentelemetry.instrumentation.sqlalchemy import SQLAlchemyInstrumentor

        from app.db.session import _engine  # type: ignore[attr-defined]
        SQLAlchemyInstrumentor().instrument(engine=_engine)
    if settings.polygon_api_key:
        from app.polygon_ws import init_ws_manager
        init_ws_manager(settings.polygon_api_key)
    if settings.warm_screeners_on_startup:
        _track_background_task(asyncio.create_task(_warm_screener_caches()))
    yield
    pending = list(_SCREENER_BACKGROUND_TASKS)
    for task in pending:
        task.cancel()
    await asyncio.gather(*pending, return_exceptions=True)


app = FastAPI(
    title="Stock Recommendation Platform",
    description="Multi-agent research pipeline with decision aids (not investment advice).",
    version="0.3.0",
    lifespan=lifespan,
)

app.state.limiter = limiter
app.add_exception_handler(RateLimitExceeded, _rate_limit_exceeded_handler)


async def _claude_service_error_handler(request: Request, exc: Exception) -> JSONResponse:
    return JSONResponse(status_code=502, content={"detail": str(exc)})


app.add_exception_handler(ClaudeServiceError, _claude_service_error_handler)

# Registered first = innermost = last to see request (Starlette LIFO)
app.add_middleware(
    CORSMiddleware,
    allow_origins=_parse_cors_origins(settings.cors_origins),
    allow_methods=["*"],
    allow_headers=["*"],
)
app.add_middleware(SlowAPIMiddleware)
app.add_middleware(CorrelationIdMiddleware)
# Registered last = outermost = security headers on ALL responses including 429/404
app.add_middleware(SecurityHeadersMiddleware)

if settings.metrics_enabled:
    _instrumentator = create_instrumentator()
    _instrumentator.instrument(app)
    _instrumentator.expose(app, endpoint="/metrics", include_in_schema=False)
    if settings.otel_enabled:
        from opentelemetry.instrumentation.fastapi import FastAPIInstrumentor
        FastAPIInstrumentor.instrument_app(app)

app.include_router(auth_router.router, prefix="/v1/auth/keys", tags=["auth"])
app.include_router(watchlists_router.router, prefix="/v1/watchlists", tags=["watchlists"])
app.include_router(alerts_router.router, prefix="/v1/alerts", tags=["alerts"])
app.include_router(portfolio_router.router, prefix="/v1/portfolio/positions", tags=["portfolio"])
app.include_router(settings_router.router, prefix="/v1/settings", tags=["settings"])

_supervisor = Supervisor()


def _resolve_universe(req: BatchJobRequest) -> list[str]:
    if req.universe == "top10":
        return list(TOP_10)
    if req.universe == "top100":
        return list(TOP_100)
    if req.universe == "full":
        return get_sp500()
    if req.universe == "custom":
        if not req.symbols:
            raise HTTPException(status_code=422, detail="symbols required when universe=custom")
        return [s.upper().strip() for s in req.symbols]
    raise HTTPException(status_code=422, detail=f"Unknown universe: {req.universe!r}")


def _batch_row_to_response(row: BatchJob) -> BatchJobResponse:
    return BatchJobResponse(
        job_id=row.id,
        status=BatchJobStatus(row.status),
        universe=row.universe,
        total_symbols=row.total_symbols,
        completed_symbols=row.completed_symbols,
        failed_symbols=row.failed_symbols,
        composition_as_of=row.composition_as_of.isoformat() if row.composition_as_of else None,
        requested_at=row.requested_at,
        finished_at=row.finished_at,
    )


@app.get("/healthz")
def healthz() -> dict[str, str]:
    return {"status": "ok"}


_README_PATH = Path(__file__).resolve().parent.parent / "README.md"


@app.get("/v1/docs/readme")
def get_readme() -> dict[str, str]:
    """Serves the project README so the frontend /docs page always shows the live file."""
    if not _README_PATH.exists():
        raise HTTPException(status_code=404, detail="README.md not found")
    return {"content": _README_PATH.read_text(encoding="utf-8")}


@app.post("/v1/analysis/run", response_model=SupervisorVerdict)
@limiter.limit(settings.rate_limit_analysis)
async def run_analysis(request: Request, req: AnalysisRunRequest) -> SupervisorVerdict:
    """Run all specialist agents + supervisor; includes decision_aids for stock vs options.
    Hypothetical research only — not investment advice."""
    return await _supervisor.run_analysis(req)


@app.get("/v1/analysis/run/{symbol}", response_model=SupervisorVerdict)
@limiter.limit(settings.rate_limit_analysis)
async def run_analysis_get(
    request: Request,
    symbol: str,
    portfolio_value_usd: float | None = None,
    max_risk_per_trade_pct: float | None = None,
    claude_model: str | None = None,
) -> SupervisorVerdict:
    """GET convenience wrapper for quick testing. Hypothetical research only — not investment advice."""
    return await _supervisor.run_analysis(
        AnalysisRunRequest(
            symbol=symbol,
            portfolio_value_usd=portfolio_value_usd,
            max_risk_per_trade_pct=max_risk_per_trade_pct,
            claude_model=claude_model,
        )
    )


@app.get("/v1/analysis/stream/{symbol}")
@limiter.limit(settings.rate_limit_analysis)
async def stream_analysis_sse(
    request: Request,
    symbol: str,
    portfolio_value_usd: float | None = None,
    max_risk_per_trade_pct: float | None = None,
    claude_model: str | None = None,
) -> StreamingResponse:
    """SSE stream: yields agent_done events as each agent completes, then the full verdict."""
    req = AnalysisRunRequest(
        symbol=symbol,
        portfolio_value_usd=portfolio_value_usd,
        max_risk_per_trade_pct=max_risk_per_trade_pct,
        claude_model=claude_model,
    )

    async def _generate():
        try:
            async for event in _supervisor.stream_analysis(req):
                yield f"data: {json.dumps(event)}\n\n"
        except Exception as exc:
            log.warning("stream_analysis_error", error=str(exc))
            yield f"data: {json.dumps({'type': 'error', 'message': str(exc)})}\n\n"

    # Starlette CORSMiddleware does not inject headers into StreamingResponse.
    # Mirror the origin back explicitly when it is in the allowed list.
    allowed = _parse_cors_origins(settings.cors_origins)
    origin = request.headers.get("origin", "")
    cors_origin = origin if (origin in allowed or "*" in allowed) else ""

    sse_headers: dict[str, str] = {
        "Cache-Control": "no-cache",
        "X-Accel-Buffering": "no",
    }
    if cors_origin:
        sse_headers["Access-Control-Allow-Origin"] = cors_origin
        sse_headers["Vary"] = "Origin"

    return StreamingResponse(_generate(), media_type="text/event-stream", headers=sse_headers)


@app.get("/v1/quote/live/{symbol}", response_model=LiveQuote)
@limiter.limit("30/minute")
async def get_live_quote(request: Request, symbol: str) -> LiveQuote:
    """Live quote via configured provider (Polygon when API key is set, yfinance otherwise)."""
    sym = symbol.upper().strip()
    provider = build_provider()
    try:
        data = await provider.get_quote(sym)
        return LiveQuote(
            symbol=sym,
            open_price=data.get("open_price"),
            current=data.get("last_price"),
            previous_close=data.get("previous_close"),
            day_change_pct=data.get("day_change_pct"),
            volume=data.get("volume"),
            market_state=data.get("market_state"),
        )
    except Exception:
        return LiveQuote(symbol=sym)


@app.websocket("/v1/ws/quote/{symbol}")
async def ws_live_quote(websocket: WebSocket, symbol: str) -> None:
    """Real-time per-second price updates via Polygon WebSocket relay.
    Closes with 1013 (Try Again Later) when Polygon is not configured."""
    if not settings.polygon_api_key:
        await websocket.close(code=1013, reason="Polygon API key not configured")
        return
    from app.polygon_ws import get_ws_manager
    manager = get_ws_manager()
    if manager is None:
        await websocket.close(code=1013, reason="WS manager not initialised")
        return
    sym = symbol.upper().strip()
    await websocket.accept()
    await manager.subscribe(sym, websocket)
    try:
        while True:
            await websocket.receive_text()   # discard client pings; keeps conn alive
    except WebSocketDisconnect:
        pass
    finally:
        await manager.unsubscribe(sym, websocket)


@app.websocket("/v1/ws/market-grid")
async def ws_market_grid(
    websocket: WebSocket,
    symbols: str = Query(default=""),
) -> None:
    """Real-time price updates for multiple symbols in one WebSocket connection.

    Subscribes the client to all requested symbols via the Polygon relay.
    Each price event has the same shape as /v1/ws/quote/{symbol}.
    Requires POLYGON_API_KEY (Starter plan = 15-min delayed feed).
    """
    if not settings.polygon_api_key:
        await websocket.close(code=1013, reason="Polygon API key not configured")
        return
    from app.polygon_ws import get_ws_manager
    manager = get_ws_manager()
    if manager is None:
        await websocket.close(code=1013, reason="WS manager not initialised")
        return
    sym_list = [s.strip().upper() for s in symbols.split(",") if s.strip()]
    if not sym_list:
        await websocket.close(code=1008, reason="No symbols provided")
        return
    await websocket.accept()
    for sym in sym_list:
        await manager.subscribe(sym, websocket)
    try:
        while True:
            await websocket.receive_text()
    except WebSocketDisconnect:
        pass
    finally:
        for sym in sym_list:
            await manager.unsubscribe(sym, websocket)


@app.get("/v1/market/quotes", response_model=list[MarketQuoteRow])
@limiter.limit("120/minute")
async def get_market_quotes(
    request: Request,
    symbols: str = Query(..., description="Comma-separated symbols, max 50"),
) -> list[MarketQuoteRow]:
    """Batch quote fetch for the market-grid UI.

    Prices come from Polygon batch snapshot (reliable, one API call).
    Supplementary fields (earnings, dividends, 52-wk, market cap) come from yfinance.
    """
    sym_list = [s.strip().upper() for s in symbols.split(",") if s.strip()]
    if not sym_list:
        return []
    if len(sym_list) > 50:
        raise HTTPException(status_code=422, detail="Maximum 50 symbols per request")

    # ── Step 1: Polygon batch snapshot for reliable price data ────────────────
    polygon_prices: dict[str, dict] = {}
    if settings.polygon_api_key:
        try:
            from app.providers.polygon_provider import PolygonProvider
            _poly = PolygonProvider(api_key=settings.polygon_api_key)
            raw = await _poly._get(
                "/v2/snapshot/locale/us/markets/stocks/tickers",
                tickers=",".join(sym_list),
            )
            for t in raw.get("tickers") or []:
                sym = t.get("ticker", "")
                day  = t.get("day") or {}
                lt   = t.get("lastTrade") or {}
                prev = t.get("prevDay") or {}
                polygon_prices[sym] = {
                    "last_price": lt.get("p") or day.get("c"),
                    "change":     t.get("todaysChange"),
                    "prev_close": prev.get("c"),
                }
            await _poly.aclose()
        except Exception:
            pass  # fall through to yfinance prices below

    # ── Step 2: yfinance for supplementary fields Polygon doesn't carry ───────
    def _fetch_supplementary(sym: str) -> dict:
        try:
            _ticker = yf.Ticker(sym)
            info = _ticker.info or {}
            earnings_date: str | None = None
            for key in ("earningsTimestamp", "earningsDate"):
                val = info.get(key)
                if val is None:
                    continue
                ts = val[0] if isinstance(val, list) else val
                if isinstance(ts, (int, float)) and ts > 0:
                    earnings_date = datetime.fromtimestamp(ts, tz=UTC).strftime("%Y/%m/%d")
                    break
            div_payment_date: str | None = None
            dd = info.get("dividendDate")
            if isinstance(dd, (int, float)) and dd > 0:
                div_payment_date = datetime.fromtimestamp(dd, tz=UTC).strftime("%Y-%m-%d")
            yf_price = info.get("regularMarketPrice") or info.get("currentPrice")
            yf_prev  = info.get("regularMarketPreviousClose") or info.get("previousClose")
            yf_chg   = info.get("regularMarketChange")
            if yf_chg is None and yf_price and yf_prev and yf_prev > 0:
                yf_chg = yf_price - yf_prev

            # Pre-market: use live preMarketPrice if available (before 9:30 AM ET).
            # During regular hours fall back to today's open vs previous close —
            # this shows the gap that pre-market activity created.
            pre_mkt_price  = info.get("preMarketPrice")
            pre_mkt_change = info.get("preMarketChange")
            if pre_mkt_price is None:
                open_price = info.get("regularMarketOpen") or info.get("open")
                if open_price and yf_prev and yf_prev > 0:
                    pre_mkt_price  = open_price
                    pre_mkt_change = open_price - yf_prev

            # Post-market: use live postMarketPrice if available (after 4 PM ET).
            # During regular hours fall back to yesterday's after-hours adjusted
            # close (fast_info.previous_close) vs the regular session close —
            # this shows how the stock moved in yesterday's after-hours session.
            post_mkt_price  = info.get("postMarketPrice")
            post_mkt_change = info.get("postMarketChange")
            if post_mkt_price is None:
                try:
                    ah_close = _ticker.fast_info.previous_close  # AH-adjusted prev close
                    reg_close = info.get("regularMarketPreviousClose") or yf_prev
                    if ah_close and reg_close and reg_close > 0:
                        post_mkt_price  = ah_close
                        post_mkt_change = ah_close - reg_close
                except Exception:
                    pass

            return {
                "yf_last_price":   yf_price,
                "yf_change":       yf_chg,
                "pre_mkt_price":   pre_mkt_price,
                "pre_mkt_change":  pre_mkt_change,
                "post_mkt_price":  post_mkt_price,
                "post_mkt_change": post_mkt_change,
                "earnings_date":   earnings_date,
                "market_cap":      info.get("marketCap"),
                "div_payment_date": div_payment_date,
                "exchange":        info.get("exchange"),
                "week_52_high":    info.get("fiftyTwoWeekHigh"),
                "week_52_low":     info.get("fiftyTwoWeekLow"),
                "shares_outstanding": info.get("sharesOutstanding"),
            }
        except Exception as exc:
            log.warning("yfinance_supplementary_fetch_failed", symbol=sym, error=str(exc))
            return {}

    loop = asyncio.get_event_loop()

    async def _fetch_supplementary_limited(sym: str) -> dict:
        # Market Grid polls this endpoint every 10s by default (see MarketGrid.tsx
        # intervalSec), and these fields (earnings, market cap, div date, exchange,
        # 52w range, shares) barely change intraday — cache per symbol so repeated
        # polls (and multiple open tabs) don't re-hit yfinance every 10s, which is
        # what was tripping Yahoo's rate limiter. Failed fetches get a short TTL so
        # we don't hammer Yahoo while already rate-limited, but recover quickly once
        # it clears.
        cache_key = f"yf_supplementary:{sym}"
        entry = _TTL_CACHE.get(cache_key)
        if entry is not None:
            cached_value = entry[1]
            ttl = _SUPPLEMENTARY_TTL_SECS if cached_value else _SUPPLEMENTARY_FAIL_TTL_SECS
            if time.monotonic() - entry[0] < ttl:
                return cached_value

        # Yahoo Finance rate-limits aggressively — cap concurrent .info calls,
        # same guard as app/providers/yfinance_provider.py uses for agent fetches.
        async with _YF_SUPPLEMENTARY_SEMAPHORE:
            data = await loop.run_in_executor(None, _fetch_supplementary, sym)
        _cache_set(cache_key, data)
        return data

    supp_list = await asyncio.gather(*(_fetch_supplementary_limited(s) for s in sym_list))
    supp_map  = {sym: data for sym, data in zip(sym_list, supp_list)}

    # ── Step 3: Merge — Polygon prices take priority over yfinance ────────────
    now = datetime.now(tz=UTC)
    results = []
    for sym in sym_list:
        poly = polygon_prices.get(sym, {})
        supp = supp_map.get(sym, {})
        price_source = "polygon" if sym in polygon_prices and polygon_prices[sym].get("last_price") else "yfinance"
        results.append(MarketQuoteRow(
            symbol=sym,
            last_price=poly.get("last_price") or supp.get("yf_last_price"),
            change=poly.get("change") or supp.get("yf_change"),
            pre_mkt_price=supp.get("pre_mkt_price"),
            pre_mkt_change=supp.get("pre_mkt_change"),
            post_mkt_price=supp.get("post_mkt_price"),
            post_mkt_change=supp.get("post_mkt_change"),
            earnings_date=supp.get("earnings_date"),
            market_cap=supp.get("market_cap"),
            div_payment_date=supp.get("div_payment_date"),
            exchange=supp.get("exchange"),
            week_52_high=supp.get("week_52_high"),
            week_52_low=supp.get("week_52_low"),
            shares_outstanding=supp.get("shares_outstanding"),
            price_source=price_source,
            fetched_at_utc=now,
        ))
    return results


@app.get("/v1/market/mode")
async def get_market_mode() -> dict:
    """Return the current Polygon WebSocket feed mode and connection status."""
    from app.polygon_ws import get_ws_manager
    manager = get_ws_manager()
    realtime = manager.realtime if manager else False
    ws_status_code = manager.ws_status_code if manager else "offline"
    ws_connected   = manager.ws_connected   if manager else False
    return {
        "realtime":     realtime,
        "ws_url":       manager.ws_url() if manager else None,
        "label":        "Real-time" if realtime else "15-min delay",
        "ws_status":    ws_status_code,
        "ws_connected": ws_connected,
    }


@app.post("/v1/market/mode")
async def set_market_mode(realtime: bool = Query(..., description="true = real-time feed, false = 15-min delayed")) -> dict:
    """Switch the Polygon WebSocket between real-time and delayed feeds.

    Real-time requires socket.polygon.io access (Polygon Developer plan or higher).
    If auth fails, the server auto-reverts to delayed feed and sets ws_status=auth_failed_reverted.
    Delayed works on Stocks Starter plan (delayed.polygon.io).
    """
    from app.polygon_ws import get_ws_manager
    manager = get_ws_manager()
    if manager:
        await manager.set_mode(realtime)
    ws_status_code = manager.ws_status_code if manager else "offline"
    return {
        "realtime":  realtime,
        "label":     "Real-time" if realtime else "15-min delay",
        "ws_status": ws_status_code,
    }


@app.post("/v1/analysis/batch", response_model=BatchJobResponse, status_code=202)
@limiter.limit(settings.rate_limit_batch)
async def start_batch(
    request: Request,
    req: BatchJobRequest,
    background_tasks: BackgroundTasks,
) -> BatchJobResponse:
    """Submit a batch analysis job across a universe slice. Returns immediately with job_id."""
    # Idempotency: re-submit with same batch_key returns existing non-failed job
    if req.batch_key:
        async for session in get_session():
            result = await session.execute(
                select(BatchJob).where(BatchJob.batch_key == req.batch_key)
            )
            existing = result.scalar_one_or_none()
            if existing is not None and existing.status != "failed":
                return _batch_row_to_response(existing)

    symbols = _resolve_universe(req)
    job_id = uuid.uuid4()

    async for session in get_session():
        job = BatchJob(
            id=job_id,
            status="pending",
            universe=req.universe,
            total_symbols=len(symbols),
            batch_key=req.batch_key,
            symbols_json=symbols,
            composition_as_of=date.fromisoformat(COMPOSITION_AS_OF),
        )
        session.add(job)
        await session.commit()

    background_tasks.add_task(
        run_batch_job,
        job_id,
        symbols,
        req.portfolio_value_usd,
        req.max_risk_per_trade_pct,
        get_correlation_id(),
    )

    return BatchJobResponse(
        job_id=job_id,
        status=BatchJobStatus.pending,
        universe=req.universe,
        total_symbols=len(symbols),
        completed_symbols=0,
        failed_symbols=0,
        composition_as_of=COMPOSITION_AS_OF,
    )


@app.get("/v1/analysis/batch/{job_id}", response_model=BatchJobResponse)
@limiter.limit(settings.rate_limit_default)
async def get_batch_status(request: Request, job_id: uuid.UUID) -> BatchJobResponse:
    """Poll batch job status and counters."""
    async for session in get_session():
        row = await session.get(BatchJob, job_id)
        if row is None:
            raise HTTPException(status_code=404, detail="Batch job not found")
        return _batch_row_to_response(row)


@app.get("/v1/analysis/history/latest", response_model=dict[str, AnalysisHistoryItem | None])
@limiter.limit(settings.rate_limit_default)
async def get_latest_analysis_per_symbol(
    request: Request,
    symbols: str = Query(..., min_length=1),
) -> dict[str, AnalysisHistoryItem | None]:
    """Return the most recent completed analysis run for each requested symbol
    in a single query — avoids one /v1/analysis/history/{symbol} call per row
    when a UI (e.g. a watchlist) needs "does this symbol have a saved report"
    for a whole list of symbols at once."""
    syms = sorted({s.upper().strip() for s in symbols.split(",") if s.strip()})
    if not syms:
        return {}
    if len(syms) > 100:
        raise HTTPException(status_code=400, detail="Too many symbols (max 100)")

    out: dict[str, AnalysisHistoryItem | None] = dict.fromkeys(syms)
    async for session in get_session():
        rn = (
            func.row_number()
            .over(
                partition_by=AnalysisRun.symbol,
                # id.desc() as a tie-breaker only guarantees a stable, repeatable
                # pick when two runs share a started_at — not that the tied id is
                # truly the later one (ids are random uuid4, not time-ordered).
                order_by=(AnalysisRun.started_at.desc(), AnalysisRun.id.desc()),
            )
            .label("rn")
        )
        ranked = (
            select(AnalysisRun, rn)
            .where(AnalysisRun.symbol.in_(syms), AnalysisRun.status == "complete")
            .subquery()
        )
        latest = aliased(AnalysisRun, ranked)
        rows = (
            await session.execute(select(latest).where(ranked.c.rn == 1))
        ).scalars().all()
        for row in rows:
            score: float | None = None
            if row.verdict_json:
                try:
                    score = row.verdict_json["decision_aids"]["stock_vs_options_score"]
                except (KeyError, TypeError):
                    pass
            out[row.symbol] = AnalysisHistoryItem(
                run_id=row.id,
                symbol=row.symbol,
                started_at=row.started_at,
                finished_at=row.finished_at,
                instrument_recommendation=row.instrument_recommendation,
                confidence_note=row.confidence_note,
                last_price=row.last_price,
                stock_vs_options_score=score,
                status=row.status,
            )
    return out


@app.get("/v1/analysis/history/{symbol}", response_model=list[AnalysisHistoryItem])
@limiter.limit(settings.rate_limit_default)
async def get_analysis_history(
    request: Request,
    symbol: str,
    limit: int = Query(default=20, ge=1, le=100),
) -> list[AnalysisHistoryItem]:
    """Return the N most recent completed analysis runs for a symbol."""
    sym = symbol.upper().strip()
    async for session in get_session():
        result = await session.execute(
            select(AnalysisRun)
            .where(AnalysisRun.symbol == sym, AnalysisRun.status == "complete")
            .order_by(AnalysisRun.started_at.desc())
            .limit(limit)
        )
        rows = result.scalars().all()
        items: list[AnalysisHistoryItem] = []
        for row in rows:
            score: float | None = None
            if row.verdict_json:
                try:
                    score = row.verdict_json["decision_aids"]["stock_vs_options_score"]
                except (KeyError, TypeError):
                    pass
            items.append(
                AnalysisHistoryItem(
                    run_id=row.id,
                    symbol=row.symbol,
                    started_at=row.started_at,
                    finished_at=row.finished_at,
                    instrument_recommendation=row.instrument_recommendation,
                    confidence_note=row.confidence_note,
                    last_price=row.last_price,
                    stock_vs_options_score=score,
                    status=row.status,
                )
            )
        return items


@app.get("/v1/analysis/history", response_model=list[AnalysisHistoryItem])
@limiter.limit(settings.rate_limit_default)
async def get_all_analysis_history(
    request: Request,
    limit: int = Query(default=50, ge=1, le=200),
    symbol: str | None = Query(default=None),
) -> list[AnalysisHistoryItem]:
    """Return the N most recent completed analysis runs across all symbols."""
    async for session in get_session():
        q = select(AnalysisRun).where(AnalysisRun.status == "complete")
        if symbol:
            q = q.where(AnalysisRun.symbol == symbol.upper().strip())
        q = q.order_by(AnalysisRun.started_at.desc()).limit(limit)
        rows = (await session.execute(q)).scalars().all()
        items: list[AnalysisHistoryItem] = []
        for row in rows:
            score: float | None = None
            if row.verdict_json:
                try:
                    score = row.verdict_json["decision_aids"]["stock_vs_options_score"]
                except (KeyError, TypeError):
                    pass
            items.append(
                AnalysisHistoryItem(
                    run_id=row.id,
                    symbol=row.symbol,
                    started_at=row.started_at,
                    finished_at=row.finished_at,
                    instrument_recommendation=row.instrument_recommendation,
                    confidence_note=row.confidence_note,
                    last_price=row.last_price,
                    stock_vs_options_score=score,
                    status=row.status,
                )
            )
        return items


@app.get("/v1/analysis/history/detail/{run_id}", response_model=AnalysisRunDetail)
@limiter.limit(settings.rate_limit_default)
async def get_analysis_run_detail(request: Request, run_id: uuid.UUID) -> AnalysisRunDetail:
    """Return the full saved report for one past analysis run, so the UI can
    show it without re-running (and re-billing) the analysis."""
    async for session in get_session():
        row = await session.get(AnalysisRun, run_id)
        if row is None or row.status != "complete":
            raise HTTPException(status_code=404, detail="Analysis run not found or not yet complete")
        return AnalysisRunDetail(
            run_id=row.id,
            symbol=row.symbol,
            status=row.status,
            started_at=row.started_at,
            finished_at=row.finished_at,
            last_price=row.last_price,
            portfolio_value_usd=row.portfolio_value_usd,
            max_risk_per_trade_pct=row.max_risk_per_trade_pct,
            verdict=row.verdict_json,
        )
    raise HTTPException(status_code=404, detail="Analysis run not found")


@app.get("/v1/price-history/{symbol}")
@limiter.limit(settings.rate_limit_default)
async def get_price_history(
    request: Request,
    symbol: str,
    period: str = Query(default="3mo", pattern="^(1mo|3mo|6mo|1y)$"),
) -> dict:
    """OHLCV price history for a symbol, used by the mini price chart."""
    sym = symbol.upper().strip()
    cache_key = f"price_history:{sym}:{period}"
    cached = _cache_get(cache_key, ttl=_PRICE_HISTORY_TTL_SECS)
    if cached is not None:
        return cached

    provider = build_provider()
    try:
        hist = await provider.get_price_history(sym, period)
    except Exception as exc:
        raise HTTPException(500, f"Price history fetch failed: {exc}") from exc
    if hist is None or hist.empty:
        raise HTTPException(404, "No price history data available")
    hist = hist.reset_index()
    date_col = "Date" if "Date" in hist.columns else hist.columns[0]
    records = []
    for _, row in hist.iterrows():
        records.append({
            "date": str(row[date_col])[:10],
            "open":  round(float(row["Open"]),  2) if "Open"  in hist.columns else None,
            "high":  round(float(row["High"]),  2) if "High"  in hist.columns else None,
            "low":   round(float(row["Low"]),   2) if "Low"   in hist.columns else None,
            "close": round(float(row["Close"]), 2) if "Close" in hist.columns else None,
            "volume": int(row["Volume"])           if "Volume" in hist.columns else None,
        })
    result = {"symbol": sym, "period": period, "data": records}
    _cache_set(cache_key, result)
    return result


@app.get("/v1/correlation")
@limiter.limit(settings.rate_limit_default)
async def get_correlation(
    request: Request,
    symbols: str = Query(..., description="Comma-separated symbols, max 10"),
    period: str = Query("3mo", pattern="^(1mo|3mo|6mo|1y)$"),
) -> dict:
    """Pairwise Pearson correlation of daily returns for the given symbols."""
    syms = [s.upper().strip() for s in symbols.split(",") if s.strip()][:10]
    if len(syms) < 2:
        raise HTTPException(400, "At least 2 symbols required")

    cache_key = f"correlation:{','.join(sorted(syms))}:{period}"
    cached = _cache_get(cache_key, ttl=_PRICE_HISTORY_TTL_SECS)
    if cached is not None:
        return cached

    loop = asyncio.get_event_loop()
    try:
        raw = await loop.run_in_executor(
            None,
            lambda: yf.download(
                syms, period=period, interval="1d",
                auto_adjust=True, progress=False, threads=True,
            ),
        )
    except Exception as exc:
        raise HTTPException(500, f"Data fetch failed: {exc}") from exc

    if isinstance(raw.columns, pd.MultiIndex):
        closes = raw["Close"]
    else:
        closes = raw.rename(columns={"Close": syms[0]})[syms[:1]]

    closes = closes[[c for c in syms if c in closes.columns]].dropna(how="all")
    returns = closes.pct_change().dropna(how="all")
    corr = returns.corr().round(4)

    matrix: dict[str, dict[str, float | None]] = {}
    present = [str(s) for s in corr.index]
    for s1 in present:
        matrix[s1] = {
            s2: (float(corr.loc[s1, s2]) if pd.notna(corr.loc[s1, s2]) else None)
            for s2 in present
        }

    result = {"symbols": present, "period": period, "matrix": matrix}
    _cache_set(cache_key, result)
    return result


# Hardcoded sector → representative peer tickers (top liquid names per sector)
_SECTOR_PEERS: dict[str, list[str]] = {
    "Technology":             ["AAPL", "MSFT", "NVDA", "GOOGL", "META"],
    "Consumer Cyclical":      ["AMZN", "TSLA", "HD", "NKE", "SBUX"],
    "Communication Services": ["GOOGL", "META", "NFLX", "DIS", "T"],
    "Healthcare":             ["JNJ", "UNH", "PFE", "ABBV", "MRK"],
    "Financials":             ["JPM", "BAC", "WFC", "GS", "MS"],
    "Industrials":            ["CAT", "BA", "HON", "UPS", "RTX"],
    "Consumer Defensive":     ["PG", "KO", "PEP", "WMT", "COST"],
    "Energy":                 ["XOM", "CVX", "COP", "SLB", "EOG"],
    "Basic Materials":        ["LIN", "APD", "ECL", "NEM", "FCX"],
    "Real Estate":            ["AMT", "PLD", "CCI", "EQIX", "SPG"],
    "Utilities":              ["NEE", "DUK", "SO", "D", "AEP"],
}


@app.get("/v1/peers/{symbol}")
@limiter.limit(settings.rate_limit_default)
async def get_peers(request: Request, symbol: str) -> dict:
    """Return sector peer comparison data (PE, market cap, YTD return)."""
    sym = symbol.upper().strip()
    cache_key = f"peers:{sym}"
    cached = _cache_get(cache_key)
    if cached is not None:
        return cached

    loop = asyncio.get_event_loop()

    def _fetch_one(t: str) -> dict:
        try:
            ticker = yf.Ticker(t)
            info = ticker.info
            hist = ticker.history(period="ytd")
            ytd_return = None
            if not hist.empty and len(hist) >= 2:
                ytd_return = round((hist["Close"].iloc[-1] / hist["Close"].iloc[0] - 1) * 100, 2)
            return {
                "symbol":     t,
                "name":       info.get("shortName") or info.get("longName") or t,
                "price":      info.get("currentPrice") or info.get("regularMarketPrice"),
                "market_cap": info.get("marketCap"),
                "pe_ratio":   info.get("trailingPE"),
                "forward_pe": info.get("forwardPE"),
                "ytd_return": ytd_return,
                "sector":     info.get("sector"),
            }
        except Exception:
            return {"symbol": t, "name": t}

    def _get_sector_and_peers() -> tuple[str | None, list[str]]:
        try:
            info = yf.Ticker(sym).info
            sector = info.get("sector")
            peers = _SECTOR_PEERS.get(sector or "", [])
            all_tickers = [sym] + [p for p in peers if p != sym]
            return sector, all_tickers[:5]
        except Exception:
            return None, [sym]

    sector, tickers = await loop.run_in_executor(None, _get_sector_and_peers)
    # Fetch all tickers in parallel instead of sequentially
    tasks = [loop.run_in_executor(None, _fetch_one, t) for t in tickers]
    peers_data = list(await asyncio.gather(*tasks))
    result = {"symbol": sym, "sector": sector, "peers": peers_data}
    _cache_set(cache_key, result)
    return result


@app.get("/v1/logs/errors")
@limiter.limit(settings.rate_limit_default)
async def get_error_logs(
    request: Request,
    limit: int = Query(default=200, ge=1, le=500),
) -> list[dict]:
    """Return recent agent error log entries (in-memory ring buffer, last 500)."""
    return error_log.get_recent(limit)


@app.delete("/v1/logs/errors", status_code=204)
@limiter.limit("10/minute")
async def clear_error_logs(request: Request) -> None:
    """Clear the in-memory error log buffer."""
    error_log.clear()


@app.get("/v1/claude/models")
async def list_claude_models():
    """Return available Claude model options with pricing metadata."""
    return {"models": CLAUDE_MODELS}


@app.get("/v1/claude/usage")
async def get_claude_usage():
    """Return cumulative token usage and estimated cost for this server session."""
    return get_session_usage()


@app.post("/v1/ingest/warm", status_code=202)
@limiter.limit("10/minute")
async def trigger_ingest_warm(
    request: Request,
    background_tasks: BackgroundTasks,
    symbols: list[str],
) -> dict[str, str]:
    """Warm Redis cache for specified symbols. No-op when USE_REDIS=false."""
    cleaned = [s.upper().strip() for s in symbols if s.strip()]
    if settings.use_redis and cleaned:
        background_tasks.add_task(warm_cache, cleaned, build_provider())
    return {"status": "queued", "count": str(len(cleaned))}


# ── Momentum Sectors ──────────────────────────────────────────────────────────

# Ensures only one screener build (momentum OR value — they share this lock) runs at
# a time, preventing thundering-herd from multiple simultaneous browser tabs.
_MOMENTUM_FETCH_LOCK = asyncio.Lock()

_MOMENTUM_UNIVERSE: dict[str, list[str]] = {
    "Technology":             ["AAPL", "MSFT", "NVDA", "AVGO", "ORCL", "ADBE", "CRM", "AMD", "QCOM", "TXN"],
    "Consumer Cyclical":      ["AMZN", "TSLA", "HD", "LOW", "NKE", "SBUX", "TJX", "MCD", "BKNG", "F"],
    "Communication Services": ["GOOGL", "META", "NFLX", "DIS", "T", "VZ", "CMCSA", "CHTR", "SNAP", "PINS"],
    "Healthcare":             ["UNH", "JNJ", "LLY", "PFE", "ABBV", "MRK", "TMO", "ABT", "DHR", "BMY"],
    "Financials":             ["JPM", "BAC", "WFC", "GS", "MS", "AXP", "BLK", "SCHW", "USB", "C"],
    "Industrials":            ["CAT", "BA", "HON", "UPS", "RTX", "GE", "MMM", "DE", "FDX", "LMT"],
    "Consumer Defensive":     ["WMT", "PG", "KO", "PEP", "COST", "MDLZ", "MO", "PM", "CL", "EL"],
    "Energy":                 ["XOM", "CVX", "COP", "SLB", "EOG", "MPC", "PSX", "VLO", "OXY", "HAL"],
    "Basic Materials":        ["LIN", "APD", "ECL", "NEM", "FCX", "DOW", "DD", "ALB", "CF", "MOS"],
    "Real Estate":            ["AMT", "PLD", "CCI", "EQIX", "SPG", "DLR", "PSA", "O", "WELL", "AVB"],
    "Utilities":              ["NEE", "DUK", "SO", "D", "AEP", "EXC", "SRE", "PCG", "XEL", "ES"],
}

# SPDR Select Sector ETFs — the standard benchmark used by Yahoo Finance / Bloomberg
_SECTOR_ETFS: dict[str, str] = {
    "Technology":             "XLK",
    "Consumer Cyclical":      "XLY",
    "Communication Services": "XLC",
    "Healthcare":             "XLV",
    "Financials":             "XLF",
    "Industrials":            "XLI",
    "Consumer Defensive":     "XLP",
    "Energy":                 "XLE",
    "Basic Materials":        "XLB",
    "Real Estate":            "XLRE",
    "Utilities":              "XLU",
}


# ── Professional momentum helpers ─────────────────────────────────────────────

def _rsi(closes: pd.Series, period: int = 14) -> float | None:
    """Wilder's 14-day RSI from a daily close series."""
    s = closes.dropna()
    if len(s) < period + 1:
        return None
    delta = s.diff().dropna()
    gain = delta.clip(lower=0).rolling(period).mean()
    loss = (-delta.clip(upper=0)).rolling(period).mean()
    last_loss = float(loss.iloc[-1])
    if last_loss == 0:
        return 100.0
    rs = float(gain.iloc[-1]) / last_loss
    return round(100.0 - 100.0 / (1.0 + rs), 1)


def _stock_returns(s: pd.Series) -> tuple[float | None, float | None, float | None]:
    """(1M, 3M, 6M) returns from a daily close series (21/63/126 trading days)."""
    s = s.dropna()
    if len(s) < 5:
        return None, None, None
    now = float(s.iloc[-1])

    def _ret(n: int) -> float | None:
        if len(s) < n + 1:
            return None
        past = float(s.iloc[-n])
        return (now / past - 1.0) if past > 0 else None

    return _ret(21), _ret(63), _ret(min(126, len(s) - 1))


def _fetch_universe_history() -> pd.DataFrame | None:
    """Single batch yf.download for all universe stocks + SPY benchmark."""
    all_syms = [s for syms in _MOMENTUM_UNIVERSE.values() for s in syms]
    to_fetch = list(dict.fromkeys(all_syms + ["SPY"]))
    try:
        raw = yf.download(
            to_fetch,
            period="6mo",
            interval="1d",
            auto_adjust=True,
            progress=False,
            threads=True,
        )
        if isinstance(raw.columns, pd.MultiIndex):
            return raw["Close"]
        # Single-ticker fallback (shouldn't happen with 100+ tickers)
        return raw.rename(columns={"Close": to_fetch[0]})[["Close"]].rename(
            columns={"Close": to_fetch[0]}
        )
    except Exception:
        return None


def _percentile_ranks(values: list[float | None]) -> list[float | None]:
    """Cross-sectional percentile rank (0–100) within the non-null values.

    Ties share the group's average rank, so identical inputs (e.g. the many
    non-dividend-payers that all report dividend_yield == 0) get the same
    percentile instead of being spread arbitrarily by list position.
    """
    indexed = [(i, v) for i, v in enumerate(values) if v is not None]
    if not indexed:
        return [None] * len(values)
    ranked = sorted(indexed, key=lambda x: x[1])
    n = len(ranked)
    if n == 1:
        return [50.0 if v is not None else None for v in values]

    rank_map: dict[int, float] = {}
    j = 0
    while j < n:
        k = j
        while k + 1 < n and ranked[k + 1][1] == ranked[j][1]:
            k += 1
        avg_rank = (j + k) / 2.0
        pct = (avg_rank / (n - 1)) * 100.0
        for idx, _ in ranked[j : k + 1]:
            rank_map[idx] = pct
        j = k + 1

    return [rank_map.get(i) for i in range(len(values))]


def _percentile_ranks_by_group(
    values: list[float | None], groups: list[str | None]
) -> list[float | None]:
    """Percentile-rank each value against only its own group's peers (e.g. GICS
    sector), not the full cross-sector universe. Sectors trade at structurally
    different multiples — a "cheap" P/E in Energy isn't a mispricing, it's the
    sector norm — so value's cheapness factors are ranked sector-relative while
    momentum's return factors stay cross-sectional (relative strength genuinely
    is comparable across sectors)."""
    result: list[float | None] = [None] * len(values)
    by_group: dict[str, list[int]] = {}
    for i, g in enumerate(groups):
        if g is None:
            continue
        by_group.setdefault(g, []).append(i)
    for idxs in by_group.values():
        sub_ranks = _percentile_ranks([values[i] for i in idxs])
        for idx, r in zip(idxs, sub_ranks):
            result[idx] = r
    return result


def _compute_momentum_score_pro(
    pct_6m: float | None,
    pct_3m: float | None,
    pct_1m: float | None,
    pct_vs_spy: float | None,
    rsi_14: float | None,
    price: float | None,
    sma50: float | None,
    sma200: float | None,
    low52: float | None,
    high52: float | None,
) -> float | None:
    """
    Cross-sectional momentum score (0–100).

    Weights (research-backed):
      - 6M return percentile rank   30 pts  (Jegadeesh-Titman primary signal)
      - 3M return percentile rank   20 pts  (intermediate momentum)
      - vs-SPY 6M percentile rank   20 pts  (relative alpha vs benchmark)
      - 1M return percentile rank   10 pts  (skip-1M adjustment is applied at caller)
      - SMA trend alignment         12 pts  (price > SMA200: 6 pts; golden cross: +6)
      - 52-week range position       8 pts  (proximity to new highs)
    RSI quality filter: -5 pts if RSI > 80 or < 30 (extreme overbought/oversold).
    """
    if price is None:
        return None

    # ── Cross-sectional component (80 pts max) ──────────────────────────────
    cross, total_w = 0.0, 0.0
    for pct, w in [
        (pct_6m,    0.375),   # 30 pts
        (pct_3m,    0.250),   # 20 pts
        (pct_vs_spy, 0.250),  # 20 pts
        (pct_1m,    0.125),   # 10 pts
    ]:
        if pct is not None:
            cross += pct * w
            total_w += w

    if total_w > 0:
        cross_score = (cross / total_w) * 0.80   # normalise to 80 pts
    elif low52 is not None and high52 is not None and high52 > low52:
        # Graceful fallback when no history data: use 52W position scaled to 40 pts
        cross_score = ((price - low52) / (high52 - low52)) * 40.0
    else:
        return None

    # ── Trend alignment (12 pts) ─────────────────────────────────────────────
    trend = 0.0
    if sma200 is not None and price > sma200:
        trend += 6.0
        if sma50 is not None and price > sma50 and sma50 > sma200:
            trend += 6.0   # golden cross: both SMAs confirm uptrend

    # ── 52-week high proximity (8 pts) ──────────────────────────────────────
    range_pts = 0.0
    if low52 is not None and high52 is not None and high52 > low52:
        range_pts = ((price - low52) / (high52 - low52)) * 8.0

    # ── RSI quality filter ───────────────────────────────────────────────────
    rsi_adj = 0.0
    if rsi_14 is not None:
        if rsi_14 > 80 or rsi_14 < 30:
            rsi_adj = -5.0   # overbought / oversold penalty

    raw = cross_score + trend + range_pts + rsi_adj
    return round(min(100.0, max(0.0, raw)), 1)


def _fetch_stock_raw(sym: str) -> dict:
    """Fetch yfinance .info for one symbol; returns a plain dict for downstream scoring."""
    try:
        info = yf.Ticker(sym).info
        price = info.get("currentPrice") or info.get("regularMarketPrice")

        day_change_pct = info.get("regularMarketChangePercent")
        if day_change_pct is None and price is not None:
            prev = info.get("regularMarketPreviousClose") or info.get("previousClose")
            if prev and prev > 0:
                day_change_pct = round((price - prev) / prev * 100.0, 4)

        return {
            "symbol": sym,
            "company_name": info.get("shortName") or info.get("longName"),
            "sector": info.get("sector"),
            "industry": info.get("industry"),
            "pre_market": info.get("preMarketPrice"),
            "open_price": info.get("regularMarketOpen"),
            "close_price": price,
            "post_market": info.get("postMarketPrice"),
            "day_change_pct": day_change_pct,
            "week_52_high": info.get("fiftyTwoWeekHigh"),
            "week_52_low": info.get("fiftyTwoWeekLow"),
            "sma50": info.get("fiftyDayAverage"),
            "sma200": info.get("twoHundredDayAverage"),
            "market_cap": info.get("marketCap"),
            # Value factors (yfinance returns dividendYield/debtToEquity already as
            # percent numbers, e.g. 2.4 == 2.4% — returnOnAssets is a fraction, so we
            # convert it to the same percent scale here).
            "pe_ratio": info.get("trailingPE"),
            "forward_pe": info.get("forwardPE"),
            "price_to_book": info.get("priceToBook"),
            "price_to_sales": info.get("priceToSalesTrailing12Months"),
            # EV/EBITDA is the debt-aware, Magic-Formula-style cheapness metric — unlike
            # P/E it isn't distorted by a company's capital structure. None for sectors
            # where EBITDA isn't meaningful (e.g. banks), which is correct, not a gap.
            "ev_to_ebitda": info.get("enterpriseToEbitda"),
            "enterprise_value": info.get("enterpriseValue"),
            # yfinance has deprecated "pegRatio" in favor of "trailingPegRatio" on some
            # tickers/versions — fall back to it when the primary key is absent.
            "peg_ratio": (
                info["pegRatio"] if info.get("pegRatio") is not None else info.get("trailingPegRatio")
            ),
            "dividend_yield_pct": info.get("dividendYield"),
            "debt_to_equity_pct": info.get("debtToEquity"),
            "current_ratio": info.get("currentRatio"),
            "return_on_assets_pct": (
                info["returnOnAssets"] * 100.0 if info.get("returnOnAssets") is not None else None
            ),
            "free_cashflow": info.get("freeCashflow"),
            "net_income": info.get("netIncomeToCommon"),
            "book_value_per_share": info.get("bookValue"),
            "trailing_eps": info.get("trailingEps"),
        }
    except Exception:
        return {"symbol": sym}


async def _build_momentum_sectors_cache() -> dict:
    """Build the full momentum_sectors_all cache entry (every sector, unsliced) from yfinance.

    Slow (~10-60 s: one .info call per universe symbol); only ever run under
    _MOMENTUM_FETCH_LOCK via _screener_cache_get_or_build()."""
    loop = asyncio.get_event_loop()
    all_syms = [s for syms in _MOMENTUM_UNIVERSE.values() for s in syms]
    etf_syms = list(_SECTOR_ETFS.values())

    # ── Phase 1: batch history + per-symbol .info in parallel ──────
    hist_task = loop.run_in_executor(None, _fetch_universe_history)
    info_tasks = [loop.run_in_executor(None, _fetch_stock_raw, s) for s in all_syms]
    etf_tasks  = [loop.run_in_executor(None, _fetch_stock_raw, s) for s in etf_syms]
    results = list(await asyncio.gather(hist_task, *info_tasks, *etf_tasks))
    close_df: pd.DataFrame | None = results[0]
    raw_data: list[dict] = results[1 : 1 + len(all_syms)]
    etf_data: list[dict] = results[1 + len(all_syms):]
    etf_map: dict[str, dict] = {d["symbol"]: d for d in etf_data}

    # ── Phase 2: compute returns + RSI from history ───────────────
    spy_6m: float | None = None
    hist_map: dict[str, dict] = {}

    if close_df is not None:
        spy_series = close_df.get("SPY") if "SPY" in close_df.columns else None
        if spy_series is not None:
            _, _, spy_6m = _stock_returns(spy_series)

        for sym in all_syms:
            if sym in close_df.columns:
                r1m, r3m, r6m = _stock_returns(close_df[sym])
                vs_spy = (
                    (r6m - spy_6m)
                    if r6m is not None and spy_6m is not None
                    else None
                )
                series = close_df[sym].dropna()
                day_ret: float | None = None
                if len(series) >= 2:
                    c0, c1 = float(series.iloc[-2]), float(series.iloc[-1])
                    if c0 > 0:
                        day_ret = round((c1 - c0) / c0 * 100.0, 4)
                hist_map[sym] = {
                    "return_1m": r1m,
                    "return_3m": r3m,
                    "return_6m": r6m,
                    "vs_spy_6m": vs_spy,
                    "rsi_14": _rsi(close_df[sym]),
                    "day_change_pct_hist": day_ret,
                }

    # ── Phase 3: cross-sectional percentile ranks ─────────────────
    r6m_vals   = [hist_map.get(d["symbol"], {}).get("return_6m")   for d in raw_data]
    r3m_vals   = [hist_map.get(d["symbol"], {}).get("return_3m")   for d in raw_data]
    r1m_vals   = [hist_map.get(d["symbol"], {}).get("return_1m")   for d in raw_data]
    spy_vals   = [hist_map.get(d["symbol"], {}).get("vs_spy_6m")   for d in raw_data]

    pct_6m  = _percentile_ranks(r6m_vals)
    pct_3m  = _percentile_ranks(r3m_vals)
    pct_1m  = _percentile_ranks(r1m_vals)
    pct_spy = _percentile_ranks(spy_vals)

    # ── Phase 4: build MomentumStockRow objects with final scores ──
    fetched: list[MomentumStockRow] = []
    for i, d in enumerate(raw_data):
        sym = d["symbol"]
        h = hist_map.get(sym, {})
        score = _compute_momentum_score_pro(
            pct_6m[i], pct_3m[i], pct_1m[i], pct_spy[i],
            h.get("rsi_14"),
            d.get("close_price"),
            d.get("sma50"),
            d.get("sma200"),
            d.get("week_52_low"),
            d.get("week_52_high"),
        )
        day_chg = d.get("day_change_pct") or h.get("day_change_pct_hist")
        fetched.append(MomentumStockRow(
            symbol=sym,
            company_name=d.get("company_name"),
            sector=d.get("sector"),
            industry=d.get("industry"),
            pre_market=d.get("pre_market"),
            open_price=d.get("open_price"),
            close_price=d.get("close_price"),
            post_market=d.get("post_market"),
            day_change_pct=day_chg,
            week_52_high=d.get("week_52_high"),
            week_52_low=d.get("week_52_low"),
            market_cap=d.get("market_cap"),
            momentum_score=score,
            return_1m=h.get("return_1m"),
            return_3m=h.get("return_3m"),
            return_6m=h.get("return_6m"),
            vs_spy_6m=h.get("vs_spy_6m"),
            rsi_14=h.get("rsi_14"),
        ))

    # ── Phase 5: group by sector, sort by score, cache ────────────
    by_sym = {r.symbol: r for r in fetched}
    all_sector_rows: list[tuple[str, list[MomentumStockRow], dict]] = []
    for sector, syms in _MOMENTUM_UNIVERSE.items():
        sector_rows = [by_sym[s] for s in syms if s in by_sym]
        sector_rows.sort(
            key=lambda r: r.momentum_score if r.momentum_score is not None else -1.0,
            reverse=True,
        )
        etf_sym = _SECTOR_ETFS.get(sector)
        etf_info = etf_map.get(etf_sym, {}) if etf_sym else {}
        all_sector_rows.append((sector, sector_rows, etf_info))


    return {"rows": all_sector_rows, "fetched_at": datetime.now(UTC)}


@app.get("/v1/momentum/sectors", response_model=MomentumSectorsResponse)
@limiter.limit("30/minute")
async def get_momentum_sectors(
    request: Request,
    limit: int = Query(default=10, ge=1, le=25),
) -> MomentumSectorsResponse:
    """Top-N momentum stocks per GICS sector.

    Professional cross-sectional scoring:
      - Multi-timeframe returns (1M/3M/6M) via single batch yf.download
      - Percentile-ranked within the 110-stock universe (relative, not absolute)
      - Relative strength vs SPY benchmark
      - SMA trend confirmation + 52-week high proximity
      - RSI quality filter for extreme overbought/oversold
    Not investment advice.
    """
    cache_key = "momentum_sectors_all"

    cached = await _screener_cache_get_or_build(cache_key, _MOMENTUM_FETCH_LOCK, _build_momentum_sectors_cache)
    all_sector_rows = cached["rows"]
    fetched_at: datetime = cached["fetched_at"]

    sectors = [
        SectorMomentum(
            sector=sector,
            stocks=rows[:limit],
            etf_symbol=_SECTOR_ETFS.get(sector),
            etf_price=etf_info.get("close_price"),
            etf_change_pct=etf_info.get("day_change_pct"),
            etf_prev_close=(
                etf_info.get("close_price") / (1 + etf_info["day_change_pct"] / 100)
                if etf_info.get("close_price") and etf_info.get("day_change_pct") is not None
                else None
            ),
        )
        for sector, rows, etf_info in all_sector_rows
    ]
    return MomentumSectorsResponse(sectors=sectors, limit=limit, fetched_at_utc=fetched_at)


# ── Value Sectors ──────────────────────────────────────────────────────────────

# Deliberately the SAME lock as momentum, not just the same pattern: the two builds
# fan out over the same universe, and overlapping yfinance fan-outs contend for one
# session/crumb and come back with fundamentals-less .info (see the note in
# _build_value_sectors_cache) — so a value build waits for a momentum build and
# vice versa, whether triggered by a request, a background refresh or the warm-up.
_VALUE_FETCH_LOCK = _MOMENTUM_FETCH_LOCK

async def _gather_stock_raw(symbols: list[str], max_concurrency: int = 5) -> list[dict]:
    """Bounded-concurrency .info fetch for a batch of symbols — the value screener's
    121-symbol fan-out (110-stock universe + 11 sector ETFs) has no price-history
    call sharing the burst like momentum does, so it's the sole source of load;
    bound it the same way /v1/market/quotes bounds its .info fan-out. The
    semaphore is scoped to this call (not module-level) so it's always bound to
    the caller's own event loop."""
    sem = asyncio.Semaphore(max_concurrency)
    loop = asyncio.get_event_loop()

    async def _one(sym: str) -> dict:
        async with sem:
            return await loop.run_in_executor(None, _fetch_stock_raw, sym)

    return list(await asyncio.gather(*(_one(s) for s in symbols)))


def _value_score_breakdown(
    pct_earnings_yield: float | None,
    pct_book_yield: float | None,
    pct_fcf_yield: float | None,
    pct_sales_yield: float | None,
    pct_peg_inv: float | None,
    pct_dividend: float | None,
    return_on_assets_pct: float | None,
    current_ratio: float | None,
    fcf_to_net_income: float | None,
    debt_to_equity_pct: float | None,
) -> tuple[float, float, float, float] | None:
    """
    Relative value score (0-100) plus its parts, returned as
    (score, cheapness_pts, quality_pts, penalty_pts) — or None when no cheapness
    percentile is available at all. The parts are surfaced to the UI so a reader
    can see WHY a stock scored what it did (cheap vs. sound business vs. penalised
    balance sheet), not just the blended number.

    Relative value score (0-100) — sector-relative, debt-aware, Magic-Formula-inspired.

    All percentiles are computed by the caller against SECTOR peers (not the
    full cross-sector universe) via _percentile_ranks_by_group, so "cheap" means
    cheap vs. the same industry, not vs. an unrelated sector that structurally
    trades at different multiples. This is a RELATIVE score, not an intrinsic
    valuation — see _graham_number_and_margin for the absolute-value signal.

    Cheapness factors (85 pts):
      - EBITDA/EV earnings yield percentile rank   28 pts  (Greenblatt "Magic Formula" style —
                                                            debt-aware, unlike raw P/E; None for
                                                            sectors where EBITDA isn't meaningful,
                                                            e.g. banks — correctly excluded, not
                                                            a data gap)
      - Book yield (1/P-B) percentile rank         15 pts
      - FCF yield (FCF / market cap) percentile rank 17 pts  (equity cash generation — yfinance's
                                                            freeCashflow is levered, i.e. after
                                                            interest, so it's matched to equity
                                                            value, not EV; EBITDA/EV above is the
                                                            debt-aware factor)
      - Sales yield (1/P-S) percentile rank         10 pts  (stays meaningful when earnings are
                                                            depressed or EBITDA isn't reported)
      - PEG percentile rank (inverted)               8 pts  (growth-adjusted cheapness)
      - Dividend yield percentile rank               7 pts
    Quality overlay (15 pts): rewards profitable, liquid, conservatively financed
    businesses whose reported earnings are backed by actual cash, so a high
    score isn't just a melting ice cube or an accounting mirage.
      - ROA > 15%: +5 pts; 8-15%: +3 pts        (profitability without ROE's leverage/buyback
                                                 distortion — ROE can exceed 100% on buybacks
                                                 alone)
      - Current ratio >= 1.5: +3 pts; >= 1.0: +1 pt   (short-term liquidity safety)
      - FCF >= Net Income: +4 pts; FCF >= 70% of Net Income: +2 pts   (earnings-quality check —
                                                 cash flow backing reported profit, not just
                                                 accounting earnings)
      - Debt/Equity < 50%: +3 pts; 50-100%: +1 pt (only when non-negative — a negative
        Debt/Equity means negative shareholder equity, not low debt)
    Balance-sheet-stress penalty: -5 pts if Debt/Equity > 200% or < 0%.
    """
    cross, total_w = 0.0, 0.0
    for pct, w in [
        (pct_earnings_yield, 28 / 85),
        (pct_book_yield,     15 / 85),
        (pct_fcf_yield,      17 / 85),
        (pct_sales_yield,    10 / 85),
        (pct_peg_inv,         8 / 85),
        (pct_dividend,        7 / 85),
    ]:
        if pct is not None:
            cross += pct * w
            total_w += w

    if total_w == 0:
        return None
    cross_score = (cross / total_w) * 0.85

    quality = 0.0
    if return_on_assets_pct is not None:
        if return_on_assets_pct > 15.0:
            quality += 5.0
        elif return_on_assets_pct > 8.0:
            quality += 3.0
    if current_ratio is not None:
        if current_ratio >= 1.5:
            quality += 3.0
        elif current_ratio >= 1.0:
            quality += 1.0
    if fcf_to_net_income is not None:
        if fcf_to_net_income >= 1.0:
            quality += 4.0
        elif fcf_to_net_income >= 0.7:
            quality += 2.0
    if debt_to_equity_pct is not None and debt_to_equity_pct >= 0.0:
        if debt_to_equity_pct < 50.0:
            quality += 3.0
        elif debt_to_equity_pct < 100.0:
            quality += 1.0

    penalty = -5.0 if (
        debt_to_equity_pct is not None and (debt_to_equity_pct > 200.0 or debt_to_equity_pct < 0.0)
    ) else 0.0

    raw = cross_score + quality + penalty
    score = round(min(100.0, max(0.0, raw)), 1)
    return score, round(cross_score, 1), quality, penalty


def _compute_value_score_pro(*args, **kwargs) -> float | None:
    """Relative value score (0-100) only — see _value_score_breakdown for the
    factor weights and the cheapness / quality / penalty parts."""
    breakdown = _value_score_breakdown(*args, **kwargs)
    return breakdown[0] if breakdown is not None else None


def _value_trend_signal(
    return_6m: float | None, price: float | None, sma200: float | None
) -> str | None:
    """Value-plus-momentum guard against "falling knives" — cheap stocks still in
    a downtrend tend to keep falling before the market re-rates them, which is why
    professional value screens pair cheapness with a trend check. Returns:
      - "up":    6-month return >= 0 AND price above its 200-day average
      - "down":  6-month return < 0  AND price below its 200-day average
      - "mixed": the two signals disagree
      - None:    neither signal is available
    When only one signal is available it decides on its own."""
    signals: list[bool] = []
    if return_6m is not None:
        signals.append(return_6m >= 0.0)
    if price is not None and sma200 is not None and sma200 > 0:
        signals.append(price > sma200)
    if not signals:
        return None
    if all(signals):
        return "up"
    if not any(signals):
        return "down"
    return "mixed"


def _graham_number_and_margin(
    trailing_eps: float | None, book_value_per_share: float | None, price: float | None
) -> tuple[float | None, float | None]:
    """Benjamin Graham's quick intrinsic-value anchor: sqrt(22.5 x EPS x Book Value).

    This is an ABSOLUTE valuation estimate (unlike the sector-relative value_score)
    — margin_of_safety_pct is Graham's margin of safety, (value - price) / value:
    the share of the estimated value the price sits below it (positive), or how
    far above it the price is, as a share of that value (negative). It's a 1930s-era heuristic, not a DCF: it
    understates value for asset-light/high-growth businesses and is distorted for
    REITs and heavy-leverage financials where GAAP EPS doesn't track cash earnings
    — treat it as one more data point, not a verdict.
    """
    if trailing_eps is None or book_value_per_share is None or trailing_eps <= 0 or book_value_per_share <= 0:
        return None, None
    graham_number = (22.5 * trailing_eps * book_value_per_share) ** 0.5
    margin_pct = ((graham_number - price) / graham_number * 100.0) if price and price > 0 else None
    return round(graham_number, 2), (round(margin_pct, 1) if margin_pct is not None else None)


# Annual statements only change once a year, so they're cached per symbol for a
# day rather than re-fetched on every 5-minute value-screener refresh. A symbol
# whose statements couldn't be fetched is retried after an hour, not every refresh.
_STATEMENT_TTL_SECS = 24 * 3600
_STATEMENT_MISS_TTL_SECS = 3600


def _stmt_values(df: Any, dates: list, *names: str) -> list[float | None]:
    """One value per fiscal-year column in `dates` (most recent first): for each
    year, the first of the alias rows in `names` with a real number that year, so
    an alias that's blank in one year falls back to the next alias for that year
    only. None where no alias has a value."""
    if not isinstance(df, pd.DataFrame) or df.empty:
        return [None] * len(dates)
    rows = [n for n in names if n in df.index]
    out: list[float | None] = []
    for d in dates:
        value: float | None = None
        if d in df.columns:
            for name in rows:
                v = df.at[name, d]
                try:
                    if v is not None and not pd.isna(v):
                        value = float(v)
                        break
                except (TypeError, ValueError):
                    continue
        out.append(value)
    return out


def _consecutive_fiscal_years(dates: list, limit: int = 3) -> list:
    """Most recent first, stopping at the first gap: each date must sit roughly a
    year (300-430 days) before the previous one, so a missing year in Yahoo's data
    never turns "vs the year before" into a comparison with two years earlier."""
    ordered = sorted(dates, reverse=True)
    out = ordered[:1]
    for d in ordered[1:]:
        if len(out) == limit:
            break
        gap = (pd.Timestamp(out[-1]) - pd.Timestamp(d)).days
        if not 300 <= gap <= 430:
            break
        out.append(d)
    return out


def _fetch_statements(sym: str) -> dict | None:
    """Up to three consecutive fiscal years of the annual statement lines the
    Piotroski F-score needs, on the fiscal-year dates the income statement and
    balance sheet share (yfinance can return a different number of years per
    statement)."""
    try:
        t = yf.Ticker(sym)
        inc, bs, cf = t.income_stmt, t.balance_sheet, t.cashflow
    except Exception as exc:
        log.warning("value_statements_fetch_failed", symbol=sym, error=str(exc))
        return None
    if not isinstance(inc, pd.DataFrame) or not isinstance(bs, pd.DataFrame) or inc.empty or bs.empty:
        return None
    dates = _consecutive_fiscal_years(list(set(inc.columns) & set(bs.columns)))
    if len(dates) < 2:
        return None
    return {
        "fiscal_year_end": pd.Timestamp(dates[0]).date().isoformat(),
        "net_income": _stmt_values(inc, dates, "Net Income", "Net Income Common Stockholders"),
        "revenue": _stmt_values(inc, dates, "Total Revenue", "Operating Revenue"),
        "gross_profit": _stmt_values(inc, dates, "Gross Profit"),
        "total_assets": _stmt_values(bs, dates, "Total Assets"),
        # yfinance doesn't break out the current portion of long-term debt ("Current
        # Debt" also holds commercial paper and other short-term borrowings), so the
        # leverage test uses the long-term line only.
        "long_term_debt": _stmt_values(
            bs, dates, "Long Term Debt", "Long Term Debt And Capital Lease Obligation"
        ),
        "current_assets": _stmt_values(bs, dates, "Current Assets"),
        "current_liabilities": _stmt_values(bs, dates, "Current Liabilities"),
        "operating_cash_flow": _stmt_values(cf, dates, "Operating Cash Flow"),
        # Cash raised by selling new common stock; Yahoo omits the row in years with
        # none, so the net line (issuance minus buybacks) is kept to tell "no
        # issuance" apart from "no financing data".
        "stock_issuance": _stmt_values(cf, dates, "Common Stock Issuance", "Issuance Of Capital Stock"),
        "net_stock_issuance": _stmt_values(cf, dates, "Net Common Stock Issuance"),
    }


async def _gather_statements(symbols: list[str], max_concurrency: int = 5) -> list[dict | None]:
    """Bounded-concurrency, day-cached annual-statement fetch for the F-score."""
    sem = asyncio.Semaphore(max_concurrency)
    loop = asyncio.get_event_loop()

    async def _one(sym: str) -> dict | None:
        key, miss_key = f"value_statements:{sym}", f"value_statements_miss:{sym}"
        cached = _cache_get(key, ttl=_STATEMENT_TTL_SECS)
        if cached is not None:
            return cached
        if _cache_get(miss_key, ttl=_STATEMENT_MISS_TTL_SECS) is not None:
            return None
        async with sem:
            st = await loop.run_in_executor(None, _fetch_statements, sym)
        if st is not None:
            _cache_set(key, st)
        else:
            _cache_set(miss_key, True)
        return st

    return list(await asyncio.gather(*(_one(s) for s in symbols)))


def _fmt_money(v: float) -> str:
    a = abs(v)
    if a >= 1e9:
        return f"${v / 1e9:.1f}B"
    if a >= 1e6:
        return f"${v / 1e6:.0f}M"
    return f"${v:,.0f}"


def _vs(a: float, b: float, render: Any, digits: int = 1) -> str:
    """"this year vs last year", adding decimals (up to 3 more) until the two
    values differ, so a pass/fail never sits next to two identical numbers."""
    x, y = render(a, digits), render(b, digits)
    for d in range(digits + 1, digits + 4):
        if x != y:
            break
        x, y = render(a, d), render(b, d)
    return f"{x} vs {y}"


_PIOTROSKI_MIN_TESTS = 4  # fewer evaluable tests than this -> no score shown
_BANK_NOTE = "Not meaningful for banks/insurers"
# Yahoo industry names for deposit-taking, lending, broking and insurance
# businesses. Payment networks (Visa, Mastercard: "Credit Services") and asset
# managers report a normal balance sheet, which the structure check below catches.
_BANK_STYLE_INDUSTRY_WORDS = ("bank", "insurance", "capital markets", "credit services", "mortgage")


def _piotroski_fscore(
    st: dict | None, financial_sector: bool = False, industry: str | None = None
) -> dict | None:
    """Joseph Piotroski's (2000) F-score: nine pass/fail tests on the last two
    fiscal years' statements, one point each — profitability (net income > 0,
    operating cash flow > 0, ROA up, cash flow > net income), leverage/liquidity/
    funding (long-term debt ratio not up, current ratio up, no new common stock
    issued) and efficiency (gross margin up, asset turnover up). 8-9 = strong and
    improving, 0-2 = weak and deteriorating (a likely value trap).

    As in the paper, ROA and asset turnover use beginning-of-year assets and the
    leverage ratio uses average assets, so those tests need a third balance sheet;
    without one they're not evaluated rather than computed on a different base.

    A test whose inputs are missing isn't evaluated (passed=None) and doesn't count
    toward the max, so a gap in Yahoo's data never reads as a fail. Banks, insurers
    and brokers also skip the cash-flow, leverage, current-ratio and gross-margin
    tests: deposits are debt, lending runs through operating cash flow, and their
    balance sheets have no current assets or cost of goods sold, so those tests
    would mark a healthy, growing bank as failing. A company counts as bank-style
    only when it's in the Financials sector, its Yahoo industry is one of
    _BANK_STYLE_INDUSTRY_WORDS, and neither year reports current assets.

    Returns {"score", "max", "bank_style", "fiscal_year", "tests"} — score is None
    when fewer than _PIOTROSKI_MIN_TESTS tests could be evaluated — or None when
    there are no statements at all."""
    if not st:
        return None

    def val(key: str, i: int) -> float | None:
        vals = st.get(key) or []
        return vals[i] if i < len(vals) else None

    def ratio(a: float | None, b: float | None) -> float | None:
        return a / b if a is not None and b is not None and b > 0 else None

    def avg(a: float | None, b: float | None) -> float | None:
        return (a + b) / 2 if a is not None and b is not None else None

    ni0 = val("net_income", 0)
    ta0, ta1, ta2 = val("total_assets", 0), val("total_assets", 1), val("total_assets", 2)
    cfo0 = val("operating_cash_flow", 0)
    rev0, rev1 = val("revenue", 0), val("revenue", 1)
    roa0, roa1 = ratio(ni0, ta1), ratio(val("net_income", 1), ta2)
    lev0 = ratio(val("long_term_debt", 0), avg(ta0, ta1))
    lev1 = ratio(val("long_term_debt", 1), avg(ta1, ta2))
    cr0 = ratio(val("current_assets", 0), val("current_liabilities", 0))
    cr1 = ratio(val("current_assets", 1), val("current_liabilities", 1))
    gm0, gm1 = ratio(val("gross_profit", 0), rev0), ratio(val("gross_profit", 1), rev1)
    turn0, turn1 = ratio(rev0, ta1), ratio(rev1, ta2)
    issued0, net_issued0 = val("stock_issuance", 0), val("net_stock_issuance", 0)
    bank_industry = any(w in (industry or "").lower() for w in _BANK_STYLE_INDUSTRY_WORDS)
    bank_style = (
        financial_sector and bank_industry
        and val("current_assets", 0) is None and val("current_assets", 1) is None
    )
    missing = "Data not reported"
    no_prior = "Needs three years of balance sheets"

    def pct(v: float, d: int) -> str:
        return f"{v * 100:.{d}f}%"

    def num(v: float, d: int) -> str:
        return f"{v:.{d}f}"

    def times(v: float, d: int) -> str:
        return f"{v:.{d}f}x"

    tests: list[dict] = []

    def add(test_id: str, label: str, passed: bool | None, detail: str) -> None:
        tests.append({"id": test_id, "label": label, "passed": passed, "detail": detail})

    def gap_reason(needs_prior_assets: bool) -> str:
        return no_prior if needs_prior_assets and ta2 is None and ta1 is not None else missing

    add("net_income", "Profitable (net income > 0)",
        None if ni0 is None else ni0 > 0,
        missing if ni0 is None else f"Net income {_fmt_money(ni0)}")

    def add_roa_test() -> None:
        add("roa_up", "Return on assets improved",
            None if roa0 is None or roa1 is None else roa0 > roa1,
            gap_reason(True) if roa0 is None or roa1 is None else f"ROA {_vs(roa0, roa1, pct)}")

    if bank_style:
        note = f"{_BANK_NOTE}: lending flows swing operating cash flow"
        add("cfo", "Operating cash flow > 0", None, note)
        add_roa_test()
        add("accruals", "Cash flow exceeds net income", None, note)
        add("leverage_down", "Long-term debt ratio did not rise", None,
            f"{_BANK_NOTE}: deposits and funding count as debt")
    else:
        add("cfo", "Operating cash flow > 0",
            None if cfo0 is None else cfo0 > 0,
            missing if cfo0 is None else f"Operating cash flow {_fmt_money(cfo0)}")
        add_roa_test()
        add("accruals", "Cash flow exceeds net income",
            None if cfo0 is None or ni0 is None else cfo0 > ni0,
            missing if cfo0 is None or ni0 is None
            else f"{_fmt_money(cfo0)} cash flow vs {_fmt_money(ni0)} net income")
        add("leverage_down", "Long-term debt ratio did not rise",
            None if lev0 is None or lev1 is None else lev0 <= lev1,
            gap_reason(True) if lev0 is None or lev1 is None
            else f"Long-term debt (share of average assets) {_vs(lev0, lev1, pct)}")

    if cr0 is None or cr1 is None:
        cr_detail = f"{_BANK_NOTE}: no current assets on a bank balance sheet" if bank_style else missing
    else:
        cr_detail = _vs(cr0, cr1, num, 2)
    add("current_ratio_up", "Current ratio improved",
        None if cr0 is None or cr1 is None else cr0 > cr1, cr_detail)

    # Cash actually raised from new common stock, so a year with both issuance and
    # bigger buybacks still fails, and a stock split (no cash) doesn't.
    if issued0 is not None:
        passed, detail = issued0 <= 0, (
            f"Issued {_fmt_money(issued0)} of new common stock" if issued0 > 0
            else "No new common stock issued"
        )
    elif net_issued0 is not None:
        passed, detail = net_issued0 <= 0, (
            f"No issuance reported (net buybacks {_fmt_money(-net_issued0)})" if net_issued0 < 0
            else "No issuance reported" if net_issued0 == 0
            else f"Net {_fmt_money(net_issued0)} of new common stock issued"
        )
    else:
        passed, detail = None, missing
    add("no_dilution", "No new shares issued", passed, detail)

    if bank_style:
        add("gross_margin_up", "Gross margin improved", None, f"{_BANK_NOTE}: no cost of goods sold")
    else:
        add("gross_margin_up", "Gross margin improved",
            None if gm0 is None or gm1 is None else gm0 > gm1,
            missing if gm0 is None or gm1 is None else _vs(gm0, gm1, pct))

    add("asset_turnover_up", "Asset turnover improved",
        None if turn0 is None or turn1 is None else turn0 > turn1,
        gap_reason(True) if turn0 is None or turn1 is None else _vs(turn0, turn1, times, 2))

    evaluated = [t for t in tests if t["passed"] is not None]
    max_tests = len(evaluated)
    score = sum(1 for t in evaluated if t["passed"]) if max_tests >= _PIOTROSKI_MIN_TESTS else None
    return {
        "score": score,
        "max": max_tests,
        "bank_style": bank_style,
        "fiscal_year": st.get("fiscal_year_end"),
        "tests": tests,
    }


async def _build_value_sectors_cache() -> dict:
    """Build the full value_sectors_all cache entry (every sector, unsliced) from yfinance.

    Slow (~10-60 s: one .info call per universe symbol); only ever run under
    _VALUE_FETCH_LOCK via _screener_cache_get_or_build()."""
    sym_to_sector = {
        s: sector for sector, syms in _MOMENTUM_UNIVERSE.items() for s in syms
    }
    all_syms = [s for syms in _MOMENTUM_UNIVERSE.values() for s in syms]
    etf_syms = list(_SECTOR_ETFS.values())

    # ── Phase 1: per-symbol .info, bounded concurrency (reuses the same
    # extraction helper as momentum, now carrying the value fields too),
    # then ONE batch price-history download for the trend guard. Run
    # sequentially, not concurrently: overlapping yf.download with the
    # first .info calls returned fundamentals-less .info for the first
    # batch of symbols (yfinance session/crumb contention) ──
    results = await _gather_stock_raw(all_syms + etf_syms)
    close_df = await asyncio.get_event_loop().run_in_executor(None, _fetch_universe_history)
    # Annual statements for the Piotroski F-score: day-cached per symbol,
    # fetched last for the same contention reason.
    statements = await _gather_statements(all_syms)
    return_6m_map: dict[str, float | None] = {}
    if close_df is not None:
        for sym in all_syms:
            if sym in close_df.columns:
                return_6m_map[sym] = _stock_returns(close_df[sym])[2]
    raw_data: list[dict] = results[: len(all_syms)]
    etf_data: list[dict] = results[len(all_syms):]
    etf_map: dict[str, dict] = {d["symbol"]: d for d in etf_data}

    # Rank against the UNIVERSE's own sector bucket, not yfinance's live
    # sector string — guarantees the ranking group matches the sector the
    # UI groups/displays under.
    sector_labels = [sym_to_sector.get(d["symbol"]) for d in raw_data]

    # ── Phase 2: derive "higher is better" yield metrics ───────────
    def _earnings_yield(d: dict) -> float | None:
        ev_ebitda = d.get("ev_to_ebitda")
        return (1.0 / ev_ebitda) * 100.0 if ev_ebitda and ev_ebitda > 0 else None

    def _book_yield(d: dict) -> float | None:
        pb = d.get("price_to_book")
        return (1.0 / pb) * 100.0 if pb and pb > 0 else None

    def _fcf_yield(d: dict) -> float | None:
        # Levered FCF (after interest) belongs over equity value, not EV.
        # Require a positive denominator so negative FCF can never flip
        # into a positive yield.
        fcf, mcap = d.get("free_cashflow"), d.get("market_cap")
        return (fcf / mcap) * 100.0 if fcf is not None and mcap and mcap > 0 else None

    def _sales_yield(d: dict) -> float | None:
        ps = d.get("price_to_sales")
        return (1.0 / ps) * 100.0 if ps and ps > 0 else None

    def _peg_inv(d: dict) -> float | None:
        peg = d.get("peg_ratio")
        return (1.0 / peg) * 100.0 if peg and peg > 0 else None

    def _fcf_to_net_income(d: dict) -> float | None:
        fcf, ni = d.get("free_cashflow"), d.get("net_income")
        return (fcf / ni) if fcf is not None and ni and ni > 0 else None

    fcf_vals = [_fcf_yield(d) for d in raw_data]
    pct_ey  = _percentile_ranks_by_group([_earnings_yield(d) for d in raw_data], sector_labels)
    pct_by  = _percentile_ranks_by_group([_book_yield(d) for d in raw_data], sector_labels)
    pct_fy  = _percentile_ranks_by_group(fcf_vals, sector_labels)
    pct_sy  = _percentile_ranks_by_group([_sales_yield(d) for d in raw_data], sector_labels)
    pct_peg = _percentile_ranks_by_group([_peg_inv(d) for d in raw_data], sector_labels)
    pct_div = _percentile_ranks_by_group([d.get("dividend_yield_pct") for d in raw_data], sector_labels)

    # ── Phase 3: build ValueStockRow objects with final scores ─────
    fetched: list[ValueStockRow] = []
    for i, d in enumerate(raw_data):
        fcf_to_ni = _fcf_to_net_income(d)
        breakdown = _value_score_breakdown(
            pct_ey[i], pct_by[i], pct_fy[i], pct_sy[i], pct_peg[i], pct_div[i],
            d.get("return_on_assets_pct"),
            d.get("current_ratio"),
            fcf_to_ni,
            d.get("debt_to_equity_pct"),
        )
        score, cheap_pts, quality_pts, penalty_pts = (
            breakdown if breakdown is not None else (None, None, None, None)
        )
        r6m = return_6m_map.get(d["symbol"])
        price, sma200 = d.get("close_price"), d.get("sma200")
        graham_number, margin_of_safety_pct = _graham_number_and_margin(
            d.get("trailing_eps"), d.get("book_value_per_share"), d.get("close_price"),
        )
        fscore = _piotroski_fscore(
            statements[i],
            financial_sector=sector_labels[i] == "Financials",
            industry=d.get("industry"),
        ) or {}
        fetched.append(ValueStockRow(
            symbol=d["symbol"],
            company_name=d.get("company_name"),
            sector=d.get("sector"),
            industry=d.get("industry"),
            close_price=d.get("close_price"),
            day_change_pct=d.get("day_change_pct"),
            week_52_high=d.get("week_52_high"),
            week_52_low=d.get("week_52_low"),
            market_cap=d.get("market_cap"),
            value_score=score,
            score_cheapness_pts=cheap_pts,
            score_quality_pts=quality_pts,
            score_penalty_pts=penalty_pts,
            return_6m_pct=(r6m * 100.0 if r6m is not None else None),
            above_sma200=(price > sma200 if price is not None and sma200 else None),
            trend_signal=_value_trend_signal(r6m, price, sma200),
            pe_ratio=d.get("pe_ratio"),
            forward_pe=d.get("forward_pe"),
            price_to_book=d.get("price_to_book"),
            price_to_sales=d.get("price_to_sales"),
            ev_to_ebitda=d.get("ev_to_ebitda"),
            peg_ratio=d.get("peg_ratio"),
            fcf_yield_pct=fcf_vals[i],
            dividend_yield_pct=d.get("dividend_yield_pct"),
            return_on_assets_pct=d.get("return_on_assets_pct"),
            current_ratio=d.get("current_ratio"),
            fcf_to_net_income=fcf_to_ni,
            debt_to_equity_pct=d.get("debt_to_equity_pct"),
            graham_number=graham_number,
            margin_of_safety_pct=margin_of_safety_pct,
            piotroski_score=fscore.get("score"),
            piotroski_max=fscore.get("max"),
            piotroski_bank_style=fscore.get("bank_style", False),
            piotroski_fiscal_year=fscore.get("fiscal_year"),
            piotroski_tests=fscore.get("tests", []),
        ))

    # ── Phase 4: group by sector, sort by score, cache ─────────────
    by_sym = {r.symbol: r for r in fetched}
    all_sector_rows = []
    for sector, syms in _MOMENTUM_UNIVERSE.items():
        sector_rows = [by_sym[s] for s in syms if s in by_sym]
        sector_rows.sort(
            key=lambda r: r.value_score if r.value_score is not None else -1.0,
            reverse=True,
        )
        etf_sym = _SECTOR_ETFS.get(sector)
        etf_info = etf_map.get(etf_sym, {}) if etf_sym else {}
        all_sector_rows.append((sector, sector_rows, etf_info))


    return {"rows": all_sector_rows, "fetched_at": datetime.now(UTC)}


@app.get("/v1/value/sectors", response_model=ValueSectorsResponse)
@limiter.limit("30/minute")
async def get_value_sectors(
    request: Request,
    limit: int = Query(default=10, ge=1, le=25),
) -> ValueSectorsResponse:
    """Top-N value stocks per GICS sector, scored with a professional-grade,
    sector-relative value-factor composite.

    Shares the 110-stock universe with /v1/momentum/sectors (same 11 GICS sectors),
    so both screens cover the same stocks — but the two scores are not on the same
    scale (value adds absolute quality-overlay points on top of percentile ranks;
    momentum's trend/RSI overlay differs too), so don't compare the numbers directly:
      - EBITDA/EV earnings yield, book yield (1/P-B), FCF yield, and sales yield
        (1/P-S) — each percentile-ranked against SECTOR peers only (not the full
        cross-sector universe), since sectors trade at structurally different multiples
      - PEG ratio (growth-adjusted cheapness) and dividend yield as secondary tilts
      - Quality overlay: ROA, current ratio, FCF-vs-net-income (earnings quality), and
        Debt/Equity, so a high score isn't a value trap or an accounting mirage
      - Graham Number margin-of-safety: a separate, absolute (non-relative) intrinsic-
        value estimate shown alongside the score, not blended into it
      - Piotroski F-score (0-9): a year-over-year financial-strength check from the
        annual statements, also shown alongside the score, not blended into it
    Not investment advice.
    """
    cache_key = "value_sectors_all"

    cached = await _screener_cache_get_or_build(cache_key, _VALUE_FETCH_LOCK, _build_value_sectors_cache)
    all_sector_rows = cached["rows"]
    fetched_at: datetime = cached["fetched_at"]

    sectors = [
        SectorValue(
            sector=sector,
            stocks=rows[:limit],
            etf_symbol=_SECTOR_ETFS.get(sector),
            etf_price=etf_info.get("close_price"),
            etf_change_pct=etf_info.get("day_change_pct"),
            etf_prev_close=(
                etf_info.get("close_price") / (1 + etf_info["day_change_pct"] / 100)
                if etf_info.get("close_price") and etf_info.get("day_change_pct") is not None
                else None
            ),
        )
        for sector, rows, etf_info in all_sector_rows
    ]
    return ValueSectorsResponse(sectors=sectors, limit=limit, fetched_at_utc=fetched_at)
