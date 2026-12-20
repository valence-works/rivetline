-- Operator recovery after a worker downgrade. Read docs/studio-cloud.md first.
-- psql -X -v workspace=... -v build=... -v recipe=sha256:... -f retry-worker-build.sql
\set ON_ERROR_STOP on
BEGIN;
SET LOCAL lock_timeout = '10s';
-- Use the same keys as CloudWorkspaceLock and CloudBuildDispatcher.
SELECT pg_advisory_xact_lock(hashtextextended(replace(:'workspace'::uuid::text, '-', ''), 773054));
SELECT pg_advisory_xact_lock(hashtextextended(replace(:'build'::uuid::text, '-', ''), 773055));

UPDATE rivetline.builds AS b
SET state = 'Queued', send_after = now(),
    document = (document - 'failure' - 'phase' - 'target') ||
        jsonb_build_object('status', 'Queued', 'recoveryJobId', gen_random_uuid())
WHERE workspace_id = :'workspace'::uuid AND id = :'build'::uuid
  AND state = 'Failed' AND publish_owner IS NULL
  AND document @> '{"status":"Failed","failure":{"phase":"Assembly","category":"Integrity"}}'
  AND NOT document @> '{"archived":true}' AND document->>'receipt' IS NULL
  AND document->'hostedInput'->>'recipeSha256' = :'recipe'
  AND NOT EXISTS (SELECT 1 FROM rivetline.builds active
                  WHERE active.workspace_id = b.workspace_id AND active.state IN ('Queued', 'Running'))
RETURNING 'rv-' || replace(document->>'recoveryJobId', '-', '') AS attempt
-- Require exactly one match. A stale hash or duplicate request rolls back.
\gset
COMMIT;
\echo Queued a fresh Batch job :attempt
