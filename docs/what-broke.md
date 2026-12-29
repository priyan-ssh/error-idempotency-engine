# What Broke (and Why Tests Missed It)

During the 2026-12-13 audit and live bring-up against `pgvector/pgvector:pg16`, the initial codebase failed on every ingest and lookup request while reporting 46/46 passing unit tests.

## 1. EF Core InMemory Masked Two Critical Database Bugs (C1, C2, X1)
- **What broke:**
  - `ProcessedIncident.ErrorEmbedding` and `IncidentVariant.ContextEmbedding` were mapped as `float[]` to `vector(384)` without `UseVector()` or `Pgvector.Vector`, throwing `InvalidOperationException` on model creation.
  - `ToTable("ProcessedIncidents")` generated quoted mixed-case SQL identifiers (`FROM "Domains"`), while DbUp's unquoted DDL folded table names to lowercase (`domains`), causing `42P01 relation does not exist`.
  - `FindNearestAnchorAsync` used `SqlQueryRaw<ProcessedIncident>` selecting snake_case columns (`shape_hash`, `created_at`) that failed to bind to PascalCase properties.
- **Why tests missed it:** All repository tests used `Microsoft.EntityFrameworkCore.InMemory`, which ignores `HasColumnType`, SQL identifier case, and `SqlQueryRaw` pgvector queries.
- **Fix:** Dropped EF Core and `Pgvector.EntityFrameworkCore`; rewrote all read repositories in Dapper on a singleton `NpgsqlDataSource` with explicit aliased columns and no embedding columns selected in read DTOs, verified against real `pgvector/pgvector:pg16` via Testcontainers.

## 2. Fake Tokenizer + Process-Randomised Embeddings + Silent Fallback (C5)
- **What broke:**
  - `SimpleTokenize` hashed words with `string.GetHashCode()` (randomised per .NET process) modulo 30,000 + 1,000, reaching token IDs up to 30,999 against a 30,522-token vocabulary.
  - Out-of-range IDs crashed ONNX Runtime, and `catch` silently substituted `sin(hash + i)` vectors under the real `all-MiniLM-L6-v2` model ID.
  - Inference sliced only the `[CLS]` token (first 384 floats) instead of attention-masked mean pooling.
- **Why tests missed it:** `OnnxEmbeddingProviderTests` only checked `embedding.Length == 384`.
- **Fix:** Replaced with `Microsoft.ML.Tokenizers.BertTokenizer` (`vocab.txt`), fixed 128-token padding, mask-weighted mean pooling, L2 normalization, and fail-fast startup validation; verified with a golden-vector test against `sentence-transformers/all-MiniLM-L6-v2` (`cosine >= 0.999`, pairwise delta `<= 1e-3`).

## 3. Silent OpenVINO NPU Fallback to CPU (X2, H7)
- **What broke:** Without `LD_LIBRARY_PATH` pointing to `Runtimes/linux-x64/native`, OpenVINO failed to compile the subgraph for NPU and silently fell back to OpenVINO CPU while the API logged that NPU succeeded. `OnnxHardwareOptions.DeviceType` was ignored and hardcoded to `"NPU"`.
- **Fix:** Defaulted config to CPU, honoured `DeviceType`, added `session.disable_cpu_ep_fallback=1` for NPU, and added `NpuProbe` comparing `/sys/class/accel/accel0/device/npu_busy_time_us` before and after warm-up (failing startup with an `LD_LIBRARY_PATH` diagnostic if the counter does not advance).

## 4. Retry Loop Masked Every Database Failure as 503 (H1, C3, C4)
- **What broke:** `catch (Exception) when (!allVariantsHit)` caught FK (`23503`), CHECK (`23514`), NOT NULL (`23502`), and EF errors, spinning with zero delay when `pg_try_advisory_xact_lock` returned `false` (50M+ attempts in 2s) and turning every error into `503 Retry-After: 1`. Meanwhile, `Domains` had no seed data and `origin` was unvalidated.
- **Fix:** Seeded `default` in `003_seed_domains.sql`, added `IDomainRegistry` validation before embedding, validated `origin`/`kind`/limits at DTO and service boundaries, slept `50ms + jitter` only when `pg_try_advisory_xact_lock` returns `false`, and consolidated error mapping in `ApiExceptionHandler` (`ProblemDetails`).

## 5. Lookup Cascade Returning the Wrong Variant's Solution (H2, H4, H5, H6)
- **What broke:** Lookup fell through when an exact variant had no fix and returned another variant's fix with fabricated `distance: 0.0`. Lookup context from `[FromQuery]` bound dictionary values as `null`, and KNN merges discarded the merged fingerprint.
- **Fix:** Implemented `POST /lookup`, canonical context serialization with invariant string scalars for both fingerprinting and embedding (raw text never persisted in `IncidentVariants`), `VariantFingerprints` mapping table (`004_variant_fingerprints.sql`), and the strict §5.8 lookup cascade with `solution_id`.

---

# Second review: develop before main (2026-12-30)

A full review of `develop` before merging to `main` found no high-severity bugs. Four findings below had the same pattern as the first audit: the tests passed because they never created the conditions under which the code fails.

## 6. Nearest-Neighbour Searches Silently Returned Nothing
- **What broke:** the per-anchor variant search and the tier-3 anchor search filtered on `incident_id` or `kind`, then ordered by the HNSW index. pgvector applies `WHERE` filters after the index scan. Its iterative scan (on by default in pgvector 1.0) keeps going past `ef_search`, but only up to `hnsw.max_scan_tuples` or its memory budget. With enough closer rows that failed the filter, the search returned no row: a rare `decision` anchor was missed behind 2,000 close `error` anchors, and a near context was not flagged `needs_review`.
- **Why tests missed it:** test databases held a handful of rows, so the planner sorted them exactly and never relied on the index.
- **Fix:** the variant search is exact over the anchor's own variants. Migration `007` adds one partial HNSW index per `kind`, and the threshold is checked in code. The regression tests force the index plan and cap the scan, and fail on the old queries.

## 7. A Failure Mid-Batch Returned an Error After Earlier Groups Were Stored
- **What broke:** each shape group commits in its own transaction. A NUL byte, caught only by Postgres, or a lock timeout in a later group returned 422 or 503 for the whole request after earlier groups had committed. A client does not retry a 422, so the remaining samples were lost, and which ones depended on hash order.
- **Why tests missed it:** no test sent a multi-group batch in which a later group failed.
- **Fix:** all validation (including NUL bytes at any depth of the context) runs before any write. A failing group is reported per sample as `failed` with `retryable` and `reason`, the other groups are stored, and the status is 200, 207, 503 or 500.

## 8. One Request Could Break a Variant's Counter for Good
- **What broke:** `collapsed_count` accepted up to `long.MaxValue`. Once `occurrence_count + @Count` overflowed, every later update to that variant failed with an unmapped Postgres 22003 and returned 500.
- **Why tests missed it:** counts in tests were small.
- **Fix:** `collapsed_count` is capped at 1,000,000,000, the counter saturates in SQL, and 22003 maps to 422.

## 9. Oversized Requests Returned 500 Instead of 413
- **What broke:** Kestrel rejected bodies over `[RequestSizeLimit]` with a `BadHttpRequestException`, which the central exception handler turned into a 500, on `/ingest` as well.
- **Why tests missed it:** the in-memory test server does not enforce `[RequestSizeLimit]`, so no request was ever rejected.
- **Fix:** the handler keeps Kestrel's status code. The size test runs on real Kestrel (`WebApplicationFactory.UseKestrel`).
