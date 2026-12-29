-- =============================================================================
-- 008: Backfill VariantFingerprints for variants created before migration 004
-- =============================================================================
-- Tier-1 lookup and the in-lock recheck read only VariantFingerprints. A variant
-- created before 004 had no row there, so it could not be found, and re-ingesting
-- its context hit UNIQUE (incident_id, context_fingerprint) on IncidentVariants.
-- Each variant maps its own fingerprint to itself (not merged). Safe to run again.

INSERT INTO VariantFingerprints (incident_id, context_fingerprint, variant_id, merged, distance)
SELECT incident_id, context_fingerprint, id, false, NULL
FROM IncidentVariants
ON CONFLICT (incident_id, context_fingerprint) DO NOTHING;
