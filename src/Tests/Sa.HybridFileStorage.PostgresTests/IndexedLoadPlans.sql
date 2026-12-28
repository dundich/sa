-- Optional probes in the disposable IndexedLoadTests database after "ready_s".
-- Mirrors IndexedRead for n=1,000,000. Only the two SELECT statements are executed.
BEGIN READ ONLY;
SET LOCAL search_path=loadtest;
SET LOCAL statement_timeout='5s';
EXPLAIN (ANALYZE, BUFFERS, TIMING OFF)
SELECT expires_at, CASE WHEN expires_at IS NULL OR expires_at>'2030-01-01' THEN
  (SELECT d.data FROM files_data d WHERE d.tenant_id=11 AND d.data_period=f.data_period AND d.file_key=f.file_key) END
FROM files_index f WHERE tenant_id=11 AND path='f/01000000' AND (metadata_expires_at IS NULL OR metadata_expires_at>'2030-01-01');
EXPLAIN (ANALYZE, BUFFERS, TIMING OFF)
SELECT expires_at, CASE WHEN expires_at IS NULL OR expires_at>'2030-01-01' THEN
  (SELECT d.data FROM files_data d WHERE d.tenant_id=11 AND d.data_period='2030-01-12' AND d.file_key='00000000-0000-0000-0000-0000000f4240') END
FROM files_index f WHERE tenant_id=11 AND path='f/01000000' AND (metadata_expires_at IS NULL OR metadata_expires_at>'2030-01-01')
AND f.data_period='2030-01-12' AND f.file_key='00000000-0000-0000-0000-0000000f4240';
EXPLAIN (COSTS OFF) WITH expired AS (
    SELECT tenant_id,path,version FROM files_index
    WHERE cleanup_day < '2030-01-01' AND metadata_expires_at <= '2030-01-01'
    ORDER BY cleanup_day LIMIT 1000 FOR UPDATE SKIP LOCKED)
    DELETE FROM files_index i USING expired e WHERE i.tenant_id=e.tenant_id AND i.path=e.path
      AND i.version=e.version AND i.metadata_expires_at<='2030-01-01';
ROLLBACK;
