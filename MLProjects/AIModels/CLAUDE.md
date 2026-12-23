# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What this is

A learning sandbox for ML experimentation, not a production app. Two independent sub-projects live under `Learning/`:

- **`Learning/StockPredictionModels/`** — Python scripts that fetch stock data via `yfinance`, engineer 19 technical-indicator features, and train/compare 6 scikit-learn models (Random Forest, Logistic/Linear Regression, SVM/SVR) for direction and price prediction. Fully implemented and runnable.
- **`Learning/MLModelTraining_NanoGPT/`** — .NET 8 + TorchSharp (CPU) character-level NanoGPT trained on Shakespeare. `NanoGpt.sln` holds `NanoGpt.Core` (model, trainer, vocabulary, data loading), `NanoGpt.Training` (console trainer), `NanoGpt.Api` (minimal API), `NanoGpt.Dashboard` (Razor Pages UI), and unit and integration test projects. `TorchSharpInspector/` is a separate diagnostics web app with its own test project, not in the `.sln`.

## Commands (StockPredictionModels)

Use the shared virtual environment for this workspace, not a local venv (see repo-root instructions). All scripts live in `Learning/StockPredictionModels/`, not the `AIModels` root:

```powershell
cd D:\Study\AILearning\MLProjects\AIModels\Learning\StockPredictionModels

D:/Study/AILearning/shared_Environment/Scripts/pip.exe install -r requirements.txt

D:/Study/AILearning/shared_Environment/Scripts/python.exe simple_stock_predictor.py   # full pipeline: fetch AAPL data, engineer features, train & compare all 6 models
D:/Study/AILearning/shared_Environment/Scripts/python.exe interactive_tester.py       # interactive menu: single-stock analysis, compare stocks, feature-importance experiment, quick demo
D:/Study/AILearning/shared_Environment/Scripts/python.exe predict_direction.py        # interactive menu: single-symbol or batch UP/DOWN prediction via majority vote across 3 freshly-trained classifiers
D:/Study/AILearning/shared_Environment/Scripts/python.exe model_tester.py             # interactive menu: validation framework using precision/recall/F1/confusion matrix + regression metrics
D:/Study/AILearning/shared_Environment/Scripts/python.exe threshold_validator.py      # interactive menu: checks results against the project's minimum-performance thresholds
D:/Study/AILearning/shared_Environment/Scripts/python.exe threshold_demo.py           # standalone explainer of how thresholds are applied (no data fetch, no simple_stock_predictor import)
```

`interactive_tester.py`, `predict_direction.py`, `model_tester.py`, and `threshold_validator.py` all block on `input()` in a `while True` menu loop when run directly — they can't be run non-interactively to just "get output and exit"; only `simple_stock_predictor.py` and `threshold_demo.py` run straight through without prompting.

There is no test suite, linter, or build step — these are standalone, directly-executed scripts.

## Architecture (StockPredictionModels)

Everything downstream depends on three classes defined in `simple_stock_predictor.py`, which every other script imports rather than duplicating:

- `StockDataCollector` — wraps `yfinance` to pull OHLCV history for a symbol/period.
- `FeatureEngine` — turns raw OHLCV into exactly 19 new columns (3 price-based, 4 moving averages + 4 price/MA ratios, 2 volatility, 2 volume, RSI, 3 Bollinger Band columns) and builds three target variables: `Direction_Up` (binary), `Next_Day_Price` (regression), `Volatility_Class` (3-class, via `pd.cut`). **`Volatility_Class` is defined but never actually trained on anywhere in the codebase** — `SimpleMLModels` only has `train_direction_models()` and `train_price_models()`; no script trains a volatility classifier despite it being created every run.
- `SimpleMLModels` — trains 6 sklearn models (3 for direction, 3 for price — see Commands above) on a chronological (non-shuffled) 80/20 split with `StandardScaler`-normalized features, since shuffling would leak future data into training for a time series.

`interactive_tester.py`, `predict_direction.py`, `model_tester.py`, and `threshold_validator.py` all build on top of these three classes rather than re-implementing data fetching or feature engineering. `model_evaluation.py` is a separate, standalone visualization layer (ROC curves, scatter plots, confusion matrices) that consumes a results dict produced by the above rather than depending on the classes directly.

Performance thresholds (direction accuracy ≥45%/55%/60% for min/good/excellent; price R² ≥0.30/0.50/0.70; MAPE ≤10%/7%/5%) are treated as the project's success criteria — `threshold_validator.py` is the source of truth for these numbers if they need to be referenced elsewhere.

## Notes

- `Learning/StockPredictionModels/README.md` is a long, aspirational writeup — it references `quick_demo.py` and `test_setup.py`, which do not exist in the current file tree. Trust the actual `.py` files listed above over the README when they disagree.
- `MLModelTraining_NanoGPT`: build with `dotnet build NanoGpt.sln` and test with `dotnet test NanoGpt.sln` from that folder. Unit tests (12/12), `NanoGpt.Tests.Integration` (11/11) and `TorchSharpInspector.Tests` (9/9) all pass. The deploy scripts' health checks have their own tests in `tests/deploy/` (Pester for `deploy.ps1`, run under Windows PowerShell 5.1 and PowerShell 7; a Bash script for `deploy.sh`). They load the functions by dot-sourcing/sourcing, which skips `Main`/`main`, so keep that guard at the end of both scripts. The API returns camelCase JSON (the Dashboard depends on it), so assert camelCase property names in tests. `GenerateRequest.Prompt` is non-nullable and `[Required(AllowEmptyStrings = true)]`, and Swagger runs with `SupportNonNullableReferenceTypes()`, so OpenAPI lists it as required and non-null (Swashbuckle 6.6.2 has no `NonNullableReferenceTypesAsRequired`; an integration test checks the schema); `POST /api/generate` returns 400 for a JSON `null` prompt and 200 for `""`. If tests are skipped with "Application Control policy has blocked this file", Windows Smart App Control blocked a fresh DLL; that's not a test failure. Run them in the `mcr.microsoft.com/dotnet/sdk:8.0` container (command in the project README). Grafana's host port is published on `127.0.0.1` only (port 3002 by default) (other containers on the Compose network can still reach it); `GRAFANA_ADMIN_PASSWORD` only takes effect when the `grafana-storage` volume is first created. The API Dockerfile copies `data/`; `data/.gitkeep` keeps it present, so `docker compose build` works without the corpus. Download it only to bake it into the image or to train. Its README is code-verified: §2 *Implementation Status* and §15 *Known Issues* list what is simplified or stubbed (no attention in the model, placeholder `/api/generate` output, static status/metrics endpoints, no Prometheus `/metrics` exporter, unregistered inspector services, undisposed tensors in the trainer). The full Docker Compose stack works: `docker compose up -d --build` or `deploy.ps1`/`deploy.sh`, with the API, dashboard and inspector `healthy`; both deploy scripts exit non-zero if the inspector tests fail (the deploy doesn't run `NanoGpt.sln`'s tests) or any of the five services fails its content-checked health endpoint. The dashboard reads `API_URL`. It also runs in Kubernetes on Docker Desktop: `.\k8s\deploy.ps1` (namespace `nanogpt`, `:k8s` images with `imagePullPolicy: Never`, ingress hosts `app|api|inspector|grafana|prometheus.nanogpt.local`, one-time `k8s\add-hosts.ps1` as Administrator; `-Delete` removes it). Its Prometheus/Grafana ConfigMaps are generated from `monitoring/` by the script, and the Grafana Secret from `GRAFANA_ADMIN_PASSWORD`. Prometheus and Grafana host ports are 9091 and 3002 (overridable with `NANOGPT_PROMETHEUS_PORT`/`NANOGPT_GRAFANA_PORT`), to avoid StockRecommendationPlatform's Prometheus on 9090. `.ps1` scripts with emoji are saved as UTF-8 with BOM so Windows PowerShell 5.1 parses them; keep the BOM when editing. Keep those sections current when you change behavior. `USER_GUIDE.md` is older and less precise; trust the README and the code over it. Training data (`data/shakespeare*.txt`) is git-ignored; fetch it with `scripts/download_data.ps1`.
