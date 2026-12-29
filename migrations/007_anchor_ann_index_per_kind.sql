-- =============================================================================
-- 007: One HNSW index per anchor kind
-- =============================================================================
-- pgvector applies WHERE filters after the HNSW index scan. The tier-3 anchor search
-- filters on kind, so with many close anchors of one kind (error) a rarer kind
-- (decision) could be silently missed once the scan hit hnsw.max_scan_tuples or its
-- memory budget. With one partial index per kind the kind filter is answered by the
-- index itself, so nothing is filtered away after the scan.
-- The kinds are fixed by the CHECK constraint on ProcessedIncidents.kind.

CREATE INDEX IF NOT EXISTS idx_incidents_embedding_error
    ON ProcessedIncidents USING hnsw (error_embedding vector_cosine_ops) WHERE kind = 'error';

CREATE INDEX IF NOT EXISTS idx_incidents_embedding_problem
    ON ProcessedIncidents USING hnsw (error_embedding vector_cosine_ops) WHERE kind = 'problem';

CREATE INDEX IF NOT EXISTS idx_incidents_embedding_decision
    ON ProcessedIncidents USING hnsw (error_embedding vector_cosine_ops) WHERE kind = 'decision';

-- The global index is no longer used by any query; dropping it saves a write per anchor insert.
DROP INDEX IF EXISTS idx_incidents_embedding;
