# Stage 2 · Document ingestion

🟢 Complete

Turn local files into searchable, page-aware chunks. The AI provider is connected in Stage 3.

- [x] Set up PostgreSQL 16 with pgvector.
- [x] Map entities, add the initial EF Core migration and verify the schema.
- [x] Extract text from PDF, DOCX and TXT.
- [x] Split text with a 500-token limit and 100-token overlap.
- [x] Add a bounded queue for 100 document IDs.
- [x] Process batches of 10 embeddings and commit chunks and status atomically. Verify ingestion.

[Roadmap](../../roadmap.md) · [Progress](../../progress.md)
