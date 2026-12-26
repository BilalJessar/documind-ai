# DocuMind AI

[![CI - Build and test](https://github.com/BilalJessar/documind-ai/actions/workflows/ci-build-test.yml/badge.svg?branch=main)](https://github.com/BilalJessar/documind-ai/actions/workflows/ci-build-test.yml)

A .NET 8 backend for asking questions about contracts and company policies. It reads PDF, DOCX and TXT files, retrieves relevant passages from PostgreSQL and provides cited answers through JSON or server-sent events.

Keep private planning documents under `master-prompt-doc/`. The root ignore rule excludes this directory from normal Git adds.

## Run the complete stack with Docker

Start Docker Desktop in Linux container mode. If the host API is running, stop it with Ctrl+C first so port 5080 is free. From the repository root on Windows, run the following command with Python 3.9 or newer.

```powershell
py scripts/local.py docker
```

The helper creates a random database password in the ignored `.env` file on first use and waits for the API to become healthy. Docker builds .NET 8 and CPU-only Ollama inside Linux containers. PostgreSQL with pgvector and Redis run alongside them. The API applies pending EF Core migrations before serving requests.

If `DOCUMIND_DB_PASSWORD` is already set in the environment or in `.env`, you can also use Compose directly.

```powershell
docker compose up -d --build --wait
```

The first run needs internet access for images, dependencies and about 1.1 GB of models. Follow progress in a second terminal with `docker compose logs -f models`. The one-time `models` service downloads only missing models and should exit with code 0. Run `docker compose ps -a` to see the four running services and the completed setup task. If setup fails, inspect `docker compose logs --tail 50 models ollama api`, fix the reported problem and repeat the startup command.

Open [health](http://127.0.0.1:5080/health) and [Swagger UI](http://127.0.0.1:5080/swagger). The API checks the document table, Redis and the required model names in Ollama. The PDF test below also exercises inference.

### Local chat latency

At startup, the setup task loads both the embedding and chat models into memory. This adds startup time and avoids repeatedly switching models between search and answer generation. Check `docker compose exec ollama ollama ps` to see the loaded models. The default pair used about 1.5 GB of model memory in local CPU testing. The rest of the stack needs additional memory.

The default idle timeout is 30 minutes. Set `DOCUMIND_KEEP_ALIVE` in `.env` to change it. On a memory-constrained machine, set `DOCUMIND_LOADED_MODELS=1` to trade slower questions for lower memory use. Restart with `py scripts/local.py docker` after changing these settings. The Windows launcher also sets these defaults when it starts its own Ollama server. An already running host Ollama server keeps its own settings.

The first request after eviction can take longer. `/api/chat/ask` waits for the full answer. Use `/api/chat/stream` with an SSE client to display text progressively. Long prompts and answers still take time on a CPU.

### Storage and shutdown

| Data | Location |
| --- | --- |
| PostgreSQL, document metadata and embeddings | Compose volume `pgdata`, shared with host development |
| Original files | Host folder `src/DocuMind.API/.local/uploads`, shared with host development |
| Docker Ollama models | Compose volume `ollama-data`, separate from the Windows Ollama cache |
| Redis answers | Temporary in-memory cache |

Run `docker compose down` to stop and remove containers while retaining data. Keep the password, PostgreSQL volume and uploads together. Adding `-v` deletes the database and model volumes. Wait for uploads to finish before stopping the API because pending jobs use an in-memory queue.

Ports bind to loopback. Override `DOCUMIND_API_PORT` (5080), `DOCUMIND_DB_PORT` (55432), `DOCUMIND_REDIS_PORT` (56379), `DOCUMIND_UPLOADS_DIR` or `DOCUMIND_CHAT_MODEL` in `.env` if needed. The Ollama container is accessible only on the Compose network. When using a separate Compose project, give it a separate uploads folder and available ports.

## Run the API and Ollama directly on Windows

Use .NET 8 SDK, Docker Desktop with Linux containers, Python 3.9 or newer and [Ollama](https://ollama.com/download/windows). The Python helper uses only the standard library and the Windows curl executable. Run from the repository root with Docker Desktop open.

```powershell
py scripts/local.py
```

The launcher starts PostgreSQL and Redis, builds the API, applies migrations and starts Ollama when needed. It uses an existing portable installation under `.local/ollama` if present. It pulls missing models on first use. The default local demo uses `nomic-embed-text` and `llama3.2:1b-instruct-q4_K_M` to limit memory use. Override the chat model with `DOCUMIND_CHAT_MODEL`.

Press Ctrl+C to stop the host API. Use `docker compose stop` to stop its local database and cache.

## Test either setup

Once the API is listening, run this command in another terminal for a live model check.

```powershell
py scripts/local.py test
```

It uploads [a fictional two-page PDF](samples/payment-policy.pdf), waits for processing, checks for 45 days and a page 2 citation, then deletes only its own upload. If that file already exists, the test reuses it and leaves it in place.

### Test your own file in Swagger

1. Open `POST /api/documents`, select **Try it out**, choose a PDF, DOCX or TXT file and select **Execute**. Copy the returned `id`.
2. Use `GET /api/documents/{id}` to check processing. Wait for `Completed` or read the error if it fails.
3. Open `POST /api/chat/ask`. Enter your question and replace the example UUID with the returned ID.

```json
{
  "documentId": "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
  "question": "Within how many days is payment due after receiving the invoice?"
}
```

Try a general question such as `What is the capital of Japan?` with the same document ID. Check `answerSource` to see which information the model used.

Use this API only on a trusted local machine. There is no user authentication or document isolation. Uploaded files and extracted text stay on disk until deleted. Redis caches cited JSON answers for 15 minutes. Changes to the completed document set invalidate the relevant cache keys. Obsolete entries expire within that window. General answers and streaming responses bypass cache writes.

| Request | Behavior |
| --- | --- |
| `POST /api/documents` | Multipart field `file`, up to 25 MiB. Returns 202 and a status URL, 400 for invalid files, 409 for duplicate content, or 413 for oversized files. |
| `GET /api/documents?page=1&pageSize=20` | Newest first, up to 100 items per page. |
| `GET /api/documents/{id}` | Status, chunk count, file metadata and diagnostics. |
| `DELETE /api/documents/{id}` | Removes the upload and its chunks. Returns 204, or 404 for an unknown ID. |
| `GET /health` | Checks the document table, Redis ping and required local models. Returns 503 on dependency failure or a missing model. |

The three chat routes share a limit of 20 requests per IP per minute. HTTP 429 includes a `Retry-After` header. Use the `X-Correlation-ID` response header to find the corresponding request log. Swagger is available in Development.

## Project layout

| Project | Responsibility |
| --- | --- |
| Domain | Document lifecycle, chunks, chat records and result types. No external dependencies. |
| Application | Ingestion and chat contracts and a bounded queue for 100 document IDs. |
| Infrastructure | File readers, worker, pgvector retrieval, Semantic Kernel chat and embeddings. |
| API | ASP.NET Core documents, chat, Swagger, request limits and dependency checks. |
| UnitTests and IntegrationTests | xUnit tests with isolated PostgreSQL and Redis containers. |

## Build and test

The [CI workflow](.github/workflows/ci-build-test.yml) runs on pushes to `main`, `develop` and `public`, on pull requests targeting `main` or `public`, and on manual dispatch. Open the run's **test-results** artifact to download the TRX reports. Reports are retained for 14 days.

Use .NET 8 SDK and Docker with Linux containers. On Windows, if the SDK is installed under your profile, enable it for the current PowerShell session with the following commands.

```powershell
$env:DOTNET_ROOT = "$HOME\.dotnet"
$env:Path = "$env:DOTNET_ROOT;$env:Path"
```

Run from the solution root.

```powershell
dotnet tool restore
dotnet restore
dotnet build -c Release --no-restore
dotnet test -c Release --no-build
```

The integration suite starts disposable PostgreSQL and Redis containers and a [local model server](tests/DocuMind.IntegrationTests/TestModelServer.cs) with deterministic replies. It exercises the real API, background worker, Semantic Kernel connectors and database without a GPU, API key or running Compose stack.

| Suite | Coverage |
| --- | --- |
| [UploadTests](tests/DocuMind.UnitTests/UploadTests.cs) | Filename and size boundaries, Unicode, invalid bytes, PDF markers and DOCX package contents |
| [ChatApiTests](tests/DocuMind.IntegrationTests/ChatApiTests.cs) | PDF ingestion, model readiness, summaries, general AI fallback, citations, deletion and rate limits |
| [DocumentPipelineTests](tests/DocuMind.IntegrationTests/DocumentPipelineTests.cs) | DOCX and TXT retrieval, concurrent duplicates, worker recovery, document scope, Redis expiry and streaming |

Two tests check performance without depending on CPU speed. A second API host must serve a cached answer without making any new embedding or chat requests. For streaming, the model pauses after its first response fragment until the client receives a token. Run `py scripts/local.py test` against a running stack to check a real model separately.

## Start the development database

For manual startup without the helper, Compose runs PostgreSQL 16 with pgvector on loopback port 55432 and Redis on 56379. The first command creates an ignored local password file only if needed. Keep the password with the database volume.

```powershell
if (!(Test-Path .env)) {
    Set-Content -LiteralPath .env -Encoding ascii -Value ("DOCUMIND_DB_PASSWORD=" + [Guid]::NewGuid().ToString("N"))
}
$password = (Get-Content .env | Where-Object { $_ -like 'DOCUMIND_DB_PASSWORD=*' }).Split('=', 2)[1]
$env:ConnectionStrings__DefaultConnection = "Host=127.0.0.1;Port=55432;Database=documind;Username=documind_user;Password=$password"
docker compose up -d --wait postgres redis
dotnet ef database update --project src/DocuMind.Infrastructure --startup-project src/DocuMind.API
```

Use `docker compose stop` to stop both services while retaining PostgreSQL data.

## Ingestion behavior

1. The producer stores a file under `DocumentStorage.PathFor(document.Id)`, saves a pending document and enqueues its ID. The integration tests demonstrate this flow.
2. The worker reads PDF text by physical page. DOCX uses explicit page breaks and TXT uses form feeds. Automatic Word pagination depends on rendering. Scanned images require a separate OCR step.
3. The chunker prefers paragraph and sentence boundaries, using the local cl100k_base tokenizer. It targets up to 500 tokens per chunk with up to 100 tokens of overlap within a page. The embedding model may count tokens differently.
4. The worker requests up to ten 768-dimensional embeddings per batch. EF Core commits the chunks and completed status together. Failure clears staged data and records a diagnostic.

The queue is in memory. A process restart can leave queued or in-flight documents pending or processing. The API registers the worker with `SemanticKernelEmbeddings`. The storage directory defaults to `.local/uploads` under the API project and can be changed with `StorageRoot`.

## Run local chat

Start the development database above. With Ollama running on the host, use the same PowerShell session so the connection string is available.

```powershell
ollama pull nomic-embed-text
ollama pull llama3.2
$env:ASPNETCORE_ENVIRONMENT = "Development"
dotnet run --project src/DocuMind.API --urls http://127.0.0.1:5080
```

From a second terminal, send a question. Include an optional `documentId` UUID to restrict retrieval to a single document. Without it the search covers all completed documents. Use this development service on a trusted local machine. There is no user isolation yet.

```powershell
$body = @{ question = "When is payment due?" } | ConvertTo-Json
Invoke-RestMethod -Method Post -Uri http://127.0.0.1:5080/api/chat/ask -Body $body -ContentType application/json
$body | curl.exe -N -H "Content-Type: application/json" --data-binary "@-" http://127.0.0.1:5080/api/chat/stream
```

Ask in your own words. The API searches completed documents first. It returns `answerSource` with each JSON answer and each streaming token.

| Source | How to interpret the answer |
| --- | --- |
| `document` | The answer includes references to retrieved excerpts. Check the cited pages for accuracy. |
| `general_ai` | The answer begins with **General AI (not from your uploaded documents)** and has an empty citation list. The model may ask for details if it cannot verify a file-specific fact. |

If there are no completed files in scope, no matching excerpts or no valid cited answer, the API asks the configured chat model in a fresh conversation. Only your question and general instructions go into this second request. A general response can also mean retrieval missed a passage. It does not establish that a fact is absent from the file.

To test both sources using the simulated server, run `dotnet test tests/DocuMind.IntegrationTests --filter FullyQualifiedName~ChatApiTests`.

| POST route | Result |
| --- | --- |
| `/api/chat/ask` | JSON fields `answer`, `answerSource` and `citations`. Each citation includes document ID, filename, page, snippet and similarity. |
| `/api/chat/stream` | SSE `token` events with `text` and `answerSource`, then a final `[CITATIONS]` event containing a JSON array. |
| `/api/chat/diagram` | When enabled, downloads an SVG of the cited process steps. Returns 404 when disabled and 422 when no evidence is found. |

For a brief overview, select one completed document with `documentId`. When ordinary retrieval finds no matches, the API compares the question's meaning to summary, general conversation and detail concepts. If it identifies a summary request and only one file is in scope, it samples up to five excerpts across the file. This can miss details. Ask a specific follow-up for individual clauses or facts.

Factual questions use a cosine distance threshold strictly below 0.45 by default. Search returns up to five matches and breaks distance ties using lexical relevance. The model identifies sources by number. The application resolves those numbers to stored metadata and omits lines with unknown source numbers. Review the excerpts to verify the meaning of each claim.

## AI settings and data sharing

Defaults are in [appsettings.json](src/DocuMind.API/appsettings.json). Override settings with environment variables before starting the API.

| Variable | Purpose |
| --- | --- |
| `AIProvider__OllamaEndpoint` | Local Ollama base URL, default `http://localhost:11434`. The connector uses the [OpenAI-compatible endpoints](https://docs.ollama.com/openai). |
| `AIProvider__EmbeddingModel`, `AIProvider__ChatModel` | Local models. Keep embeddings at 768 dimensions. Re-index stored documents when changing embedding models. |
| `AIProvider__TopK`, `AIProvider__MaxDistance` | Result limit from 1 through 5 and maximum cosine distance. |
| `AIProvider__Mode` | `Ollama` by default. Opt in to `GeminiFreeTier` or `OpenAICompatible` to send questions and retrieved text to an external chat provider. Embeddings still use Ollama. |
| `AIProvider__CloudEndpoint` | Defaults to the [Gemini OpenAI-compatible endpoint](https://ai.google.dev/gemini-api/docs/openai). Set the provider's HTTPS base URL for other providers. |
| `AIProvider__CloudChatModel`, `AIProvider__ApiKey` | Both required for external chat. Choose a model covered by your provider's free quota. Keep the key outside source control. There is no automatic failover or spending limit. |
| `AIProvider__EnableDiagrams` | Defaults to false. Setting it to true allows explicit diagram requests to send generated step labels to [Kroki](https://kroki.io/) for SVG rendering. Labels may contain confidential text. |
