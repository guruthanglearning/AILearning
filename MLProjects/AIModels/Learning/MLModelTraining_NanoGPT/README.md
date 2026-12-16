# NanoGPT in .NET — Character-Level Language Model with TorchSharp

A learning project that trains a small GPT-style, character-level language model on Shakespeare in **C# / .NET 8** using **TorchSharp**, the .NET bindings for PyTorch's LibTorch engine. Around the training core it adds what a real ML system needs: a REST API, a web dashboard, a model-diagnostics service, containerized deployment, monitoring configuration, and automated tests.

The goal is to show the full ML engineering lifecycle in the .NET ecosystem: **data → model → training → checkpoints → serving → UI → operations**.

---

## Table of Contents

1. [What the Project Does](#1-what-the-project-does)
2. [Implementation Status](#2-implementation-status)
3. [Technology Stack](#3-technology-stack)
4. [System Architecture](#4-system-architecture)
5. [Model Architecture](#5-model-architecture)
6. [Data Pipeline](#6-data-pipeline)
7. [Training Workflow](#7-training-workflow)
8. [Text Generation (Inference)](#8-text-generation-inference)
9. [Configuration Reference](#9-configuration-reference)
10. [API Reference](#10-api-reference)
11. [Web Dashboard](#11-web-dashboard)
12. [TorchSharp Inspector](#12-torchsharp-inspector)
13. [Project Structure](#13-project-structure)
14. [Software Development Lifecycle](#14-software-development-lifecycle)
15. [Known Issues and Roadmap](#15-known-issues-and-roadmap)

---

## 1. What the Project Does

| Capability | Description |
|---|---|
| **Train** | A console app trains a character-level language model on the Tiny Shakespeare corpus (~1.1M characters) with AdamW, gradient clipping, periodic validation and checkpointing. |
| **Measure** | Training loss is logged every step. Validation loss and **perplexity** (`exp(loss)`) are computed every `eval_interval` steps. |
| **Persist** | Model weights are saved as TorchSharp `.pt` checkpoints on each new best validation loss (with a `.metrics` side file) and every `save_interval` steps. |
| **Serve** | An ASP.NET Core minimal API exposes generation, model status, training status and metrics endpoints, with Swagger/OpenAPI docs. |
| **Interact** | A Razor Pages dashboard lets a user enter a prompt, choose length and temperature, and view the generated text. |
| **Diagnose** | A separate MVC app (TorchSharp Inspector) reports system and runtime diagnostics and checks the TorchSharp installation. |
| **Operate** | Docker Compose runs the services alongside Prometheus and Grafana. PowerShell and Bash scripts handle build, test and deploy. |

---

## 2. Implementation Status

This is a learning project, and some parts are deliberately simplified. The table separates what runs end to end from what is scaffolded.

| Area | Status | Details |
|---|---|---|
| Data download and train/validation split | ✅ Working | `scripts/download_data.ps1` |
| Character vocabulary and batching | ✅ Working | `CharacterVocabulary`, `TextDataSource` |
| Training loop, evaluation, checkpointing | ✅ Working | `NanoGptTrainer`, run via `NanoGpt.Training` |
| Sampling from a trained model | ✅ Working (console) | `NanoGptTrainer.GenerateText`, printed at the end of training |
| Model architecture | ⚠️ Simplified | Embeddings → stacked **linear** layers → LayerNorm → LM head. No self-attention yet (see [§5](#5-model-architecture)). |
| API `/api/generate` | ⚠️ Placeholder output | Validates input and returns **canned Shakespeare-style continuations** chosen by keywords in the prompt. It does not run the model or load checkpoint weights yet. `temperature` is accepted but not used. |
| API `/api/model/status`, `/api/training/status`, `/api/metrics` | ⚠️ Static values | Return fixed example values, not live training state |
| API `/api/training/start` | ⚠️ Stub | Returns `202 Accepted` with a new training ID but does not start training |
| Dashboard | ⚠️ Partial | Generation form and API health indicator work against the API. The "Model Info" and "Training Metrics" cards are hard-coded. |
| TorchSharp Inspector | ⚠️ Partial | Home page, diagnostics, `/health` and `/api/version` work. `/api/inspector/*` endpoints return **500** because their services aren't registered in DI. |
| Prometheus / Grafana | ⚠️ Config only | Containers and datasource are configured, but no service exposes a Prometheus `/metrics` endpoint and no Grafana dashboards are provisioned. |
| Automated tests | ✅ 32 passing | Unit 12, integration 11, inspector 9 (see [§14.4](#144-testing)) |

---

## 3. Technology Stack

| Layer | Technology |
|---|---|
| Language / runtime | C# on **.NET 8** (`net8.0`) for every project |
| Deep learning | **TorchSharp-cpu 0.105.1** (LibTorch). The trainer uses CUDA automatically when `torch.cuda.is_available()`. |
| API | ASP.NET Core 8 minimal APIs, Swashbuckle 6.6.2 (Swagger/OpenAPI), health checks, CORS |
| UI | ASP.NET Core Razor Pages, Bootstrap 5, jQuery |
| Diagnostics app | ASP.NET Core MVC + Web API controllers |
| Logging | Serilog (console + daily rolling files) |
| Testing | xUnit, `Microsoft.AspNetCore.Mvc.Testing` (`WebApplicationFactory`), FluentAssertions, Moq |
| Containers | Docker, Docker Compose |
| Monitoring | Prometheus, Grafana |
| Automation | PowerShell (`build.ps1`, `deploy.ps1`, `scripts/*.ps1`) and Bash (`deploy.sh`) |

NuGet packages restore into the workspace's shared folder, `shared_Environment/dotnet/packages`, set by `Directory.Build.props`.

---

## 4. System Architecture

### 4.1 Component view

```mermaid
flowchart LR
    subgraph Offline["Offline: training"]
        DL["download_data.ps1"] --> DATA[("data/<br/>shakespeare_train.txt<br/>shakespeare_val.txt")]
        CFG[("config.json")] --> TR["NanoGpt.Training<br/>(console)"]
        DATA --> TR
        TR --> CORE["NanoGpt.Core<br/>model · trainer · data"]
        TR --> CK[("checkpoints/<br/>*.pt + *.metrics")]
        TR --> LOGS[("logs/")]
    end

    subgraph Online["Online: serving"]
        USER(("User")) --> DASH["NanoGpt.Dashboard<br/>Razor Pages"]
        DASH -- "HTTP JSON" --> API["NanoGpt.Api<br/>minimal API + Swagger"]
        API --> CORE2["NanoGpt.Core"]
        CFG --> API
        CK -. "planned: load weights" .-> API
        INS["TorchSharp Inspector<br/>MVC + API"] -. "planned: inspect" .-> CK
    end

    subgraph Ops["Operations"]
        PROM["Prometheus"] --> GRAF["Grafana"]
    end
```

### 4.2 Projects and responsibilities

| Project | Type | Responsibility |
|---|---|---|
| `NanoGpt.Core` | Class library | Domain core: configuration types, vocabulary, data batching, the `NanoGptLanguageModel` module, the `NanoGptTrainer`, metrics records |
| `NanoGpt.Training` | Console app | Training entry point: loads `config.json`, validates data files, runs training, logs a summary, prints a generated sample |
| `NanoGpt.Api` | ASP.NET Core minimal API | HTTP interface for generation, status, metrics and training control; Swagger UI; `/health` |
| `NanoGpt.Dashboard` | ASP.NET Core Razor Pages | Browser UI that calls the API through a named `HttpClient` |
| `TorchSharpInspector` | ASP.NET Core MVC | Diagnostics UI and API for the runtime and model checkpoints |
| `NanoGpt.Tests.Unit` | xUnit | Unit tests for tokenization, configuration and perplexity logic |
| `NanoGpt.Tests.Integration` | xUnit + `WebApplicationFactory` | In-process HTTP tests of the API contract and `config.json` |
| `TorchSharpInspector.Tests` | xUnit | Inspector controller and service tests |

`NanoGpt.sln` contains the six `NanoGpt.*` projects. `TorchSharpInspector` and its tests are built separately.

### 4.3 Request flow: generating text from the dashboard

```mermaid
sequenceDiagram
    actor U as User
    participant D as Dashboard (Razor Page)
    participant A as NanoGpt.Api
    U->>D: GET /
    D->>A: GET /health
    A-->>D: 200 "Healthy"
    D-->>U: Page with "API healthy" badge
    U->>D: POST ?handler=Generate (prompt, maxTokens, temperature)
    D->>A: GET /health
    D->>A: POST /api/generate {prompt, maxTokens, temperature}
    alt prompt is null
        A-->>D: 400 {error}
    else valid
        A-->>D: 200 {generatedText, tokenCount, completionTime, modelVersion}
    end
    D-->>U: Generated text, token count, response time
```

### 4.4 Deployment topology (Docker Compose)

All containers share the `nanogpt-network` bridge network.

| Service | Image / build | Host port → container | Volumes |
|---|---|---|---|
| `nanogpt-api` | `./Dockerfile` (aspnet 8.0) | `8080→8080`, `8081→8081` | `./logs`, `./data`, `./checkpoints` |
| `nanogpt-dashboard` | `./NanoGpt.Dashboard/Dockerfile` | `5169→8080` | — |
| `torchsharp-inspector` | `./TorchSharpInspector/Dockerfile` | `8082→8080` | `./logs`, `./checkpoints → /app/models`, `./TorchSharpInspector/reports` |
| `prometheus` | `prom/prometheus` | `9090→9090` | `./monitoring/prometheus.yml` |
| `grafana` | `grafana/grafana` | `127.0.0.1:3001→3000` (localhost only) | `grafana-storage` (named volume), provisioning folders |

---

## 5. Model Architecture

`NanoGpt.Core/Model/NanoGptLanguageModel.cs` is a `torch.nn.Module` with this forward pass:

```text
input token ids  [B, T]
   │
   ├─ token embedding     Embedding(vocab_size, embedding_dim)      → [B, T, C]
   ├─ position embedding  Embedding(block_size, embedding_dim)      → [T, C]  (broadcast)
   │
   x = tok_emb + pos_emb                                            → [B, T, C]
   │
   ├─ num_layers × Linear(C, C, bias = false)                       → [B, T, C]
   ├─ LayerNorm(C)
   └─ LM head Linear(C, vocab_size, bias = false)                   → logits [B, T, vocab]

loss = cross_entropy(logits.view(-1, vocab), targets.view(-1))
```

- `B` = batch size, `T` = sequence length (≤ `block_size`), `C` = `embedding_dim`.
- With the default config, the model has 6 layers, `C = 384` and a context of 256 characters. `vocab_size` is overridden at training time with the actual number of distinct characters in the corpus (65 for Tiny Shakespeare).
- **Simplification:** a full GPT block is `LayerNorm → multi-head causal self-attention → residual → LayerNorm → MLP → residual`. Here each block is a single linear projection, so the model has **no attention and no causal mask**. It learns per-position character statistics but cannot attend across the context. `num_heads` and `dropout` are read from the config but not used yet. Adding real transformer blocks is the main item in the [roadmap](#15-known-issues-and-roadmap).
- Memory: `Forward` and `ForwardWithLoss` run inside `torch.NewDisposeScope()`, so their intermediate tensors are freed and only the results (logits, loss) are moved out. The training loop doesn't yet dispose those results or the CPU batch tensors, so native memory is reclaimed only by the .NET garbage collector ([known issue 11](#15-known-issues-and-roadmap)).

---

## 6. Data Pipeline

```mermaid
flowchart LR
    SRC["karpathy/char-rnn<br/>tinyshakespeare/input.txt"] -->|Invoke-WebRequest| FULL["data/shakespeare.txt"]
    FULL -->|first 90%| TRAIN["data/shakespeare_train.txt"]
    FULL -->|last 10%| VAL["data/shakespeare_val.txt"]
    TRAIN --> VOCAB["CharacterVocabulary<br/>(sorted distinct chars<br/>of train + val)"]
    VAL --> VOCAB
    VOCAB --> ENC["encode text → int[]"]
    ENC --> BATCH["GetBatch(batch_size)<br/>random windows of block_size"]
```

1. **Download.** `scripts/download_data.ps1` fetches Tiny Shakespeare and writes a 90/10 character split into `data/`. The data files are git-ignored; `data/.gitkeep` keeps the folder.
2. **Vocabulary.** `CharacterVocabulary` is built from the **union** of training and validation text, so both splits share one id space. Ids are assigned in sorted character order.
3. **Encoding.** Each split is encoded once into an `int[]`.
4. **Batching.** `TextDataSource.GetBatch` samples `batch_size` random start offsets. Each input is a window of `block_size` characters, and its target is the same window shifted by one character (next-character prediction). It throws unless the corpus has at least `block_size + 2` characters.

---

## 7. Training Workflow

```mermaid
flowchart TD
    S(["dotnet run --project NanoGpt.Training"]) --> L[Load config.json<br/>snake_case → TrainingConfig]
    L --> V{Train & val<br/>files exist?}
    V -- no --> X([Exit 1: run download_data.ps1])
    V -- yes --> I[Build unified vocabulary<br/>create model on CUDA or CPU<br/>AdamW optimizer]
    I --> LOOP[[for iteration = 1 … max_iters]]
    LOOP --> B[Sample batch → forward → cross-entropy loss]
    B --> BW[Backward · clip_grad_norm · optimizer step]
    BW --> E{iteration % eval_interval == 0?}
    E -- yes --> EV[Average val loss over eval_iters batches<br/>perplexity = exp loss]
    EV --> BEST{Best val loss so far?}
    BEST -- yes --> CK1[Save checkpoint + .metrics]
    E -- no --> SAVE
    BEST -- no --> SAVE
    CK1 --> SAVE{iteration % save_interval == 0?}
    SAVE -- yes --> CK2[Save periodic checkpoint]
    SAVE -- no --> NEXT
    CK2 --> NEXT[Log iteration metrics]
    NEXT --> LOOP
    LOOP -- done --> SUM[Log summary: best val loss, perplexity,<br/>steps, last checkpoint]
    SUM --> GEN[Generate 200-char sample from 'The ']
```

| Aspect | Implementation |
|---|---|
| Device | `torch.CUDA` if available, else `torch.CPU`; logged at startup |
| Optimizer | `AdamW(lr = learning_rate, weight_decay = weight_decay)` |
| Gradient clipping | `clip_grad_norm_(parameters, gradient_clip)` when `gradient_clip > 0` |
| Learning rate | Constant (no schedule) |
| Evaluation | Every `eval_interval` steps: mean loss over `eval_iters` validation batches, plus perplexity |
| Checkpoints | `checkpoints/nanogpt-iter{NNNNNN}.pt`. A `.metrics` file (`loss=…,perplexity=…`) is written when the checkpoint follows an evaluation. Saved on every new best validation loss and every `save_interval` steps. |
| Logging | Serilog to the console and `logs/training_{date}.log`. Each step logs iteration, train loss, val loss (or `-`) and learning rate. |
| Output | `TrainingSummary(BestValidation, History, LastCheckpointPath)` |

Run it:

```powershell
.\scripts\download_data.ps1
dotnet run --project NanoGpt.Training --configuration Release              # uses ./config.json
dotnet run --project NanoGpt.Training --configuration Release -- my.json   # custom config
```

Exit code `0` means success. `1` means a missing or invalid config, missing data files, or a training exception.

---

## 8. Text Generation (Inference)

**From a trained model (console):** `NanoGptTrainer.GenerateText(maxTokens, prompt)` encodes the prompt and then, for each new character:
1. crops the context to the last `block_size` tokens
2. runs `Forward`, takes the logits at the last position and applies softmax
3. samples the next id with `torch.multinomial` and appends it

It decodes the result and strips the prompt, so for a non-empty prompt only the new text is returned. An empty prompt seeds the model with a single space, and that space is included at the start of the result. A prompt character that's missing from the vocabulary throws.

**Through the API:** `/api/generate` currently returns placeholder continuations (see [§2](#2-implementation-status)). The API builds a `NanoGptLanguageModel` singleton from `config.json` when a `checkpoints/*.pt` file exists, or from a default config otherwise, but it doesn't load the weights or call the model yet.

---

## 9. Configuration Reference

`config.json` maps onto `NanoGpt.Core.Configuration.TrainingConfig`. Keys are snake_case and are bound with `[JsonPropertyName]` attributes.

```json
{
  "model":        { "vocab_size": 256, "block_size": 256, "embedding_dim": 384,
                    "num_layers": 6, "num_heads": 6, "dropout": 0.2 },
  "optimization": { "batch_size": 64, "learning_rate": 3e-4, "max_iters": 5000,
                    "eval_interval": 500, "eval_iters": 200,
                    "weight_decay": 0.1, "gradient_clip": 1.0 },
  "dataset":      { "training_file": "data/shakespeare_train.txt",
                    "validation_file": "data/shakespeare_val.txt" },
  "checkpointing":{ "output_directory": "checkpoints", "save_interval": 1000 },
  "monitoring":   { "log_directory": "logs", "enable_tensorboard": false }
}
```

| Section.key | C# property | Default | Used by |
|---|---|---|---|
| `model.vocab_size` | `ModelConfig.VocabSize` | 256 | Model (the trainer replaces it with the corpus vocabulary size) |
| `model.block_size` | `BlockSize` | 256 | Model positions, batch window, generation context |
| `model.embedding_dim` | `EmbeddingDimension` | 384 | Model width |
| `model.num_layers` | `NumLayers` | 6 | Number of stacked layers |
| `model.num_heads` | `NumHeads` | 6 | *Not used yet (no attention)* |
| `model.dropout` | `Dropout` | 0.2 | *Not used yet* |
| `optimization.batch_size` | `BatchSize` | 64 | Batches for training and evaluation |
| `optimization.learning_rate` | `LearningRate` | 3e-4 | AdamW |
| `optimization.max_iters` | `MaxIterations` | 2000 | Training steps |
| `optimization.eval_interval` | `EvaluationInterval` | 100 | Evaluation frequency |
| `optimization.eval_iters` | `EvaluationIterations` | 20 | Batches per evaluation |
| `optimization.weight_decay` | `WeightDecay` | 0.1 | AdamW |
| `optimization.gradient_clip` | `GradientClip` | 1.0 | Gradient-norm clipping (0 disables) |
| `dataset.training_file` | `DatasetConfig.TrainingFile` | *required* | Training corpus path |
| `dataset.validation_file` | `ValidationFile` | *required* | Validation corpus path |
| `checkpointing.output_directory` | `CheckpointConfig.OutputDirectory` | `checkpoints` | Checkpoint folder |
| `checkpointing.save_interval` | `SaveInterval` | 200 | Periodic checkpoint frequency (0 disables) |
| `monitoring.log_directory` | `MonitoringConfig.LogDirectory` | `logs` | Created at training start |
| `monitoring.enable_tensorboard` | `EnableTensorBoard` | false | *Not used yet* |

"Default" is the C# property default, which applies when a key is omitted. `config.json` overrides several of them: for example `max_iters` is 5000 in the file and 2000 by default. An integration test loads `config.json` through `TrainingConfig` with unmapped keys disallowed, so any key in the file that no property maps to fails `dotnet test`. It also compares every `model` and `dataset` value, plus `batch_size`, `learning_rate` and `max_iters`, with the raw JSON. `dotnet build` alone doesn't catch it.

---

## 10. API Reference

**Base URL:** `http://localhost:8080` in Docker, or `http://localhost:5012` with `dotnet run` (`https://localhost:7039` with the `https` profile).

- **Swagger UI:** `/swagger`
- **OpenAPI document:** `/swagger/v1/swagger.json`
- **JSON format:** responses use **camelCase** property names.

| Method | Route | Purpose | Success response |
|---|---|---|---|
| GET | `/health` | Liveness check | `200 text/plain` `Healthy` |
| GET | `/api/model/status` | Model status | `200 {status, modelType, version, timestamp, environment}` |
| POST | `/api/generate` | Generate a continuation | `200 {generatedText, tokenCount, completionTime, modelVersion}` |
| GET | `/api/training/status` | Training status | `200 {status, lastTraining, epochs, loss, perplexity}` |
| GET | `/api/metrics` | Model metrics | `200 {trainingLoss, validationLoss, perplexity, tokensProcessed, requestCount, uptime, lastUpdated}` |
| POST | `/api/training/start` | Request a training run | `202 {message, trainingId, estimatedDuration, status}` |

### `POST /api/generate`

```json
{ "prompt": "HAMLET:", "maxTokens": 100, "temperature": 0.7 }
```

| Field | Type | Rules |
|---|---|---|
| `prompt` | string | **Required, non-null** (marked required in OpenAPI). `""` is allowed. `null` → **400** `{ "error": "Prompt is required. …" }` |
| `maxTokens` | int | Default 100; caps the reported `tokenCount` |
| `temperature` | double | Default 0.7; accepted but not used yet |

```powershell
Invoke-RestMethod -Method Post -Uri http://localhost:8080/api/generate `
  -ContentType 'application/json' -Body '{"prompt":"ROMEO:","maxTokens":80}'
```

`test-api.ps1` and `simple-test.ps1` run a batch of these calls against a running API.

**Cross-cutting behavior**
- **CORS:** policy `AllowAll`, meaning any origin, method and header. Fine for local learning, but restrict it before any real deployment.
- **Logging:** Serilog writes to the console and `logs/nanogpt-api-{date}.txt`.
- **Errors:** unhandled endpoint errors return RFC 7807 `Problem` responses with status 500.

---

## 11. Web Dashboard

`NanoGpt.Dashboard` is a Razor Pages app with one main page, `Pages/Index`.

- **API health badge:** calls `GET /health` on page load and before each generation.
- **Generation form:**
  - prompt (default `HAMLET:`)
  - max tokens (10–500, step 10)
  - temperature
  - presets: Classic, Precise, Creative and Experimental
  - explanations of each parameter
- **Results panel:** generated text, token count, round-trip response time, and API errors with their status and body.
- **Empty prompt:** a blank prompt box binds as `null`, so the page sends `""` instead.
- **API address:** the named `HttpClient` `NanoGptApi` uses a fixed base address of **`http://localhost:8080/`** with a 30-second timeout.

Run it locally with `dotnet run --project NanoGpt.Dashboard` (http://localhost:5169). It needs the API listening on port 8080: either the Docker API, or `dotnet run --project NanoGpt.Api --urls http://localhost:8080`.

---

## 12. TorchSharp Inspector

`TorchSharpInspector/` is a diagnostics app for the TorchSharp runtime and trained checkpoints (MVC views + `api/inspector` controller + Swagger).

| Route | Status |
|---|---|
| `/` (Home) | ✅ Shows system diagnostics: TorchSharp and .NET versions, operating system, processor, and runtime details |
| `/Home/SystemDiagnostics`, `/Home/ValidateTorchSharp` | ✅ JSON diagnostics and installation check |
| `/health`, `/api/health`, `/api/version` | ✅ |
| `/api/inspector/system`, `/validate`, `/inspect`, `/export/{format}`, `/checkpoints` | ⚠️ Return 500: `InspectorController` depends on `ITorchSharpInspectorService` and `IReportExportService`, which aren't registered in `Program.cs` (and `IReportExportService` has no implementation) |

`TorchSharpInspector/README.md` and `API_DOCUMENTATION.md` describe the intended inspection, benchmarking and export features in detail. Four test files covering those features are kept as `*.cs.disabled` until the services exist.

---

## 13. Project Structure

```text
MLModelTraining_NanoGPT/
├── NanoGpt.sln
├── Directory.Build.props            # NuGet restore path → shared_Environment/dotnet/packages
├── config.json                      # model / optimization / dataset / checkpointing / monitoring
├── Dockerfile                       # API image (multi-stage, .NET 8)
├── docker-compose.yml               # api, dashboard, inspector, prometheus, grafana
├── build.ps1                        # clean → restore → build → test → publish [→ docker]
├── deploy.ps1 / deploy.sh           # prerequisites → build → test → compose up → health wait
├── test-api.ps1 / simple-test.ps1   # smoke tests against a running API
├── requirements.txt                 # reference list of NuGet dependencies (not pip)
├── scripts/
│   ├── download_data.ps1            # fetch Tiny Shakespeare, 90/10 split
│   └── setup.ps1                    # clean / restore / build helper
├── data/.gitkeep                    # corpus files are git-ignored
├── monitoring/
│   ├── prometheus.yml               # scrape config
│   └── grafana/datasources/prometheus.yml
├── NanoGpt.Core/
│   ├── Configuration/TrainingConfig.cs
│   ├── Data/CharacterVocabulary.cs · TextDataSource.cs
│   ├── Metrics/TrainingMetrics.cs
│   ├── Model/NanoGptLanguageModel.cs
│   └── Training/NanoGptTrainer.cs
├── NanoGpt.Training/Program.cs      # training CLI
├── NanoGpt.Api/Program.cs           # minimal API, Swagger, health, Serilog
├── NanoGpt.Dashboard/               # Razor Pages UI (+ its own Dockerfile)
├── NanoGpt.Tests.Unit/
├── NanoGpt.Tests.Integration/
├── TorchSharpInspector/             # diagnostics MVC app (+ Dockerfile, docs)
└── TorchSharpInspector.Tests/
```

Git-ignored runtime folders: `data/*.txt`, `checkpoints/`, `logs/`, `bin/`, `obj/`, `publish/`.

---

## 14. Software Development Lifecycle

### 14.1 Requirements and design

| Requirement | How it is met |
|---|---|
| Train a GPT-style model natively in .NET | TorchSharp `nn.Module`, AdamW, autograd, `.pt` serialization |
| Reproducible configuration | A single `config.json` bound to strongly typed records |
| Observable training | Per-step structured logs, periodic validation loss and perplexity, `.metrics` files |
| Serve the model over HTTP | Minimal API with an OpenAPI contract and health checks |
| Human-friendly UI | Razor Pages dashboard |
| Diagnose the ML runtime | TorchSharp Inspector |
| Repeatable deployment | Multi-stage Dockerfiles, Compose, deploy scripts |
| Quality gates | Unit, integration and inspector test suites |

**Design principles**
- **Separation of concerns:** all ML logic lives in `NanoGpt.Core`, and the training CLI and API are thin hosts around it.
- **Strongly typed configuration:** the JSON maps onto `TrainingConfig`, and an integration test guards that mapping.
- **Contract-first API:** camelCase JSON, an OpenAPI schema with required fields, and tests that pin the contract.
- **Explicit native-memory scopes:** the model's forward passes run inside TorchSharp dispose scopes. Extending this to the training loop is on the roadmap.

### 14.2 Development environment

**Prerequisites**
- .NET 8 SDK or later. A newer SDK can build `net8.0`, but running it needs the .NET 8 runtime.
- PowerShell 7+ (Windows) or Bash (Linux/macOS)
- Docker Desktop, for the containerized stack
- Optional: an NVIDIA GPU with CUDA. To use it, swap `TorchSharp-cpu` for a CUDA build of TorchSharp.

**Run each piece locally:**

```powershell
cd MLProjects\AIModels\Learning\MLModelTraining_NanoGPT
.\scripts\download_data.ps1
dotnet build NanoGpt.sln

dotnet run --project NanoGpt.Training                               # train
dotnet run --project NanoGpt.Api --urls http://localhost:8080       # API + /swagger
dotnet run --project NanoGpt.Dashboard                              # UI on http://localhost:5169
dotnet run --project TorchSharpInspector\TorchSharpInspector.csproj # inspector
```

VS Code: `.vscode/tasks.json` has a **Launch NanoGPT Dashboard** task.

### 14.3 Build

```powershell
.\build.ps1                    # Release: clean, restore, build, unit + integration tests, publish to .\publish\{api,training}
.\build.ps1 -Mode Debug        # Debug configuration
.\build.ps1 -SkipTests         # skip the test step
.\build.ps1 -Deploy            # also docker build + docker-compose up -d
```

The API `Dockerfile` is a multi-stage build: `sdk:8.0` restore/build → publish → `aspnet:8.0` runtime image. It copies `data/` and `config.json` into the image. On a fresh checkout `data/` holds only `.gitkeep`, which is enough for the build and for the API's current endpoints. Run `scripts/download_data.ps1` first only if you want the corpus inside the image.

### 14.4 Testing

| Suite | Count | What it covers |
|---|---|---|
| `NanoGpt.Tests.Unit` | 12 | Character encode/decode round-trips, vocabulary construction, configuration bounds, 90/10 split arithmetic, perplexity = exp(loss). These test the logic with local helpers and don't call the `NanoGpt.Core` classes yet. |
| `NanoGpt.Tests.Integration` | 11 | In-process API through `WebApplicationFactory<Program>`: `/health`, model status, generation (valid, `""` → 200, `null` → 400), training status, metrics, training start, the **OpenAPI schema** (`prompt` required and non-null), the data file when present, and **`config.json` ↔ `TrainingConfig`** (unmapped keys disallowed; model, dataset and key optimization values compared) |
| `TorchSharpInspector.Tests` | 9 | `HomeController` actions, `SystemDiagnosticsService`, diagnostics model construction, basic sanity checks |

```powershell
dotnet test NanoGpt.sln                                   # unit + integration
dotnet test TorchSharpInspector.Tests                     # inspector
```

**Windows Smart App Control.** On machines with Smart App Control turned on, freshly built test DLLs may be skipped with *"An Application Control policy has blocked this file"*. That's a machine policy, not a test failure. Run the tests in a Linux SDK container instead:

```powershell
docker run --rm -v "${PWD}:/src:ro" mcr.microsoft.com/dotnet/sdk:8.0 bash -c "cp -r /src /work && cd /work && find . -type d \( -name bin -o -name obj \) -prune -exec rm -r {} + ; dotnet test NanoGpt.sln"
```

### 14.5 Deployment

> **Current state:** the full Compose stack doesn't come up working yet.
> - The inspector image doesn't build: its Dockerfile copies `../NanoGpt.Core` from outside its build context (known issue 13).
> - The dashboard image builds but uses a .NET 10 runtime for a `net8.0` app, so it exits at startup with *"You must install or update .NET to run this application"* (known issue 5).
> - Every container health check needs `curl`, which the images don't have (known issue 6).
> - The deploy scripts have fresh-checkout and health-wait problems (known issues 10 and 12).
>
> The **API container works**. Use the path below until those issues are fixed.

**Working path today: API in Docker, dashboard on the host**

```powershell
docker compose up -d --build nanogpt-api       # API on http://localhost:8080 (Swagger at /swagger)
Invoke-RestMethod http://localhost:8080/health # → Healthy  (docker ps shows "unhealthy": known issue 6)
dotnet run --project NanoGpt.Dashboard         # UI on http://localhost:5169, calls the API on :8080
docker compose down                            # stop; add -v to also delete the Grafana volume
```

Prometheus and Grafana can run alongside with `docker compose up -d prometheus grafana`, but they have no metrics to show yet (known issue 7).

**Full-stack scripts (after the known issues are fixed)**

```powershell
.\scripts\download_data.ps1      # optional: include the corpus in the API image
dotnet restore TorchSharpInspector; dotnet restore TorchSharpInspector.Tests   # once per fresh checkout (known issue 12)
.\deploy.ps1                      # check prerequisites → restore → build → test → compose build → compose up → wait for health
.\deploy.ps1 -SkipTests           # faster redeploy
.\deploy.ps1 -SkipBuild           # skip .NET restore/build/tests (Docker images are still rebuilt with --no-cache)
dotnet build TorchSharpInspector.Tests -c Release    # deploy.sh only, once per fresh checkout (known issue 12)
bash ./deploy.sh                  # Linux/macOS equivalent (--skip-tests, --skip-build); the file isn't marked executable
```

| URL | Service |
|---|---|
| http://localhost:8080/swagger | NanoGPT API |
| http://localhost:5169 | Dashboard (the host `dotnet run` above; the container doesn't start yet) |
| http://localhost:8082 | TorchSharp Inspector container (doesn't build yet). Run on the host instead (§14.2), where it listens on `http://localhost:5000` by default. |
| http://localhost:9090 | Prometheus |
| http://localhost:3001 | Grafana (reachable from this machine only) |

**Grafana credentials:** user `admin`, with the password from the `GRAFANA_ADMIN_PASSWORD` environment variable (default `admin`; Grafana asks you to change it on first login). Grafana reads the variable only when it first creates its database in the `grafana-storage` volume. To change the password later, run `docker compose exec grafana grafana cli admin reset-admin-password <new-password>`.

### 14.6 Monitoring and logging

| Signal | Where |
|---|---|
| Training logs | Console and `logs/training_{date}.log` |
| API logs | Console and `logs/nanogpt-api-{date}.txt`; the `./logs` volume in Docker |
| Inspector logs | Serilog, `./logs` volume |
| Checkpoint quality | `checkpoints/*.metrics` (`loss`, `perplexity`) |
| Liveness | `/health` on the API and inspector (the container health checks need `curl` added first; see [known issue 6](#15-known-issues-and-roadmap)) |
| Metrics | Prometheus scrapes `/metrics` on the three services every 10–15 s. Grafana is pre-wired to Prometheus as its default datasource. |

### 14.7 Maintenance

- **Dependencies:** versions are pinned in each `.csproj`; `requirements.txt` mirrors them for reference.
- **Configuration:** change `config.json` and keep the `Should_Handle_Configuration_Loading` integration test green.
- **API changes:** update the record types in `NanoGpt.Api/Program.cs`, the integration tests and §10 together. The dashboard depends on the camelCase response shape.

---

## 15. Known Issues and Roadmap

**Known issues**

| # | Issue | Effect |
|---|---|---|
| 1 | Model blocks are linear layers with no attention | Limited text quality; `num_heads` and `dropout` have no effect |
| 2 | `/api/generate` returns placeholder text and ignores `temperature`; checkpoint weights aren't loaded | The API and dashboard don't show real model output |
| 3 | Status, metrics and training-start endpoints are static or stubbed | Values don't reflect real training |
| 4 | The dashboard's API base address is hard-coded to `http://localhost:8080/`; Compose sets `API_URL`, but the code doesn't read it | In Docker, the dashboard container can't reach the API container |
| 5 | `NanoGpt.Dashboard/Dockerfile` and `TorchSharpInspector/Dockerfile` use .NET **10** base images for `net8.0` apps | The containers won't start without the .NET 8 runtime or roll-forward |
| 6 | Every container health check (the API `Dockerfile` `HEALTHCHECK` and all three Compose `healthcheck`s) runs `curl`, which the `mcr.microsoft.com/dotnet/aspnet` images don't include. The dashboard also has no `/health` endpoint. | The API, dashboard and inspector containers report **unhealthy** even when serving. `deploy.ps1`'s health wait times out. |
| 7 | No service exposes Prometheus metrics; `monitoring/grafana/dashboards/` doesn't exist | Prometheus targets are down and Grafana has no dashboards |
| 8 | Inspector `/api/inspector/*` services aren't registered | Those endpoints return 500 |
| 9 | Unit tests don't call `NanoGpt.Core` classes | Model, trainer and data classes have no direct unit coverage |
| 10 | `deploy.sh` runs with `set -e`, and its health-wait loop increments with `((attempt++))`, which returns a failing status when `attempt` is 0 | `deploy.sh` exits on the first unsuccessful health-wait iteration instead of retrying |
| 11 | `NanoGptTrainer.TrainAsync` doesn't dispose the `loss` and `logits` returned by `ForwardWithLoss`, and `EvaluateLoss` disposes `loss` but not `logits`. Neither disposes the CPU batch tensors from `GetBatch` (only their `.to(device)` copies are in `using`). | Native tensor memory per step is freed only when the GC finalizes the tensors, so memory use can grow during long runs |
| 12 | `deploy.ps1` and `deploy.sh` run `dotnet restore` at the project root, which restores only `NanoGpt.sln`, then build `TorchSharpInspector` with `--no-restore` | On a fresh checkout the deploy fails at the inspector build unless `TorchSharpInspector` (and its tests) were restored first. `deploy.sh` also runs `dotnet test TorchSharpInspector.Tests --no-build` right after building only the inspector app, even with `--skip-tests`, so it also needs the test project built in Release first. |
| 13 | `TorchSharpInspector/Dockerfile` copies `../NanoGpt.Core/…`, but Compose builds it with context `./TorchSharpInspector`, so paths outside the context aren't available | `docker compose build` (and therefore `docker compose up --build`, `deploy.ps1`, `deploy.sh`) fails with `"/NanoGpt.Core/NanoGpt.Core.csproj": not found` |

**Roadmap**
1. Replace the linear blocks with real transformer blocks: causal multi-head self-attention, MLP, residual connections, pre-LayerNorm and dropout.
2. Load the latest checkpoint in the API, and serve real sampling with temperature and top-k.
3. Run training as a background job behind `/api/training/start`, and report live status and metrics.
4. Make the dashboard read `API_URL`, add `/health`, align the Dockerfiles with .NET 8, and install `curl` (or use a .NET-based probe) for the health checks.
5. Expose Prometheus metrics (for example with `prometheus-net`) and provision Grafana dashboards.
6. Register and implement the inspector services, then re-enable the disabled tests.
7. Add unit tests that exercise `CharacterVocabulary`, `TextDataSource`, `NanoGptLanguageModel` and `NanoGptTrainer` directly.
8. Fix the `deploy.sh` health-wait loop (for example `attempt=$((attempt + 1))`), and add a `-SkipImageBuild` option for redeploying existing images.
9. Wrap each training and evaluation step in `torch.NewDisposeScope()` (or dispose `loss`, `logits` and the batch tensors explicitly).
10. Restore and build `TorchSharpInspector` and its tests in the deploy scripts (or add both to `NanoGpt.sln`), and gate `deploy.sh`'s inspector test on `--skip-tests`.
11. Fix the inspector image: drop the two `NanoGpt.Core` `COPY` lines (the project doesn't reference it), or build from the project root and update every `COPY` path in its Dockerfile to match.
12. Add a CI workflow (build + test on push).
