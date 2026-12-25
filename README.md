# DocuMind AI

[![CI - Build and test](https://github.com/BilalJessar/documind-ai/actions/workflows/ci-build-test.yml/badge.svg?branch=main)](https://github.com/BilalJessar/documind-ai/actions/workflows/ci-build-test.yml)

A .NET 8 backend for asking questions about contracts and company policies. It reads PDF, DOCX and TXT files, retrieves relevant passages from PostgreSQL and provides cited answers through JSON or server-sent events.

Keep private planning documents under `master-prompt-doc/`. The root ignore rule excludes this directory from normal Git adds.

## Project layout

| Project | Responsibility |
| --- | --- |
| Domain | Document lifecycle, chunks, chat records and result types. No external dependencies. |
| Application | Ingestion and chat contracts and a bounded queue for 100 document IDs. |
| Infrastructure | File readers, worker, pgvector retrieval, Semantic Kernel chat and embeddings. |
| API | ASP.NET Core chat routes and EF Core startup project. Document management is scheduled for Stage 4. |
| UnitTests and IntegrationTests | xUnit tests and isolated PostgreSQL containers. |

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

The integration suite starts a disposable database and uses deterministic test vectors. It does not require a GPU, an API key or a running Compose service. [ChatApiTests](tests/DocuMind.IntegrationTests/ChatApiTests.cs) uses a loopback server to exercise the actual connectors, worker, database and HTTP routes with simulated model responses. These tests check wiring and citation handling. Evaluate answer quality separately with the intended model.

## Start the development database

Compose currently runs PostgreSQL 16 with pgvector. It listens on the loopback interface on port 55432 by default. The first command creates an ignored local password file only if needed. Keep the password with the database volume.

```powershell
if (!(Test-Path .env)) {
    Set-Content -LiteralPath .env -Encoding ascii -Value ("DOCUMIND_DB_PASSWORD=" + [Guid]::NewGuid().ToString("N"))
}
$password = (Get-Content .env | Where-Object { $_ -like 'DOCUMIND_DB_PASSWORD=*' }).Split('=', 2)[1]
$env:ConnectionStrings__DefaultConnection = "Host=127.0.0.1;Port=55432;Database=documind;Username=documind_user;Password=$password"
docker compose up -d --wait postgres
dotnet ef database update --project src/DocuMind.Infrastructure --startup-project src/DocuMind.API
```

Use `docker compose stop postgres` to stop the service while retaining its data.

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
dotnet run --project src/DocuMind.API --urls http://127.0.0.1:5080
```

From a second terminal, send a question. Include an optional `documentId` UUID to restrict retrieval to a single document. Without it the search covers all completed documents. Use this development service on a trusted local machine. There is no user isolation yet.

```powershell
$body = @{ question = "When is payment due?" } | ConvertTo-Json
Invoke-RestMethod -Method Post -Uri http://127.0.0.1:5080/api/chat/ask -Body $body -ContentType application/json
$body | curl.exe -N -H "Content-Type: application/json" --data-binary "@-" http://127.0.0.1:5080/api/chat/stream
```

An empty database returns a no-evidence answer with an empty citation list. The upload endpoint comes in Stage 4. To exercise ingestion and chat with sample data before that, run `dotnet test --filter FullyQualifiedName~ChatApiTests`. The test data stays in its disposable database.

| POST route | Result |
| --- | --- |
| `/api/chat/ask` | JSON answer and cited chunks with document ID, filename, page, snippet and similarity. |
| `/api/chat/stream` | SSE `token` events with JSON text deltas and a final `[CITATIONS]` event containing a JSON array. |
| `/api/chat/diagram` | When enabled, downloads an SVG of the cited process steps. Returns 404 when disabled and 422 when no evidence is found. |

The default cosine distance threshold is strictly below 0.45. Search returns up to five matches and breaks distance ties using lexical relevance. The model identifies sources by number. The application resolves those numbers to stored metadata and omits lines with unknown source numbers. Review the excerpts to verify the meaning of each claim.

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
