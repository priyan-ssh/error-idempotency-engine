CREATE TABLE IF NOT EXISTS VariantFingerprints (
    incident_id UUID NOT NULL REFERENCES ProcessedIncidents(id) ON DELETE CASCADE,
    context_fingerprint TEXT NOT NULL,
    variant_id UUID NOT NULL REFERENCES IncidentVariants(id) ON DELETE CASCADE,
    merged BOOLEAN NOT NULL DEFAULT false,
    distance DOUBLE PRECISION,
    created_at TIMESTAMPTZ NOT NULL DEFAULT now(),
    PRIMARY KEY (incident_id, context_fingerprint)
);

CREATE INDEX IF NOT EXISTS idx_variant_fingerprints_variant
    ON VariantFingerprints (variant_id);
