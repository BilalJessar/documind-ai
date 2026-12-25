# DocuMind AI

A .NET 8 backend for asking questions about contracts and company policies. The first two stages cover the solution structure and background processing of PDF, DOCX and TXT documents.

See the [roadmap](roadmap.md) for stage plans and the [progress log](progress.md) for the latest work and next task.

Keep private planning documents under `master-prompt-doc/`. The root ignore rule excludes this directory from normal Git adds.

## Project layout

| Project | Responsibility |
| --- | --- |
| Domain | Document lifecycle, chunks, chat records and result types. No external dependencies. |
| Application | Processing contracts and a bounded queue for 100 document IDs. |
| Infrastructure | File readers, tokenization, worker, EF Core and PostgreSQL with pgvector. |
| API | ASP.NET Core host and EF Core startup project. HTTP endpoints are scheduled for Stage 4. |
| UnitTests and IntegrationTests | xUnit tests and isolated PostgreSQL containers. |

## Build and test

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

The integration suite starts a disposable database and uses deterministic test vectors. It does not require a GPU, an API key or a running Compose service.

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

The queue is in memory. A process restart can leave queued or in-flight documents pending or processing. The API currently registers persistence only. Stage 3 will register the real provider through `AddDocumentIngestion<TGenerator>`. Test embeddings are confined to the integration test project.
