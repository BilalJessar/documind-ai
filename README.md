# DocuMind AI

[![CI - Build and test](https://github.com/BilalJessar/documind-ai/actions/workflows/ci-build-test.yml/badge.svg?branch=main)](https://github.com/BilalJessar/documind-ai/actions/workflows/ci-build-test.yml)

Ask questions about PDFs, Word documents and text files. DocuMind searches the files in your workspace, streams an answer and lets you expand each citation to check the original passage. When it switches to general AI, the answer carries a separate label.

[Open the live workspace](https://documind-ai.152-70-6-241.sslip.io/app/) · [Developer dashboard](https://documind-ai.152-70-6-241.sslip.io/developer) · [Swagger UI](https://documind-ai.152-70-6-241.sslip.io/swagger/index.html) · [API index](https://documind-ai.152-70-6-241.sslip.io/api/v1) · [Health](https://documind-ai.152-70-6-241.sslip.io/health)

![Chat about the sample payment policy with the passage on page 2 expanded below the answer](assets/screenshots/chat.png)

[Architecture](#architecture) · [Local setup](#run-the-complete-stack-with-docker) · [API access](#developer-access) · [Evaluation results](#rag-evaluation) · [Tests](#build-and-test) · [Deployment](deploy/README.md)

## Try the live demo

Use the [fictional payment policy](samples/payment-policy.pdf) for this walkthrough. Keep private files off the public demo.

1. [Create a workspace](https://documind-ai.152-70-6-241.sslip.io/developer/index.html#signup), choose **Generate owner key** and save the key. It appears once. Use this key to manage access in the dashboard.
2. In the dashboard, name an application key and choose **Create key**. Save it immediately. Use this second key to sign in to the [workspace](https://documind-ai.152-70-6-241.sslip.io/app/) or [Swagger UI](https://documind-ai.152-70-6-241.sslip.io/swagger/index.html).
3. Upload the sample PDF under **Documents**. Once its status is **Completed**, choose **Chat** on that row and ask “Within how many days is payment due after receiving the invoice?”
4. Expand the citation. The policy says **45 days** on **page 2**. Compare the generated answer with that passage. A `general_ai` answer has no document citations.

The demo runs on a CPU. The first reply may take longer while the model loads. On a shared device, sign out of both the workspace and the dashboard.

<details>
<summary>Workspace sign-in, document list and mobile chat</summary>

![Application key sign-in screen](assets/screenshots/login.png)

![Document list with processing status and chat actions for sample files](assets/screenshots/documents.png)

<img src="assets/screenshots/mobile.png" width="320" alt="Mobile chat showing the payment deadline and the supporting passage">

</details>

<details>
<summary>Developer dashboard and Swagger UI</summary>

![Owner dashboard showing workspace usage and application key management](assets/screenshots/dashboard.png)

![Swagger UI for document and chat requests](assets/screenshots/swagger.png)

</details>

## Architecture

The React and TypeScript workspace, developer dashboard and Swagger UI share one origin. Docker builds the Vite bundle into the ASP.NET Core 8 image. On Oracle, Nginx terminates HTTPS. Local Docker serves the app directly on port 5080.

```mermaid
flowchart TD
    browser["React workspace · Dashboard · Swagger"] -->|Session cookie| api
    client["Server application"] -->|Bearer key| api
    api["ASP.NET Core 8 · Workspace and quota checks"]
    api -->|Upload| ingest["Ingestion worker"]
    api -->|Ask or stream| chat["Retrieval and citation parsing"]
    api -->|Cited JSON answers| cache[("Redis")]
    ingest -->|Read original| files[("Upload folder")]
    ingest -->|Pages and vectors| db[("PostgreSQL + pgvector")]
    chat -->|Search passages| db
    ingest -->|Embed| ai["Ollama · CPU"]
    chat -->|Embed and generate| ai
```

- **Upload.** The API saves the original file and records its status in PostgreSQL. A worker reads pages, splits them into chunks and embeds them with `nomic-embed-text`. A single API instance recovers unfinished jobs on startup.
- **Ask.** Retrieval-augmented generation (RAG) passes up to five matching passages to the chat model. Semantic Kernel connects to Ollama, which runs `llama3.2:1b-instruct-q4_K_M` in the default Compose setup. The API resolves source numbers to stored passages and returns JSON or server-sent events (SSE). Streaming bypasses the answer cache.
- **Summarize.** A separate worker [summarizes the whole document](#whole-document-summaries) in batches and stores the result in PostgreSQL. A short preview can appear while it works.

See [ingestion and upload limits](#ingestion-behavior) and [model configuration and data sharing](#ai-settings-and-data-sharing).

## Project layout

| Directory | Responsibility |
| --- | --- |
| [frontend](frontend/) | React, TypeScript, Vite, React Router and TanStack Query. Tailwind CSS and shadcn/ui components. |
| [Domain](src/DocuMind.Domain/) | Document lifecycle, chunks, chat records and result types. |
| [Application](src/DocuMind.Application/) | Ingestion and chat contracts and a bounded queue for 100 document IDs. |
| [Infrastructure](src/DocuMind.Infrastructure/) | File readers, workers, pgvector retrieval, Semantic Kernel chat and embeddings. |
| [API](src/DocuMind.API/) | ASP.NET Core routes, sessions, quotas, static files, Swagger and health checks. |
| [tests](tests/) | xUnit tests, including integration tests with PostgreSQL and Redis containers. |
| [evaluation](evaluation/) | Synthetic policies, expected answers and recorded runs. |
| [deploy](deploy/) | Oracle deployment, Nginx routing, verification and recovery. |

## Run the complete stack with Docker

Use Docker Desktop in Linux container mode with Compose v2. Run the PowerShell examples from the repository root. Stop any other API on port 5080 first. Docker builds the frontend and API, so you can use the workspace without installing Node.js or .NET on the host.

### Browser workspace

For a fresh setup, the following commands create an ignored database password file and an operator credential in the current shell. Keep your existing database password if you already have a volume. If you use a managed operator token, load it into the shell before continuing.

```powershell
if (!(Test-Path -LiteralPath .env) -and !$env:DOCUMIND_DB_PASSWORD) {
    Set-Content -LiteralPath .env -Encoding ascii -Value ("DOCUMIND_DB_PASSWORD=" + [Guid]::NewGuid().ToString("N"))
}
if (!$env:DOCUMIND_ADMIN_TOKEN) {
    $bytes = New-Object byte[] 32
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    $rng.GetBytes($bytes)
    $rng.Dispose()
    $env:DOCUMIND_ADMIN_TOKEN = [BitConverter]::ToString($bytes).Replace("-", "")
}
$env:DOCUMIND_DEVELOPER_ACCESS = "true"
docker compose up -d --build --wait
docker compose ps -a
Invoke-RestMethod http://127.0.0.1:5080/health
```

Wait for [health](http://127.0.0.1:5080/health) to report `Healthy`. [Generate a local owner key](http://127.0.0.1:5080/developer/index.html#signup), create an application key in the dashboard and sign in to the [local workspace](http://127.0.0.1:5080/app/) or [local Swagger](http://127.0.0.1:5080/swagger/index.html) with the application key. Try the sample PDF from the [walkthrough](#try-the-live-demo) on this local server. Local and live credentials are separate.

Keep the shell open for Compose commands. If `/app/` returns 404 after recreating containers, check that developer access is still enabled and that the image includes the Vite build. Restore the environment settings above and repeat the Compose command.

### Anonymous API demo

For a shared local API and Swagger without sign-in, start in a fresh shell with `DOCUMIND_DEVELOPER_ACCESS` unset or false in both the shell and `.env`. This default mode has no dashboard or `/app/`. On Windows with Python 3.9 or newer, run the helper and then the [sample API check](#test-either-setup).

```powershell
py scripts/local.py docker
```

The helper sets up the database password on first use and waits for a healthy API. Both modes run PostgreSQL with pgvector, Redis, Ollama and the API. EF Core applies pending migrations at startup.

### First startup

The first run needs internet access for images, dependencies and about 1.1 GB of models. Follow progress in a second terminal with `docker compose logs -f models`. The one-time `models` service downloads only missing models and should exit with code 0. Run `docker compose ps -a` to see the four running services and the completed setup task. If setup fails, inspect `docker compose logs --tail 50 models ollama api`, fix the reported problem and repeat the startup command.

Open [health](http://127.0.0.1:5080/health) and [Swagger UI](http://127.0.0.1:5080/swagger). The API checks the document table, Redis and the required model names in Ollama. The PDF test below also exercises inference.

### Local chat latency

At startup, the setup task loads both the embedding and chat models into memory. This adds startup time and avoids repeatedly switching models between search and answer generation. Check `docker compose exec ollama ollama ps` to see the loaded models. The default pair used about 1.5 GB of model memory in local CPU testing. The rest of the stack needs additional memory.

The default idle timeout is 30 minutes. Set `DOCUMIND_KEEP_ALIVE` in `.env` to change it. On a memory-constrained machine, set `DOCUMIND_LOADED_MODELS=1` to trade slower questions for lower memory use. Run `docker compose up -d --wait` in the same shell after changing these settings. The Windows launcher also sets these defaults when it starts its own Ollama server. An already running host Ollama server keeps its own settings.

The first request after eviction can take longer. `/api/chat/ask` waits for the full answer. Use `/api/chat/stream` with an SSE client to display text progressively. Long prompts and answers still take time on a CPU.

### Storage and shutdown

| Data | Location |
| --- | --- |
| PostgreSQL, document metadata and embeddings | Compose volume `pgdata`, shared with host development |
| Original files | Host folder `src/DocuMind.API/.local/uploads`, shared with host development |
| Docker Ollama models | Compose volume `ollama-data`, separate from the Windows Ollama cache |
| Redis answers | Temporary in-memory cache |

Use `docker compose stop` to stop the stack and keep its data. Keep the password, PostgreSQL volume and uploads together. On restart the API resumes unfinished documents if the database and original uploads are still available.

Ports bind to loopback. Override `DOCUMIND_API_PORT` (5080), `DOCUMIND_DB_PORT` (55432), `DOCUMIND_REDIS_PORT` (56379), `DOCUMIND_UPLOADS_DIR` or `DOCUMIND_CHAT_MODEL` in `.env` if needed. The Ollama container is accessible only on the Compose network. When using a separate Compose project, give it a separate uploads folder and available ports.

## Document workspace

With [developer access](#developer-access) enabled, open [the local workspace](http://127.0.0.1:5080/app/) and sign in with an application key. Docker builds the React client into the API image. The anonymous demo does not serve the workspace.

- **Documents** accepts one PDF, DOCX or TXT file at a time. The page checks for updates every 12 seconds while files on the current page are pending or processing. Use **Reprocess** to retry failed files. Deleting a file also removes its summary.
- **Chat** searches completed files. Choose **Chat** on a document row to ask about just that file. Expand a citation for its original text. Each question is independent, and leaving the conversation clears the on-screen transcript.
- **Manage keys** opens the owner dashboard. Sign in there with the owner token.

For frontend development, run the API on `127.0.0.1:5080` with developer access enabled. Use Node 22.12 or newer in `frontend/`. Run `npm ci` and `npm run dev`, then open `/app/` on the printed Vite URL. Vite proxies the API, dashboard and Swagger on that origin. Run `npm run lint`, `npm test` and `npm run build` before submitting changes. Check the production bundle and CSP through the Docker API.

## Developer access

This opt-in local setup uses a separate workspace per developer. Back up your database and uploads before upgrading. The migration keeps earlier documents in the anonymous workspace. Switching modes hides the other workspaces and preserves their data. An older API binary cannot enforce workspace boundaries. Restore a matching backup if you roll back.

For Docker, follow the [browser workspace setup](#browser-workspace). For a host process use `DeveloperAccess__Enabled`, `DeveloperAccess__AdminToken` and `DeveloperAccess__DailyLimit`. Check the mode when recreating containers from a new shell. Without the opt-in setting, the local anonymous demo starts. Keep the service bound to loopback. This setup does not include public hosting, TLS termination or self-service account recovery.

### Create a workspace and issue a key

Open [Create a workspace](http://127.0.0.1:5080/developer/index.html#signup) with developer access enabled. Enter a workspace name, select **Generate owner key** and save the key in a password manager. Confirm that you saved it, open the dashboard and create a separate API key for each app. Only the initial response contains the owner key. A workspace name is a label. Reusing it creates a different empty workspace and does not restore access to an existing account.

The operator can still provision workspaces privately with PowerShell.

```powershell
$base = "http://127.0.0.1:5080"
$operatorHeaders = @{ Authorization = "Bearer $env:DOCUMIND_ADMIN_TOKEN" }
$workspace = Invoke-RestMethod -Method Post -Uri "$base/api/v1/developers" -Headers $operatorHeaders -ContentType "application/json" -Body '{"name":"Example team"}'
$workspace.ownerToken | Set-Clipboard
```

Save this one-time owner token privately. Open the [developer dashboard](http://127.0.0.1:5080/developer), paste the token, name a key and choose **Create key**. Save the application key immediately. Copying a credential places it on the system clipboard.

Browser clients exchange a bearer credential for a session and send the cookie with the `X-DocuMind-Session` header on subsequent API requests. The workspace and Swagger share an application session. The dashboard uses a separate owner session. Each uses an HttpOnly, SameSite=Strict cookie with a random session ID and a renewable 365-day lifetime. Production requires HTTPS. Signing out ends that session across tabs in the same browser. Sign out of both roles on shared devices. Clearing cookies, using a new browser, a long period of inactivity, owner token rotation or key revocation can require signing in again. New keys are still displayed only once.

| Bearer credential | Access |
| --- | --- |
| Operator token | `POST /api/v1/developers` provisions one workspace per request. |
| Owner token (`dm_owner_`) | `GET /api/v1/usage`, `GET /api/v1/keys`, `POST /api/v1/keys` with a JSON name, and `DELETE /api/v1/keys/{id}` to revoke a key. |
| Application key (`dm_key_`) | Documents and chat on both `/api/v1` and the original `/api` routes. All keys for a workspace can read and delete its documents. |

### Call the API from a server

Supply the application key in the server's `DOCUMIND_KEY` environment variable. Keep credentials out of client-side code and source control. In Swagger, paste the key in **Open Swagger UI**. In development with developer access enabled, use `/swagger/full/index.html` for the full schema and manual Bearer authorization. For PowerShell, run the following after setting the variable.

```powershell
$base = "http://127.0.0.1:5080"
$headers = @{ Authorization = "Bearer $env:DOCUMIND_KEY" }
Invoke-RestMethod -Uri "$base/api/v1/documents" -Headers $headers
$body = @{ question = "What is retrieval augmented generation?" } | ConvertTo-Json
Invoke-RestMethod -Method Post -Uri "$base/api/v1/chat/ask" -Headers $headers -Body $body -ContentType "application/json"
```

For a document-specific answer, follow the [Swagger upload flow](#test-your-own-file-in-swagger) using the same key and include the completed document's ID. Missing or revoked credentials return 401. A credential with the wrong role returns 403. Other workspaces' document IDs return 404 on reads and deletes. An unsupported chat question can still receive a labeled general AI answer.

The daily quota counts admitted document and chat requests across all keys and versions, including status polls, cached answers, streams and requests that later fail validation. Management requests are excluded. It resets at midnight UTC. Check `GET /api/v1/usage` with the owner token or refresh the dashboard. Revoke old keys after rotating your applications.

## Test either setup

Once the API is listening in anonymous demo mode, run this command in another terminal for a live model check.

```powershell
py scripts/local.py test
```

It uploads [a fictional two-page PDF](samples/payment-policy.pdf), waits for processing, checks for 45 days and a page 2 citation, then deletes only its own upload. If that file already exists, the test reuses it and leaves it in place.

### Test your own file in Swagger

Open [local Swagger UI](http://127.0.0.1:5080/swagger/index.html). With developer access enabled, sign in with your application key. The examples use `/api/v1`. The original `/api` routes remain available for existing clients.

1. Open `POST /api/v1/documents`, select **Try it out**, choose a PDF, DOCX or TXT file and select **Execute**. Copy the returned `id`.
2. Use `GET /api/v1/documents/{id}` to check processing. Wait for `Completed` or read the error if it fails.
3. Open `POST /api/v1/chat/ask`. Enter your question and replace the example UUID with the returned ID.

```json
{
  "documentId": "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
  "question": "Within how many days is payment due after receiving the invoice?"
}
```

Try a general question such as `What is the capital of Japan?` with the same document ID. Check `answerSource` to see which information the model used.

Keep the demo on a trusted local machine. Uploaded files and extracted text stay on disk until deleted. Redis caches cited JSON answers for 15 minutes. Changes to the completed document set invalidate the relevant cache keys. Obsolete entries expire within that window. General answers and streaming responses bypass cache writes.

| Request | Behavior |
| --- | --- |
| `POST /api/v1/documents` | Multipart field `file`, up to 25 MiB. Returns 202 and a status URL, 400 for invalid files, 409 for duplicate content or workspace capacity, or 413 for oversized files. |
| `GET /api/v1/documents?page=1&pageSize=20` | Newest first, up to 100 items per page. |
| `GET /api/v1/documents/{id}` | Status, chunk count, file metadata and diagnostics. |
| `POST /api/v1/documents/{id}/reprocess` | Retry a failed document in the same workspace. No request body. Returns 202 with the status URL, 404 if inaccessible or 409 if the state or source prevents retry. |
| `DELETE /api/v1/documents/{id}` | Removes the upload and its chunks. Returns 204, or 404 for an unknown ID. |
| `GET /health` | Checks the document table, Redis ping and required local models. Returns 503 on dependency failure or a missing model. |

The three chat routes share a limit of 20 requests per minute, per IP in the demo and per workspace in developer mode. HTTP 429 includes a `Retry-After` header. Use the `X-Correlation-ID` response header to find the corresponding request log. Swagger is available in Development.

## Ingestion behavior

1. The producer stores a file under `DocumentStorage.PathFor(document.Id)`, saves a pending document and enqueues its ID. The integration tests demonstrate this flow.
2. The worker reads PDF text by physical page. In Docker, pages without extractable text fall back to local Poppler and Tesseract OCR. Mixed PDFs retain their page numbers. DOCX uses explicit page breaks and TXT uses form feeds. Automatic Word pagination depends on rendering.
3. The chunker prefers paragraph and sentence boundaries, using the local cl100k_base tokenizer. It targets up to 500 tokens per chunk with up to 100 tokens of overlap within a page. The embedding model may count tokens differently.
4. The worker requests up to ten 768-dimensional embeddings per batch. The embedding client retries transient requests up to twice with backoff. Each request has a two-minute network timeout. EF Core commits the chunks and completed status together. Failure clears staged data and records a diagnostic.

### Workspace upload limits

The API applies the following defaults independently to each workspace, including the anonymous local workspace. All application keys in one workspace share capacity. To override a value, set it in the API process environment or the API service's Compose environment and restart the API.

| API setting | Default | Meaning |
| --- | ---: | --- |
| `WorkspaceLimits__MaxDocuments` | 200 | Maximum number of retained uploads |
| `WorkspaceLimits__MaxStorageBytes` | 104857600 | Maximum combined size of the original files (100 MiB) |
| `WorkspaceLimits__MaxRecoveryRetries` | 3 | Additional attempts after interrupted ingestion. Zero disables automatic retries of interrupted work. |

Document and byte limits must be positive. All statuses count, including failed documents that can be reprocessed. Derived chunks, embeddings and summaries are excluded. A transaction lock serializes upload checks within the workspace. Files that exactly fill the available capacity are accepted. Lowering either limit preserves existing files and allows reading, deleting and reprocessing them.

An upload that would exceed capacity returns HTTP 409 with a problem title of `Workspace document limit reached.` or `Workspace storage limit exceeded.` Delete unneeded documents to free capacity. Duplicate uploads still return the existing document ID with HTTP 409. The 25 MiB per-file limit and daily request quota continue to apply.

### Scanned PDFs and recovery

Docker includes English, Urdu and Arabic language data. English is the default. Set the API environment variable `Ocr__Languages=eng+urd` or `eng+ara` for mixed-language scans. For a host process, install `pdftoppm` and `tesseract` with the relevant language data on PATH and set `Ocr__Enabled=true`. Native text extraction works without those tools. An OCR timeout gets one additional attempt on that page, with 90 seconds per attempt. Poor scans and empty pages can still yield no text.

Run `py scripts/local.py test-ocr` against the local Docker demo with developer access disabled. This uploads an image-only PDF, checks the answer and source page and removes the test upload. Both release architectures run the same check.

In Swagger, select **POST /api/v1/documents/{id}/reprocess** and enter the failed document ID. The same application key that can read the document can retry it. Poll the returned location until processing ends. The original file, document ID and creation time are preserved. Pending, processing and completed documents cannot be queued again. The unversioned alias also works.

The queue is in memory. Once per startup, the single API instance removes partial chunks from interrupted attempts and schedules eligible documents for another attempt. The worker reads pending IDs directly from PostgreSQL across workspaces, oldest first, before consuming the live queue. Waiting in `Pending` does not use another retry. If recovery fails, the worker logs the error and continues with new uploads. Do not run multiple API instances against the same database with this recovery strategy.

With the default settings, an interrupted original attempt can restart three times. If the third retry is also interrupted, the next startup marks the document `Failed` and records a retry-limit error. A manual reprocess starts a fresh retry budget. Ordinary ingestion errors still fail immediately after their existing request-level retries. The storage directory defaults to `.local/uploads` under the API project and can be changed with `StorageRoot`.

## RAG evaluation

**Retrieval found the expected page for 30 of 30 answerable questions. Only 12 of 30 answers passed the strict citation check.** A correct passage in the search results does not guarantee that the model will cite it accurately. Extra unrelated pages also fail this check.

The [40 questions and expected answers](evaluation/questions.json) cover [five fictional policies](evaluation/corpus.json). Each policy becomes a three-page TXT file with form feeds. Of 30 answerable questions, 15 search one selected document and 15 search the workspace. The other 10 include five missing policy details and five general knowledge questions. A null expected answer means the documents provide no evidence.

### Recorded results

The table compares three recorded runs on the same local CPU. Latency covers the JSON chat request. Live demo response times can differ.

| Metric | [Baseline](evaluation/baseline.jsonl) | [List parser](evaluation/citation-parser.jsonl) | [Background summaries](evaluation/document-summary.jsonl) |
| --- | ---: | ---: | ---: |
| Retrieval hit@5 | 30/30 (100.0%) | 30/30 (100.0%) | 30/30 (100.0%) |
| Citation accuracy | 12/30 (40.0%) | 12/30 (40.0%) | 12/30 (40.0%) |
| Citation precision | 28/69 (40.6%) | 28/69 (40.6%) | 28/69 (40.6%) |
| Unsupported fallback | 8/10 (80.0%) | 8/10 (80.0%) | 8/10 (80.0%) |
| Request p50 | 15,226 ms | 9,659 ms | 12,681 ms |
| Request p95 | 24,456 ms | 21,695 ms | 31,790 ms |
| Slowest request | 31,246 ms | 34,468 ms | 69,459 ms |

The list parser run on 2026-12-30 used the same machine, models and questions. All 40 searches and citation lists matched the baseline. None of the returned document answers used a leading bullet or list number. The [integration tests](tests/DocuMind.IntegrationTests/DocumentPipelineTests.cs) exercise those formats with controlled model fragments. These two runs alone cannot attribute the timing difference to the parser.

The summary run on 2026-12-30 used the same host, models and 40 questions while the worker processed the five uploaded files. All retrieval lists, citation lists and answer sources matched the list parser run. Median and p95 latency increased. A summary prompt already running on the shared CPU can delay chat even with foreground priority. These timings come from one run per revision.

The 40 questions measure factual retrieval and fallback. They do not score summary quality. A separate six-page Docker check returned identical summary text over JSON and SSE with citations on pages 1, 3 and 5. The ten-page integration test checks that every chunk reaches the map step, including text beyond the original 180-character preview.

Two of the ten unsupported questions received document citations. The model cited the hotel allowance for a train fare question and assigned responsibility for return shipping without evidence. Even a correctly labeled general response can invent details, as in the visitor parking fee example.

### How to read the metrics

- **Retrieval hit@5** counts answerable questions where the expected file and page appear among the first five results. The runner replays the application embedding and vector search after each HTTP request with the same tenant, question and document scope. This measures retrieval independently of the model's chosen citations.
- **Citation accuracy** counts answerable questions with a document answer and at least one citation, all on the expected file and page. Extra unrelated pages fail this check.
- **Citation precision** counts correct references among all returned citation entries across the 40 questions. Any reference for an unsupported question counts as incorrect.
- **Unsupported fallback** counts unsupported questions returning `general_ai` with no citations. These checks measure source attribution. Review the raw answer against the expected answer to assess factual correctness.
- **Latency** uses nearest-rank p50 and p95 across all 40 successful `POST /api/v1/chat/ask` requests, including response parsing. Upload, ingestion, the separate retrieval check and chat rate-limit pauses are excluded.

### Reproduce the evaluation

Check the recorded results offline with Python 3.9+.

```sh
python scripts/evaluate.py --report evaluation/baseline.jsonl
python scripts/evaluate.py --report evaluation/citation-parser.jsonl --compare evaluation/baseline.jsonl
python scripts/evaluate.py --report evaluation/document-summary.jsonl --compare evaluation/citation-parser.jsonl
```

For a new measurement, use the same fixtures, models and settings. Keep the original baseline. The runner rejects incomplete runs and mismatched question lists.

The local baseline was measured on 2026-12-30 against application revision `54a816e` on an Intel Core i7-4700MQ using Docker Desktop (8 logical CPUs, 3.79 GiB). Both models were warm. Ollama used `llama3.2:1b-instruct-q4_K_M` (`22bc6b92eb01`) and `nomic-embed-text` (`0a109f422b47`). The API and search replay used TopK 5 and maximum distance 0.45. A damaged local image cache required repacking the same .NET runtime files into a fresh Docker layer. Timing reflects this local CPU run and will vary across hosts.

Run from the repository root with Python 3.9+, the .NET 8 SDK and Docker Compose v2. On Windows, use `py` if needed. The first run builds the stack and downloads the two local models. Allow time for 40 sequential CPU requests.

```sh
python scripts/test_evaluate.py
python scripts/evaluate.py --compare evaluation/baseline.jsonl
python scripts/evaluate.py --stop
```

The script uses the separate `documind-eval` project. It binds the API, PostgreSQL, Redis and Ollama to loopback ports 15081, 15433, 16380 and 11435 respectively. It generates local credentials under the ignored `.local/eval/` directory. Keep that directory private. Each run creates a fresh workspace so earlier uploads and Redis answers cannot affect the score. The script prints the path to its JSONL results. Stopping preserves the evaluation data and models. Use `--running` only to repeat a run on an unchanged, running evaluation stack.

## Build and test

The [CI workflow](.github/workflows/ci-build-test.yml) runs on pushes to `main`, `develop` and `public`, on pull requests targeting `main` or `public`, and on manual dispatch. Open the run's **test-results** artifact to download the TRX reports. Reports are retained for 14 days.

### Publishing to GHCR

After the Release build and tests pass on a push to `main` or `public`, CI calls the [reusable CD workflow](.github/workflows/cd-publish.yml) through `workflow_call`. Pull requests, `develop` pushes and manual CI runs only run verification.

CD builds the API and CPU Ollama images on [native Ubuntu runners](https://docs.github.com/en/actions/reference/runners/github-hosted-runners) for AMD64 and ARM64. Each runner starts an isolated stack, checks Swagger and runs the sample PDF through the local models. The answer must include 45 days and cite page 2.

| Image | Purpose |
| --- | --- |
| `ghcr.io/bilaljessar/documind-ai-api` | API, worker and migrations |
| `ghcr.io/bilaljessar/documind-ai-ollama` | CPU server and setup CLI. Model weights live in the Docker volume. |

Each successful runner stages the tested images under `sha-<full commit hash>-amd64` or `sha-<full commit hash>-arm64`. One platform can finish staging even if the other fails. After both jobs succeed, CD combines their exact digests into a multi-platform index for each `sha-<full commit hash>` tag. It verifies both indexes, checks the current branch tip and promotes the indexes to `main` or `public`. The two branch tags are updated sequentially. Use matching verified commit tags for deployments.

To check a release before pulling, replace `main` below with the desired tag. Both commands should list `linux/amd64` and `linux/arm64`.

```sh
docker buildx imagetools inspect ghcr.io/bilaljessar/documind-ai-api:main
docker buildx imagetools inspect ghcr.io/bilaljessar/documind-ai-ollama:main
```

The branch name `public` does not change package visibility. Check both package access settings in GitHub after the first publish. The publishing jobs use the repository's `GITHUB_TOKEN` with package write permission. For an existing package, grant this repository write access under its Actions settings if needed. See [GitHub's container publishing guide](https://docs.github.com/en/actions/tutorials/publish-packages/publish-docker-images).

### Oracle deployment

After a successful push build on `main`, the Oracle host checks GitHub every five minutes and verifies the jobs, image revisions and migrations before deploying. The separate [CD - Verify Oracle deployment](.github/workflows/oracle-deployment.yml) workflow checks the deployed revision in [release.json](https://documind-ai.152-70-6-241.sslip.io/release.json) and [public health](https://documind-ai.152-70-6-241.sslip.io/health). A successful image publish can precede the live update. See the [deployment guide](deploy/README.md) for release checks and rollback.

### Run the automated suite

Use .NET 8 SDK and Docker with Linux containers. On Windows, if the SDK is installed under your profile, enable it for the current PowerShell session with the following commands.

```powershell
$env:DOTNET_ROOT = "$HOME\.dotnet"
$env:Path = "$env:DOTNET_ROOT;$env:Path"
```

Run from the solution root with Python 3.9+ and Node.js 22.12+ available. On Windows, `py` can replace `python`.

```powershell
dotnet tool restore
dotnet restore
dotnet build -c Release --no-restore
dotnet test DocuMindAI.sln -c Release --no-build
python deploy/test_release.py
python scripts/test_evaluate.py
npm --prefix frontend ci
npm --prefix frontend run lint
npm --prefix frontend test
npm --prefix frontend run build
```

The integration suite starts disposable PostgreSQL and Redis containers and a [local model server](tests/DocuMind.IntegrationTests/TestModelServer.cs) with deterministic replies. It exercises the real API, background worker, Semantic Kernel connectors and database without a GPU, API key or running Compose stack.

| Suite | Coverage |
| --- | --- |
| [UploadTests](tests/DocuMind.UnitTests/UploadTests.cs) | Filename and size boundaries, Unicode, invalid bytes, PDF markers and DOCX package contents |
| [ChatApiTests](tests/DocuMind.IntegrationTests/ChatApiTests.cs) | PDF ingestion, model readiness, summaries, general AI fallback, citations, deletion and rate limits |
| [DocumentPipelineTests](tests/DocuMind.IntegrationTests/DocumentPipelineTests.cs) | DOCX and TXT retrieval, concurrent duplicates, worker recovery, document scope, Redis expiry and streaming |

Two tests check performance without depending on CPU speed. A second API host must serve a cached answer without making any new embedding or chat requests. For streaming, the model pauses after its first response fragment until the client receives a token. Run `py scripts/local.py test` against a running stack to check a real model separately.

## Run a published release

For a shared Linux host, see the [isolated deployment and recovery guide](deploy/README.md). It uses pinned images, a loopback-only API, developer authentication and scheduled backups.

Use this path after a successful [publish job](https://github.com/BilalJessar/documind-ai/actions/workflows/ci-build-test.yml). For multi-platform releases from GitHub Container Registry (GHCR), Docker selects the Linux AMD64 (x86-64) or ARM64 (including Ampere A1) images matching the host. Both use the same tags and Compose files. Older releases may only include AMD64. You need Docker with a recent Compose v2 supporting [`!reset`](https://docs.docker.com/reference/compose-file/merge/#reset-value). Python is optional for the sample test.

1. Download the repository at the release commit or check out that revision. Run the commands from its root. Keep `docker-compose.yml`, `docker-compose.release.yml` and `docker/postgres/init-pgvector.sql` together.
2. Check the workflow summary for both image names. If the packages are private, use `docker login ghcr.io -u YOUR_GITHUB_USERNAME` with a [classic token with package read access](https://docs.github.com/en/packages/working-with-a-github-packages-registry/working-with-the-container-registry#authenticating-to-the-container-registry) at the password prompt. Never put the token in repository files.
3. Stop any other API using port 5080. The following PowerShell commands reuse the local database volume and uploads. Use a backup before upgrading an existing installation. Keep the existing `.env` password with its database.

```powershell
if (!(Test-Path .env)) {
    Set-Content -LiteralPath .env -Encoding ascii -Value ("DOCUMIND_DB_PASSWORD=" + [Guid]::NewGuid().ToString("N"))
}
$compose = @("-f", "docker-compose.yml", "-f", "docker-compose.release.yml")
$env:DOCUMIND_IMAGE_TAG = "main"
docker compose @compose pull
if ($LASTEXITCODE) { throw "Could not pull the release images." }
docker compose @compose up -d --no-build --wait
docker compose @compose ps -a
Invoke-RestMethod http://127.0.0.1:5080/health
```

For a specific build, replace `main` with the exact `sha-<full commit hash>` tag from a successful run. Both images must use the same tag. On Linux, create the uploads directory first, give it write access for the account running Docker and set `DOCUMIND_API_USER` to that account's numeric `uid:gid` if it differs from the image user. The models download on first startup. See [test either setup](#test-either-setup) for the PDF check.

**Upgrade or roll back.** Back up the database and upload directory together. Select a matching revision of the Compose files and the image pair, then repeat the pull and startup commands. An older API may need its matching database backup because startup only applies migrations forward. Stop the release using `docker compose @compose down` in the same PowerShell session.

## Run the API and Ollama directly on Windows

Use .NET 8 SDK, Docker Desktop with Linux containers, Python 3.9 or newer and [Ollama](https://ollama.com/download/windows). The Python helper uses only the standard library and the Windows curl executable. Run from the repository root with Docker Desktop open.

```powershell
py scripts/local.py
```

The launcher starts PostgreSQL and Redis, builds the API, applies migrations and starts Ollama when needed. It uses an existing portable installation under `.local/ollama` if present. It pulls missing models on first use. The default local demo uses `nomic-embed-text` and `llama3.2:1b-instruct-q4_K_M` to limit memory use. Override the chat model with `DOCUMIND_CHAT_MODEL`.

Press Ctrl+C to stop the host API. Use `docker compose stop` to stop its local database and cache.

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

Use `docker compose stop postgres redis` to stop both services while retaining PostgreSQL data.

## Run local chat

Start the [development database](#start-the-development-database) first. With Ollama running on the host, use the same PowerShell session so the connection string is available.

```powershell
ollama pull nomic-embed-text
ollama pull llama3.2:1b-instruct-q4_K_M
$env:AIProvider__ChatModel = "llama3.2:1b-instruct-q4_K_M"
$env:ASPNETCORE_ENVIRONMENT = "Development"
dotnet run --project src/DocuMind.API --urls http://127.0.0.1:5080
```

From a second terminal in local demo mode, send a question. Include an optional `documentId` UUID to restrict retrieval to a single document. Without it the search covers all completed documents in the current workspace.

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

### Whole-document summaries

Ask `Summarize this document` with a completed file's `documentId`. With a single completed file in scope, the API also recognizes overview requests such as `what is this pdf about?`. Other questions still search the matching passages first. When search returns no matches, the existing semantic check can recognize a paraphrased overview request.

The API queues summary work in PostgreSQL when ingestion completes. An older document gets a work item on its first overview request. A separate worker reads every chunk in order, summarizes groups of at most three and combines the results in a tree. It keeps original chunk references and includes a supported point from any top-level section the final model response omitted. The summary is brief and can omit details. Check the cited pages or ask a specific follow-up.

While generation is pending, the API can still return the earlier sampled overview, which uses up to five 180-character excerpts. Once the full summary is ready, both JSON and streaming requests reuse the stored text in the document's language. The cache key changes so an earlier preview cannot hide a completed summary. There is no new response field or polling endpoint.

The single summary worker waits for two seconds of idle time after ingestion and interactive model calls before starting another prompt. A prompt already in progress can still delay a new request. Continuous traffic can postpone summary generation. Interrupted work restarts from the beginning. A failed summary retries with increasing delays up to an hour without changing the document's ingestion status. Deleting a document also deletes its summary or pending work item.

### Retrieval and citations

Factual questions use a cosine distance threshold strictly below 0.45 by default. Search returns up to five matches and breaks distance ties using lexical relevance. The model identifies sources by number. The application resolves those numbers to stored metadata and omits lines with unknown source numbers. Review the excerpts to verify the meaning of each claim.

For list answers, the model can put a bullet or a list number before a source marker. For example, `1. [2] Payment is due in 45 days.` keeps the list label `1.` and cites the second retrieved passage. Each line needs its own valid marker. The streaming parser accepts markers split across tokens and sends each used source once in the final `[CITATIONS]` event.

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
| `AIProvider__EnableCloudSummaries` | Local Ollama summaries are automatic. With a cloud chat provider, the default `false` leaves full summaries pending and retains the sampled overview. Enable only if the configured provider may receive all chunks of uploaded documents, including pending work. |
| `AIProvider__EnableDiagrams` | Defaults to false. Setting it to true allows explicit diagram requests to send generated step labels to [Kroki](https://kroki.io/) for SVG rendering. Labels may contain confidential text. |

## License

This project is not open source. All rights reserved. See [LICENSE](LICENSE) for details.
