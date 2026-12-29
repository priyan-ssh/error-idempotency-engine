# Idempotency Engine

A local developer memory for errors, problems, and decisions built on .NET 10, PostgreSQL 16 + `pgvector`, ONNX Runtime (`all-MiniLM-L6-v2`), and a TypeScript MCP adapter.

## Implemented Capabilities

### HTTP API (`src/IdempotencyEngine.Api`)
- **Ingest (`POST /ingest`, `POST /ingest/sync`):**
  - Snake-case JSON payload binding (`event_id`, `raw_text`, `collapsed_count`, `rules_hash`, `shape_version`). Every response carries one result per sample with its `outcome` (`hit`, `merged`, `new`, `needs_review`, `duplicate` or `failed`), plus `stored_count` and `failed_count`.
  - All input is validated before anything is written. A bad batch returns 422 listing every bad sample by index, and nothing is stored.
  - Samples are grouped by error shape and each group commits on its own. If a group fails, its samples are reported as `failed` with `retryable` and `reason` (`lock_timeout`, `database_unavailable` or `internal_error`), and the other groups are still stored. The status code says whether to look closer:

    | Status | Meaning |
    |---|---|
    | 200 | Every sample stored (duplicates included) |
    | 207 | Some samples failed; resend those |
    | 503 + `Retry-After` | Every sample failed and all can be retried |
    | 500 | Every sample failed and at least one cannot be retried |

    Resending is always safe: an already-stored `event_id` comes back as `duplicate` and is not counted twice.
  - Domain validation against the `Domains` table (`UnknownDomainException` -> 422 with `valid_domains` and `valid_kinds`). `shape_version` is read from `Domains`.
  - Peek-before-embed, canonical context serialization (sorted keys, scalars normalized to invariant strings; raw lines never persisted in `IncidentVariants`), `VariantFingerprints` mapping of context fingerprints to variants, deterministic sample ordering, 64-bit transaction-scoped advisory locks (`hashtextextended`), `ProcessedIngests` idempotency gate, and transactional `NOTIFY anchor_created`.
  - A new context close to an existing variant (distance < 0.20) gets its own variant marked `needs_review`. Merging below 0.10 is opt-in (`Ingestion:AutoMergeVariants`), because a one-word difference such as a version number can fall under that distance.
  - A replayed `event_id` changes nothing; its `anchor_id` / `variant_id` are `null` if the engine holds no match for the text sent with it.
- **Lookup (`POST /lookup`):**
  - Implements the §5.8 3-tier cascade (`Exact via LEFT JOIN VariantFingerprints` -> `Variant KNN <= 0.20` -> `Anchor ANN <= 0.20`), returning `{ found, anchor_id, variant_id, solution_id, solution, distance, verified }`.
  - The variant search is exact over the anchor's own variants. The cross-domain anchor search uses one HNSW index per `kind` (migration `007`), because pgvector filters after the index scan: a filter on `kind` could otherwise hide a rare kind behind many close anchors of another.
  - `distance: null` with a `variant_id` is an exact match. A number means the solution belongs to a similar context or error, so check that it applies.
- **Domains (`GET /domains`, `POST /domains`):**
  - Lists domains and registers new domains (name `^[a-z0-9][a-z0-9_-]{0,62}\z`, `shape_version` `^[a-z0-9][a-z0-9._-]{0,31}\z`, 409 on conflict).
- **Solutions (`POST /variants/{id}/solutions`):**
  - §8 conditional supersede and insert in one transaction (`expected_solution_id` mismatch or concurrent unique index violation -> 409 with `current_solution_id`; unknown variant -> 404; success -> 201 `{ solution_id }`).
- **Error Mapping & Startup Validation:**
  - Centralized RFC 7807 `ProblemDetails` via `ApiExceptionHandler` (no leaked table or constraint names) and `ValidateDataAnnotations().ValidateOnStart()` on all options. An oversized body returns 413.
  - Bound to `127.0.0.1:5080` by default; set `ConnectionStrings__DefaultConnection` in the environment (`scripts/run-api.sh` sets a local default).
- **Input limits** (violations return 422 unless noted):

  | Input | Limit |
  |---|---|
  | Samples per batch | 500, and at most 1,048,576 characters of text plus context in total |
  | `raw_text`, lookup `text`, canonical context | 8,192 characters each |
  | `event_id` | 256 characters |
  | `collapsed_count` | 1 to 1,000,000,000 (occurrence counters also saturate instead of overflowing) |
  | `domain` | Domain-name format above |
  | `batch_id`, `rules_hash` | 128 characters, no control characters |
  | Solution `text` | 65,536 characters |
  | NUL (`\u0000`) | Rejected in every field, including context keys and values at any depth |
  | Request body | `/ingest` 8 MB, `/lookup` 256 KB, solutions 1 MB, `POST /domains` 64 KB (413) |

### Embeddings & Hardware Acceleration (`src/IdempotencyEngine.Data`)
- Real BERT WordPiece tokenization (`Microsoft.ML.Tokenizers.BertTokenizer` + `vocab.txt`), fixed 128-token windows (longer input is split across up to `EmbeddingOptions:MaxWindows` = 8 windows and pooled, so only text past about 1,000 tokens is ignored; unlike sentence-transformers, which truncates at 256 tokens, vectors for inputs over 126 tokens are not comparable to its output), mask-weighted mean pooling over `last_hidden_state`, and L2 normalization (`all-MiniLM-L6-v2`, 384 dims).
- Fail-fast startup on a missing connection string, unknown execution provider, or missing model/vocab, and on empty input, or inference failure (no hash fallbacks).
- `OnnxHardwareOptions:IntraOpThreads` sets CPU threads per inference (default: usable CPUs, up to 8).
- `EmbeddingOptions:MaxConcurrentInferences` caps model passes running at once across all requests (default 2). Further passes wait, and stop waiting when their request is cancelled.
- CPU execution by default; Intel Core Ultra OpenVINO NPU execution via `./scripts/run-api.sh` with `session.disable_cpu_ep_fallback=1` and `NpuProbe` verification against `/sys/class/accel/accel0/device/npu_busy_time_us`.

### MCP Server (`src/IdempotencyEngine.Mcp`)
- TypeScript `@modelcontextprotocol/sdk` server over `stdio` with `zod` schemas (`ENGINE_URL` defaults to `http://127.0.0.1:5080`).
- Tools: `lookup_error`, `record_problem`, `record_solution` (returns 409 as a non-error "look up and retry" result), and `list_domains`.
- The `domain` argument is an enum read from `GET /domains` at startup and refreshed every minute, with each domain's description and the tie-break rule ("pick the component that raised the error") in the tool description.
- Seeded domains: `database`, `os`, `network`, `app`, `build` and `default`. Put specifics such as the product name or version in `context`.

### Deferred Scope
- Background linker (`LISTEN` + 5-minute sweep), `ProcessedIngests` 24h retention job, failure/verify/variant-edit/links/search endpoints, `WS /events`, Go journalctl watcher, CLI, YAML per-domain rule files, and lookup LRU query cache.

---

## Quick Start

### 1. Native ONNX Runtime, OpenVINO & Model Assets
```bash
./scripts/setup-onnx-runtimes.sh
```
Downloads `all-MiniLM-L6-v2.onnx`, `vocab.txt`, and the Linux ONNX Runtime, OpenVINO and NPU libraries into `src/IdempotencyEngine.Data/{Models,Runtimes}`. Every download is checked against a pinned SHA-256.
- Required even for CPU-only use: the project references only the managed ONNX Runtime package, so the native library comes from this script.
- `--cpu-only` skips the Intel NPU compiler (the container build uses it).
- Without these files, the tests that load the model are skipped with a message naming this script.

### 2. Start PostgreSQL (`pgvector/pgvector:pg16`)
```bash
podman compose up -d postgres
```
Migrations (`001`–`008`) are embedded in `IdempotencyEngine.Data` and applied automatically by DbUp at API startup.

### 3. Run the API
**Container (CPU only; downloads the runtime and model while building):**
```bash
podman compose --profile api up -d --build
```

**CPU (default):**
```bash
ConnectionStrings__DefaultConnection="Host=127.0.0.1;Port=5432;Database=develop;Username=dev;Password=dev;" \
  dotnet run --project src/IdempotencyEngine.Api
```

**Intel NPU (OpenVINO):**
```bash
./scripts/run-api.sh
```
`run-api.sh` exports `LD_LIBRARY_PATH` to the bundled native OpenVINO/NPU libraries and enables `OnnxHardwareOptions__ExecutionProvider=OpenVINO` + `DeviceType=NPU`.

### 4. Build & Register the MCP Server
```bash
cd src/IdempotencyEngine.Mcp
npm install && npm run build
claude mcp add idempotency-engine -- node "$(pwd)/dist/index.js"
```

---

## Verification & Benchmarks

- **Unit & Golden Embedding Tests:**
  ```bash
  dotnet test --filter Category!=Integration
  ```
- **Real-Postgres + HTTP Integration Tests (Testcontainers + Podman):**
  ```bash
  ./scripts/test-integration.sh
  ```
- **MCP Unit & End-to-End Tests:**
  ```bash
  (cd src/IdempotencyEngine.Mcp && npm test)
  ./scripts/mcp-e2e.sh
  ```
- **End-to-End Demo Script:**
  ```bash
  ./scripts/demo.sh
  ```

### CPU vs NPU Benchmark (1,000 canonical strings, warm-up excluded)
Measured via `./scripts/bench-embeddings.sh` on this host (`all-MiniLM-L6-v2`, fixed 128-token sequence length):

| Device | Total Time | Throughput | p50 | p95 | `npu_busy_time_us` delta |
|---|---:|---:|---:|---:|---:|
| CPU (`OnnxRuntime` CPU EP, 8 threads) | 6.65 s | 150.3 vec/s | 6.50 ms | 7.28 ms | — |
| NPU (`OpenVINO` NPU EP) | 4.45 s | 224.8 vec/s | 4.40 ms | 5.02 ms | 3,589,403 µs |

Measured on an Intel Core Ultra laptop with the process limited to 10 of its 16 CPUs and other work running, so treat the figures as indicative. The NPU is about 1.5x faster, and leaves the CPU cores free.

Thread count matters more than the device: with ONNX Runtime's default (one thread per physical core, more than the process could use) the same CPU run took 52–63 ms per string.

---

## Spec Deviations (`resources/projectplan.md`)

1. **D1 (Dapper everywhere):** Read repositories use Dapper on a singleton `NpgsqlDataSource` rather than EF Core (`IdempotencyDbContext` and `Pgvector.EntityFrameworkCore` removed).
2. **D2 (`POST /lookup`):** Lookup uses `POST /lookup` with a JSON body `{ kind, domain, text, context }` instead of `GET /lookup` query strings.
3. **D4 (`/ingest` status):** Both `POST /ingest` and `POST /ingest/sync` run synchronously with the same contract (status per D14; staging table deferred).
4. **D5 (`VariantFingerprints`):** Added `004_variant_fingerprints.sql` to explicitly map merged and direct fingerprints to semantic variants.
5. **D7 (Token length):** Fixed 128-token padding on all devices (vs 256) to support static-shape NPU compilation and identical CPU/NPU vectors.
6. **D8 (NPU fail-fast):** Startup fails loudly if OpenVINO NPU is requested and fails compilation or `npu_busy_time_us` does not advance.
7. **D9 (DirectML removed):** Windows-only DirectML support was removed.
8. **D10 (Canonical scalars as strings):** All context scalars serialize as invariant strings in `context_json` and `context_sample`.
9. **D11 (In-tx NOTIFY):** `pg_notify('anchor_created', ...)` runs inside the locked transaction (Postgres delivers only on commit).
10. **D12 (Auth):** Loopback binding (`127.0.0.1:5080`) only; API key authentication is required before non-loopback exposure.
11. **D13 (Auto-merge off):** The spec merges contexts closer than 0.10. That is opt-in via `Ingestion:AutoMergeVariants`; by default they become separate `needs_review` variants.
12. **D14 (Partial ingest results):** A failing shape group no longer fails the whole request. Its samples are reported as `failed` with `retryable` and `reason`, and the status is 200, 207, 503 or 500 as described above.
13. **D15 (Per-kind anchor index):** Migration `007` replaces the single anchor HNSW index with one partial index per `kind`, so the tier-3 search cannot lose a rare kind to post-index filtering.

See [docs/what-broke.md](docs/what-broke.md) for the root cause of each major bug found in the audits, and why the tests at the time missed it.

## License

[MIT](LICENSE)
