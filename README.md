<div align="center">

# ⚡ AntigravityGateway

**OpenAI & Google Gemini HTTP/SSE Proxy with Multi-Account Docker Pool for Antigravity CLI (`agy`)**

[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square&logo=dotnet)](https://dotnet.microsoft.com/)
[![ASP.NET Core](https://img.shields.io/badge/ASP.NET%20Core-Minimal%20API-512BD4?style=flat-square)](https://learn.microsoft.com/aspnet/core/)
[![Docker](https://img.shields.io/badge/Docker-Multi--Account%20Pool-2496ED?style=flat-square&logo=docker&logoColor=white)](#-multi-account-docker-pool)
[![Scalar](https://img.shields.io/badge/Docs-Scalar%20OpenAPI-000000?style=flat-square)](https://scalar.com/)
[![Tests](https://img.shields.io/badge/Tests-45%20Passed-2ea44f?style=flat-square)](#development--testing)

Expose local or Docker-isolated **Antigravity CLI (`agy`)** instances via standard **Gemini** and **OpenAI** REST/SSE endpoints—with automatic quota failover, context re-hydration, image generation/editing, and built-in **Scalar Docs + AI Chat UI**.

[Quick Start](#-quick-start) · [Docker Pool](#-multi-account-docker-pool) · [Configuration](#-configuration) · [API Reference](#-api-reference) · [Examples](#-examples) · [Security](#-security)

</div>

---

## Features

- **Gemini & OpenAI Drop-in API**: Supports `:generateContent`, `:streamGenerateContent?alt=sse`, `:countTokens`, `/v1/chat/completions`, Vision (`inlineData` / `image_url`), and `/v1/images/generations`.
- **Image-to-Image Editing**: Pass `images` (base64) or `source_image_url` (`/_generated/...`) to `/v1/images/generations` for multi-turn image edits.
- **Multi-Account Docker Pool**: Orchestrates `N` isolated `AgyWorkerAgent` containers with least-busy round-robin routing and per-worker concurrency gates.
- **Transparent Failover & Context Re-hydration**: Buffers pre-content frames before the first token; on `429` quota, auth, or transport failure, cools down the worker, switches containers, and automatically re-hydrates recent conversation history.
- **Instant Mode Toggle**: Switch between Docker Pool and host `agy` CLI with a single `"UseWorkerPool": true | false` flag.
- **Built-in Web UI**: Interactive Scalar OpenAPI docs (`/scalar/v1`) and embedded **✨ AI Chat** (`/chat`) with image gen/edit, worker badges, and live pool health monitor.

---

## Architecture

```mermaid
flowchart LR
    Client["Client / SDK / /chat"] -->|"HTTP / SSE"| Proxy["AntigravityGateway (:5040)"]
    subgraph Proxy["AntigravityGateway"]
        EP["Gemini · OpenAI · Sessions · Health"] --> Runner["AgyCliRunner\nFailover · Pool · History"]
    end
    Runner -->|"UseWorkerPool = false"| Local["LocalWorkerTransport\nHost agy CLI"]
    Runner -->|"UseWorkerPool = true"| W1["agy-acc1 (:5101)"]
    Runner --> W2["agy-acc2 (:5102)"]
    Runner --> W3["agy-acc3 (:5103)"]
```

---

## Quick Start

### Prerequisites
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- **Antigravity CLI (`agy`)** authenticated on host *(Local mode)*, or **Docker Desktop** *(Pool mode)*

### Local Mode (Single Host Account)
```powershell
git clone https://github.com/NguyenTungSk2004/AntigravityGateway.git
cd AntigravityGateway
dotnet run --project src/AntigravityGateway
```

Server starts on **`http://localhost:5040`**:
- `/` → `/scalar/v1#ai-chat` — Scalar API Docs + embedded **✨ AI Chat**
- `/chat` — Standalone chat & image UI
- `/openapi/v1.json` — OpenAPI 3.x spec
- `/health` — Active mode, CLI health, and worker pool status

---

## Multi-Account Docker Pool (Full Stack — Recommended)

Deploy the entire stack (**`antigravity-gateway`** + **`agy-acc1..3`**) with Docker only — no .NET SDK required on the host.

### 1. Create Environment File
```powershell
copy docker\.env.example docker\.env
```
*(Optional: change `WORKER_SECRET`, `GATEWAY_PORT`, or `DEFAULT_MODEL` in `docker/.env`.)*

### 2. Build & Start Full Stack
```powershell
docker compose -f docker/docker-compose.yml up -d --build
```
Starts `agy-acc1` (`:5101`), `agy-acc2` (`:5102`), `agy-acc3` (`:5103`), and **`antigravity-gateway`** (`:5040`) on an internal Docker network (`agy-net`) with persistent volumes under `docker/worker-data/` and `docker/gateway-data/` *(both gitignored)*.

### 3. Authenticate Each Worker
```powershell
docker exec -it agy-acc1 agy login --no-browser
docker exec -it agy-acc2 agy login --no-browser
docker exec -it agy-acc3 agy login --no-browser
```
Verify status:
```powershell
docker exec -it agy-acc1 agy login --status
```

### 4. Open & Verify
- Web UI: `http://localhost:5040/chat` · Scalar Docs: `http://localhost:5040/scalar/v1`
- Health & pool metrics: `http://localhost:5040/health`
- Real account quota (`agy usage --json`): `http://localhost:5040/v1/quota`

> **Running the host proxy instead of the gateway container?** Copy `docker/appsettings.pool.example.json` into `src/AntigravityGateway/appsettings.Development.json` *(gitignored)* and run `dotnet run --project src/AntigravityGateway`.

---

## Configuration

Configure under `AgyProxy` in `src/AntigravityGateway/appsettings.json` (override secrets in `appsettings.Development.json`):

```json
{
  "AgyProxy": {
    "CliPath": "agy",
    "DefaultModel": "gemini-4-hydrogen-medium",
    "ApiKeys": [],
    "AllowedOrigins": ["*"],
    "SandboxWorkingDirectory": "sandbox-cwd",
    "MaxConcurrentRequests": 4,
    "RequestTimeoutSeconds": 120,
    "UseSandboxFlag": true,
    "UseWorkerPool": true,
    "QuotaCooldownSeconds": 120,
    "ErrorCooldownSeconds": 30,
    "MaxFailoverAttempts": 3,
    "FallbackOnPinnedWorkerQuota": false,
    "Workers": []
  }
}
```

| Option | Default | Description |
| :--- | :--- | :--- |
| `CliPath` | `"agy"` | CLI executable path for Local mode |
| `DefaultModel` | `"gemini-4-hydrogen-medium"` | Fallback model ID |
| `ApiKeys` | `[]` | Allowed API keys (`[]` disables auth for local dev) |
| `UseWorkerPool` | `true` | Routes via `Workers` when `true` and non-empty; forces host CLI when `false` |
| `Workers` | `[]` | Worker list: `{ Id, BaseUrl, ApiSecret, MaxConcurrentRequests, Enabled }` |
| `QuotaCooldownSeconds` | `120` | Cooldown on `429` / quota errors |
| `ErrorCooldownSeconds` | `30` | Cooldown on connection/transport errors (auto-probed if no healthy worker remains) |
| `MaxFailoverAttempts` | `3` | Max workers attempted per request |
| `FallbackOnPinnedWorkerQuota` | `false` | Re-hydrates conversation history onto another worker when pinned worker fails |
| `EnableAutoConversationDelta` | `true` | Maps matching stateless OpenAI/Gemini message prefixes to `agy --conversation` and sends delta turns on the same worker |
| `AutoConversationMaxEntries` | `500` | Maximum LRU prefix entries kept in memory for auto-session matching |
| `MaxConcurrentRequests` | `4` | Max concurrent processes in Local mode |
| `RequestTimeoutSeconds` | `120` | Per-request timeout (`>= 180s` for image endpoints) |

---

## API Reference

### Gemini API (`/v1beta` · `/v1`)
| Method | Endpoint | Description |
| :--- | :--- | :--- |
| `GET` | `/v1beta/models` · `/v1/models` | List models (`models/{id}`) |
| `GET` | `/v1beta/models/{model}` | Get model metadata |
| `POST` | `/v1beta/models/{model}:generateContent` | Non-streaming generation + `inlineData` images |
| `POST` | `/v1beta/models/{model}:streamGenerateContent?alt=sse` | SSE streaming (omit `alt=sse` for JSON array) |
| `POST` | `/v1beta/models/{model}:countTokens` | Token estimation |

### OpenAI API (`/v1` · `/v1beta/openai`)
| Method | Endpoint | Description |
| :--- | :--- | :--- |
| `GET` | `/v1beta/openai/models` · `/v1/models` *(Bearer)* | List models |
| `POST` | `/v1/chat/completions` | Chat completions (`stream: true/false`, Vision `image_url`) |
| `POST` | `/v1/images/generations` | Image generation & editing (`b64_json`, `url`, `images`, `source_image_url`; returns `X-Agy-Worker`) |

### Sessions & System
| Method | Endpoint | Description |
| :--- | :--- | :--- |
| `POST/GET/DELETE` | `/api/sessions[/{sessionId}]` | Manage persistent sessions |
| `POST` | `/api/sessions/{sessionId}/chat` · `/api/chat` | Chat reusing `agy --conversation` |
| `GET/DELETE` | `/api/agy/conversations[/{id}]` | List or clean CLI conversations across workers |
| `GET` | `/health` | Proxy mode, health, per-worker usage metrics & per-model cooldowns |
| `GET` | `/v1/quota` | Real account quota percentages & reset times from `agy usage --json` (60s cache; `?refresh=true` to bypass) |

Upstream quota/transport failures return standard HTTP status codes and headers: `429` (`rate_limit_exceeded` / `RESOURCE_EXHAUSTED`), `503` (`service_unavailable` / `UNAVAILABLE`), `Retry-After`, and `X-Request-Id`.

---

## Examples

### Google GenAI SDK (`@google/genai`)
```ts
import { GoogleGenAI } from "@google/genai";

const ai = new GoogleGenAI({
  apiKey: "your-proxy-key",
  httpOptions: { baseUrl: "http://localhost:5040" },
});

const res = await ai.models.generateContent({
  model: "gemini-4-hydrogen-medium",
  contents: "Explain ASP.NET Core Minimal APIs in 2 sentences.",
});
console.log(res.text);
```

### OpenAI Chat (`curl`)
```bash
curl -X POST http://localhost:5040/v1/chat/completions \
  -H "Authorization: Bearer your-proxy-key" \
  -H "Content-Type: application/json" \
  -d '{
    "model": "gemini-4-hydrogen-medium",
    "messages": [{ "role": "user", "content": "Hello!" }],
    "stream": false
  }'
```

### Image Generation & Editing (`curl`)
```bash
# Generate
curl -X POST http://localhost:5040/v1/images/generations \
  -H "Authorization: Bearer your-proxy-key" \
  -H "Content-Type: application/json" \
  -d '{ "prompt": "Fluffy cat by a sunny window", "size": "1:1", "response_format": "url" }'

# Edit (Image-to-Image)
curl -X POST http://localhost:5040/v1/images/generations \
  -H "Authorization: Bearer your-proxy-key" \
  -H "Content-Type: application/json" \
  -d '{ "prompt": "Move the same cat onto a green lawn", "source_image_url": "/_generated/<file>.jpg", "response_format": "url" }'
```

### VS Code Custom Endpoint (`settings.json`)
```json
{
  "name": "AntigravityGateway",
  "vendor": "customendpoint",
  "apiKey": "your-proxy-key",
  "apiType": "chat-completions",
  "models": [
    {
      "id": "gemini-4-hydrogen-medium",
      "name": "Gemini 4 Hydrogen (Medium)",
      "url": "http://localhost:5040/v1/chat/completions",
      "vision": true
    }
  ]
}
```

---

## Security

- **Sandboxed Execution**: Runs `agy` in an isolated `sandbox-cwd` with `--sandbox` and `--disable-slash-commands`; never passes `--dangerously-skip-permissions`.
- **Constant-Time Auth**: Validates client API keys (`?key=`, `x-goog-api-key`, `Bearer`) and internal `X-Worker-Secret` using `CryptographicOperations.FixedTimeEquals`.
- **No Shell Injection / Path Traversal**: Uses `ProcessStartInfo.ArgumentList`, UTF-8 `stdin` NDJSON framing, and strict path checks for generated images.
- **Clean Cancellation**: Client aborts propagate to `AgyWorkerAgent` and terminate the Linux `agy` process tree immediately.

---

## Development & Testing

```powershell
dotnet build AntigravityGateway.slnx
dotnet test AntigravityGateway.slnx --verbosity normal
```

### Project Structure

```text
AntigravityGateway/
├── AntigravityGateway.slnx
├── docker/
│   ├── Dockerfile.gateway             # .NET 10 AntigravityGateway image
│   ├── Dockerfile.worker              # .NET 10 + Linux agy CLI image
│   ├── docker-compose.yml             # Full stack: gateway + 3 isolated workers (acc1..3)
│   ├── .env.example                   # Environment template for one-command Docker deploy
│   └── appsettings.pool.example.json  # Host-mode pool config template
├── src/
│   ├── AntigravityGateway/
│   │   ├── Endpoints/                 # GeminiEndpoints, OpenAiEndpoints, SessionEndpoints, HealthEndpoints
│   │   ├── Middleware/                # ApiKeyAuthMiddleware
│   │   ├── Models/                    # AgyModels, GeminiModels, OpenAiModels, SessionModels
│   │   ├── Options/                   # AgyProxyOptions, AgyWorkerOptions
│   │   ├── Services/                  # AgyCliRunner (+IAgyCliRunner), HttpWorkerTransport (+IWorkerTransport),
│   │   │                              # LocalWorkerTransport, WorkerPoolManager, AgyErrorClassifier,
│   │   │                              # AgyQuotaParser, ConversationMatchStore, ConversationHistoryStore,
│   │   │                              # AgyStreamParser, PromptBuilder, SessionStore
│   │   ├── wwwroot/                   # /chat UI & scalar-ai-widget.js
│   │   └── Program.cs
│   └── AgyWorkerAgent/                # Minimal HTTP worker running inside each Docker container
└── tests/AntigravityGateway.Tests/           # 45 xUnit tests
```
