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
