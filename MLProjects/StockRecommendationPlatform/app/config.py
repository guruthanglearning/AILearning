from pydantic_settings import BaseSettings, SettingsConfigDict


class Settings(BaseSettings):
    model_config = SettingsConfigDict(env_file=".env", extra="ignore")

    redis_url: str = "redis://localhost:6379/0"
    use_redis: bool = False
    finnhub_api_key: str | None = None
    quote_stale_seconds: int = 120
    agent_timeout_seconds: float = 45.0

    # Phase 0 — Postgres
    database_url: str = "postgresql+asyncpg://rec:rec@localhost:5433/recommendation"

    # Phase 0b — Polygon (absent → yfinance fallback)
    polygon_api_key: str | None = None
    # Set POLYGON_REALTIME=true in .env to use the real-time WebSocket (requires paid Polygon plan)
    polygon_realtime: bool = False

    # Phase 2 — batch concurrency
    batch_concurrency: int = 5

    # Build the Momentum + Value screener caches in the background at startup, so the
    # first visitor to those pages doesn't wait ~10-60 s for a cold yfinance fan-out.
    # Set WARM_SCREENERS_ON_STARTUP=false to skip (tests do, so they never hit Yahoo).
    warm_screeners_on_startup: bool = True

    # Phase 11 — Claude LLM decision engine
    anthropic_api_key: str | None = None

    # Phase 12 — OpenAI (GPT-4o mini) as an alternate model provider
    openai_api_key: str | None = None

    # Phase 6 — API hardening
    cors_origins: str = "http://localhost:3001"  # CORS_ORIGINS env var; set to https://your-domain.com for prod (comma-separated)
    rate_limit_default: str = "200/minute"   # global fallback for all routes
    rate_limit_analysis: str = "30/minute"   # POST/GET /v1/analysis/run (expensive)
    rate_limit_batch: str = "5/minute"       # POST /v1/analysis/batch (spawns background job)

    # Phase 5 — Observability
    log_level: str = "INFO"
    otel_enabled: bool = False
    otel_endpoint: str = ""      # e.g. "http://localhost:4317"; empty → ConsoleSpanExporter
    metrics_enabled: bool = True


settings = Settings()
