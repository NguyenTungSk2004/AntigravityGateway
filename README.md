<div align="center">

# ⚡ AntigravityGateway

**Production-ready OpenAI & Google Gemini HTTP/SSE Proxy with Multi-Account Docker Pool for Antigravity CLI (`agy`)**

[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4?style=flat-square&logo=dotnet)](https://dotnet.microsoft.com/)
[![ASP.NET Core](https://img.shields.io/badge/ASP.NET%20Core-Minimal%20API-512BD4?style=flat-square)](https://learn.microsoft.com/aspnet/core/)
[![Docker](https://img.shields.io/badge/Docker-Full%20Stack-2496ED?style=flat-square&logo=docker&logoColor=white)](#-60-second-quick-start-docker)
[![Scalar](https://img.shields.io/badge/Docs-Scalar%20OpenAPI-000000?style=flat-square)](https://scalar.com/)
[![Tests](https://img.shields.io/badge/Tests-45%20Passed-2ea44f?style=flat-square)](#development--testing)

Turn one or more **Antigravity CLI (`agy`)** accounts into a drop-in **OpenAI** & **Gemini** API — with one-command Docker deployment, auto-session delta turns, smart quota failover, real `%` quota monitoring, image generation/editing, and built-in **Scalar Docs + AI Chat UI**.

[Quick Start](#-60-second-quick-start-docker) · [Features](#-why-antigravitygateway) · [Architecture](#-architecture) · [Configuration](#-configuration) · [API Reference](#-api-reference) · [Examples](#-examples) · [FAQ](#-operations--faq)

</div>

---

## ⚡ 60-Second Quick Start (Docker)

> **Only prerequisite:** [Docker Desktop](https://www.docker.com/products/docker-desktop/) (or Docker Engine + Compose). No .NET SDK needed.

### 1. Clone & Configure

**Windows (PowerShell):**
```powershell
git clone https://github.com/NguyenTungSk2004/AntigravityGateway.git
cd AntigravityGateway
copy docker\.env.example docker\.env
```

**macOS / Linux:**
```bash
git clone https://github.com/NguyenTungSk2004/AntigravityGateway.git
cd AntigravityGateway
cp docker/.env.example docker/.env
```

*(Optional: open `docker/.env` and set a strong `WORKER_SECRET` or change `GATEWAY_PORT`.)*

### 2. Build & Start Everything

```bash
docker compose -f docker/docker-compose.yml up -d --build
```

Docker builds and starts the complete stack on an isolated internal network (`agy-net`):
- **`antigravity-gateway`** → `http://localhost:5045`
- **`agy-acc1`** → `127.0.0.1:5101`
- **`agy-acc2`** → `127.0.0.1:5102`
- **`agy-acc3`** → `127.0.0.1:5103`

> **Only 1 account?** Run the lightweight stack (`antigravity-gateway` + `agy-acc1` only):
> - **Windows:** double-click `docker/start-1acc.bat`
> - **CLI:** `docker compose -f docker/docker-compose.1acc.yml up -d --build`
> Then sign in once with `docker exec -it agy-acc1 agy login --no-browser`.

### 3. Sign In Each Account

```bash
docker exec -it agy-acc1 agy login --no-browser
docker exec -it agy-acc2 agy login --no-browser
docker exec -it agy-acc3 agy login --no-browser
```

Verify who is signed in:
```bash
docker exec -it agy-acc1 agy login --status
```

### 4. Ready to Use 🎉

| URL | Purpose |
| :--- | :--- |
| `http://localhost:5045/chat` | Built-in AI Chat & Image Gen/Edit UI |
| `http://localhost:5045/scalar/v1` | Interactive Scalar OpenAPI Docs |
| `http://localhost:5045/health` | Pool health, per-worker usage metrics & model cooldowns |
| `http://localhost:5045/v1/quota` | **Real account quota `%` & reset timestamps** (`agy usage --json`) |

---

## ✨ Why AntigravityGateway?

| Capability | Details |
| :--- | :--- |
| **Drop-in OpenAI & Gemini API** | `/v1/chat/completions`, `/v1/images/generations`, `:generateContent`, `:streamGenerateContent?alt=sse`, `:countTokens`, Vision (`image_url` / `inlineData`), and OpenAI Tool Calling (`tools` / `tool_choice`). |
| **Auto-Session (Delta Turns)** | Hashes stateless OpenAI/Gemini message prefixes into `agy --conversation <id>` via `ConversationMatchStore`. Sends **only new messages** on the same account and falls back to the full client prompt only on failover, history edits or a changed tool list. Send `store: false` for single-use requests: they always start a new conversation, which is deleted afterwards. |
| **Multi-Account Failover** | Sticky-priority routing (`acc1 → acc2 → acc3`) with pre-content buffering. On `429` quota, auth, or transport errors, seamlessly fails over to the next healthy worker before the first token. |
| **Per-Model Quota Cooldown** | Exhausting quota on one model only cools down `(worker, model)` — other models on the same account keep working. Parses real `Retry-After` / reset hints from error messages. |
| **Real Quota API (`GET /v1/quota`)** | Calls `agy usage --json` across all workers in parallel (60s TTL cache, `?refresh=true` to bypass) to return exact `remainingPercent`, `remainingFraction`, `window` (`5h`/`weekly`), and UTC `resetTime`. |
| **RFC 9110 & Standard Errors** | Returns `429` (`rate_limit_exceeded` / `RESOURCE_EXHAUSTED`) or `503` (`service_unavailable` / `UNAVAILABLE`) with `Retry-After`, `X-Request-Id`, `X-Conversation-Id`, `X-Worker-Id`, and cached token fields (`cached_tokens` / `cachedContentTokenCount`). |
| **Zero-Friction Mode Switch** | Run in full Docker pool mode (`UseWorkerPool: true`) or directly against host `agy` CLI (`UseWorkerPool: false`). |

---

## 🏗 Architecture

```mermaid
flowchart LR
    Client["Client / SDK / Narrix Studio / /chat"] -->|"HTTP / SSE (:5045)"| GW["antigravity-gateway"]
    subgraph Net["Docker Network: agy-net"]
        GW -->|"Internal HTTP + X-Worker-Secret"| W1["agy-acc1 (:8080)"]
        GW -->|"Failover / Sticky Pool"| W2["agy-acc2 (:8080)"]
        GW --> W3["agy-acc3 (:8080)"]
    end
    W1 -.->|"Bind mount"| V1["docker/worker-data/acc1"]
    W2 -.->|"Bind mount"| V2["docker/worker-data/acc2"]
    W3 -.->|"Bind mount"| V3["docker/worker-data/acc3"]
```

<details>
<summary><b>Alternative: Run Gateway on Host (Local CLI or Hybrid Mode)</b></summary>

1. Install [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and authenticate `agy` on your machine (`agy login`).
2. To use your host `agy` directly:
   ```powershell
   dotnet run --project src/AntigravityGateway
   ```
3. To run the gateway on host against Docker workers, copy `docker/appsettings.pool.example.json` to `src/AntigravityGateway/appsettings.Development.json` *(gitignored)* and run `dotnet run --project src/AntigravityGateway`.

</details>

---

## ⚙ Configuration

### Docker Environment (`docker/.env`)

| Variable | Default | Description |
| :--- | :--- | :--- |
| `WORKER_SECRET` | `change-me-local-secret` | Shared secret between `antigravity-gateway` and all workers |
| `GATEWAY_PORT` | `5045` | Host port exposed for `antigravity-gateway` (the container itself listens on `5040`) |
| `REQUEST_TIMEOUT_SECONDS` | `600` | Per-request timeout; exceeding it returns `504` |
| `DEFAULT_MODEL` | `gemini-4-hydrogen-medium` | Fallback model when request omits `model` |
| `QUOTA_COOLDOWN_SECONDS` | `120` | Fallback cooldown on `429` if no reset hint is present |
| `ERROR_COOLDOWN_SECONDS` | `30` | Cooldown on connection/transport failures |
| `MAX_FAILOVER_ATTEMPTS` | `3` | Maximum workers attempted per request |
| `ENABLE_AUTO_CONVERSATION_DELTA` | `true` | Enables auto-session delta turns for stateless OpenAI/Gemini APIs |
| `FALLBACK_ON_PINNED_WORKER_QUOTA` | `false` | Allows explicit `SessionEndpoints` to re-hydrate across workers |

### Proxy Settings (`src/AntigravityGateway/appsettings.json`)

| Option | Default | Description |
| :--- | :--- | :--- |
| `CliPath` | `"agy"` | CLI executable path for Local mode |
| `ApiKeys` | `[]` | Allowed client API keys (`[]` disables auth for localhost dev) |
| `UseWorkerPool` | `true` | Uses `Workers` when `true` and non-empty; forces host CLI when `false` |
| `AutoConversationMaxEntries` | `500` | Max LRU prefix entries retained in memory for auto-session matching |
| `MaxConcurrentRequests` | `4` | Max concurrent processes in Local mode |
| `RequestTimeoutSeconds` | `600` | Per-request timeout; exceeding it returns `504` |
| `UseLeanChatAgent` | `true` | Runs chat, vision and image-generation requests of every API on agents that have only the tools they need and no default system prompt, saving about 13K input tokens per model call |
| `EnableJsonSchemaResponseFormat` | `false` | Passes OpenAI `json_schema` and Gemini `responseSchema` to `agy --json-schema` instead of describing the schema in the prompt. Costs an extra model call and the default agent's 13K tokens per request |

> **Enabling API key auth in Docker:** Uncomment `- AgyProxy__ApiKeys__0=${GATEWAY_API_KEY}` in `docker/docker-compose.yml` and set `GATEWAY_API_KEY` in `docker/.env`.

---

## 📚 API Reference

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
| `POST` | `/v1/chat/completions` | Chat completions (`stream`, `tools`, `tool_choice`, Vision `image_url`) |
| `POST` | `/v1/images/generations` | Image generation & editing (`b64_json`, `url`, `images`, `source_image_url`) |

### Quota, Sessions & System
| Method | Endpoint | Description |
| :--- | :--- | :--- |
| `GET` | `/v1/quota[?refresh=true]` | Real remaining quota `%` and reset times from `agy usage --json` |
| `GET` | `/health` | Proxy mode, health, per-worker usage metrics & active model cooldowns |
| `POST/GET/DELETE` | `/api/sessions[/{sessionId}]` | Manage persistent sessions |
| `POST` | `/api/sessions/{sessionId}/chat` · `/api/chat` | Chat reusing `agy --conversation` |
| `GET/DELETE` | `/api/agy/conversations[/{id}]` | List or clean CLI conversations across workers |

### Error Codes & Headers
| Scenario | HTTP | OpenAI `error.code` | Gemini `error.status` | Headers |
| :--- | :--- | :--- | :--- | :--- |
| All workers out of quota (for model) | `429` | `rate_limit_exceeded` | `RESOURCE_EXHAUSTED` | `Retry-After`, `X-Request-Id` |
| All workers down / unreachable | `503` | `service_unavailable` | `UNAVAILABLE` | `Retry-After`, `X-Request-Id` |
| Upstream auth / unexpected error | `502` | `upstream_error` | `INTERNAL` | `X-Request-Id` |

---

## 💻 Examples

### OpenAI Chat (`curl`)
```bash
curl -X POST http://localhost:5045/v1/chat/completions \
  -H "Content-Type: application/json" \
  -d '{
    "model": "gemini-4-hydrogen-medium",
    "messages": [{ "role": "user", "content": "Hello!" }],
    "stream": false
  }'
```

### Real Quota Check (`curl`)
```bash
curl http://localhost:5045/v1/quota
# Force live refresh (bypass 60s cache)
curl "http://localhost:5045/v1/quota?refresh=true"
```

### Google GenAI SDK (`@google/genai`)
```ts
import { GoogleGenAI } from "@google/genai";

const ai = new GoogleGenAI({
  apiKey: "your-proxy-key",
  httpOptions: { baseUrl: "http://localhost:5045" },
});

const res = await ai.models.generateContent({
  model: "gemini-4-hydrogen-medium",
  contents: "Explain ASP.NET Core Minimal APIs in 2 sentences.",
});
console.log(res.text);
```

### Image Generation & Editing (`curl`)
```bash
# Generate
curl -X POST http://localhost:5045/v1/images/generations \
  -H "Content-Type: application/json" \
  -d '{ "prompt": "Fluffy cat by a sunny window", "size": "1:1", "response_format": "url" }'

# Edit (Image-to-Image)
curl -X POST http://localhost:5045/v1/images/generations \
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
      "url": "http://localhost:5045/v1/chat/completions",
      "vision": true
    }
  ]
}
```

---

## 🔧 Operations & FAQ

- **Can I delete the `docker/` folder after starting containers?**
  No — `docker/worker-data/` stores your persistent OAuth login sessions and `docker/gateway-data/` stores generated images & runtime state. Keep the `docker/` folder (you can safely remove `src/` and `tests/` once images are built if you always start with `--no-build`).
- **Port `5045` is already in use?**
  Set another `GATEWAY_PORT` in `docker/.env` (avoid `5040` on Windows, it is used by the CDPSvc service) and restart with `docker compose -f docker/docker-compose.yml up -d`.
- **How do I update after pulling new code?**
  ```bash
  git pull
  docker compose -f docker/docker-compose.yml up -d --build
  ```
  Your `acc1..3` logins are preserved automatically.
- **How do I view logs or stop the stack?**
  ```bash
  docker compose -f docker/docker-compose.yml logs -f antigravity-gateway
  docker compose -f docker/docker-compose.yml down
  ```

---

## 🛡 Security

- **Sandboxed Execution**: Runs `agy` in an isolated `sandbox-cwd` with `--sandbox` and `--disable-slash-commands`; never passes `--dangerously-skip-permissions`.
- **Constant-Time Auth**: Validates client API keys (`?key=`, `x-goog-api-key`, `Bearer`, `X-API-Key`) and internal `X-Worker-Secret` with `CryptographicOperations.FixedTimeEquals`.
- **No Shell Injection / Path Traversal**: Uses `ProcessStartInfo.ArgumentList`, UTF-8 `stdin` NDJSON framing, and strict path checks for generated images.
- **Clean Cancellation**: Client aborts propagate to `AgyWorkerAgent` and terminate the Linux `agy` process tree immediately.

---

## Development & Testing

```powershell
dotnet build AntigravityGateway.slnx
dotnet test AntigravityGateway.slnx -c Release
```

### Project Structure

```text
AntigravityGateway/
├── AntigravityGateway.slnx
├── docker/
│   ├── Dockerfile.gateway             # Multi-stage .NET 10 AntigravityGateway image
│   ├── Dockerfile.worker              # Multi-stage .NET 10 + Linux agy CLI image
│   ├── docker-compose.yml             # Full stack: gateway + 3 isolated workers (acc1..3)
│   ├── docker-compose.1acc.yml        # Lightweight stack: gateway + 1 worker (acc1)
│   ├── start-1acc.bat                 # Windows double-click launcher for 1-account stack
│   ├── .env.example                   # Environment template for one-command deploy
│   └── appsettings.pool.example.json  # Host-mode pool config template
├── src/
│   ├── AntigravityGateway/
│   │   ├── Endpoints/                 # Gemini, OpenAI, Sessions, Health & /v1/quota
│   │   ├── Middleware/                # ApiKeyAuthMiddleware
│   │   ├── Models/                    # Agy, Gemini, OpenAI, Session DTOs
│   │   ├── Options/                   # AgyProxyOptions, AgyWorkerOptions
│   │   ├── Services/                  # AgyCliRunner, Http/LocalWorkerTransport, WorkerPoolManager,
│   │   │                              # AgyErrorClassifier, AgyQuotaParser, ConversationMatchStore,
│   │   │                              # ConversationHistoryStore, AgyStreamParser, PromptBuilder, SessionStore
│   │   ├── wwwroot/                   # /chat UI & scalar-ai-widget.js
│   │   └── Program.cs
│   └── AgyWorkerAgent/                # Minimal HTTP worker running inside each Docker container
└── tests/AntigravityGateway.Tests/    # 45 xUnit tests
```
