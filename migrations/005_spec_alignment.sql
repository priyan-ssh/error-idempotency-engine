ALTER TABLE VariantSolutions RENAME COLUMN solution_text TO text;
ALTER TABLE VariantSolutions DROP COLUMN IF EXISTS patch_content;
ALTER TABLE VariantSolutions DROP COLUMN IF EXISTS solution_type;
ALTER TABLE VariantSolutions DROP COLUMN IF EXISTS confidence_score;
ALTER TABLE VariantSolutions ADD COLUMN IF NOT EXISTS recorded_by TEXT;

ALTER TABLE SolutionFailures RENAME COLUMN failure_reason TO note;
ALTER TABLE SolutionFailures ADD COLUMN IF NOT EXISTS recorded_by TEXT;

ALTER TABLE SystemConfig ALTER COLUMN value TYPE TEXT USING value::text;

UPDATE IncidentVariants SET context_sample = context_json::text WHERE context_sample IS NULL;
ALTER TABLE IncidentVariants ALTER COLUMN context_sample SET NOT NULL;
