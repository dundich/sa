-- psql -X -v ON_ERROR_STOP=1 -f CompareLayouts.sql
-- Synthetic single-leaf microbenchmark, 50k 1 KiB files, excludes partition routing and network.
BEGIN;
CREATE TEMP TABLE layout_old (
  tenant_id int, basket text, created_at bigint, id text, name text, size bigint, data bytea,
  PRIMARY KEY(id, tenant_id, basket, created_at)
);
CREATE TEMP TABLE layout_new (
  tenant_id int, path varchar(512) COLLATE "C", size bigint, version uuid, data bytea,
  parent_path text, file_name text, extension text, metadata jsonb, content_type text,
  created_at timestamptz, modified_at timestamptz, expires_at timestamptz,
  PRIMARY KEY(tenant_id,path)
);
CREATE INDEX ON layout_new(tenant_id,created_at,path);
CREATE INDEX ON layout_new(tenant_id,modified_at,path);
CREATE INDEX ON layout_new(tenant_id,parent_path,path);
CREATE INDEX ON layout_new(expires_at) WHERE expires_at IS NOT NULL;
INSERT INTO layout_old SELECT 42,'docs',1767225600,'pg://docs/42/1767225600/reports/'||n||'.txt',
  'reports/'||n||'.txt',1024,repeat('a',1024)::bytea FROM generate_series(1,50000) n;
INSERT INTO layout_new SELECT 42,name,size,gen_random_uuid(),data,'reports',split_part(name,'/',2),
  'txt',NULL,NULL,to_timestamp(created_at),to_timestamp(created_at),
  CASE WHEN name LIKE '%0.txt' THEN to_timestamp(created_at)+interval '1 day' END FROM layout_old;
ANALYZE layout_old;
ANALYZE layout_new;
SELECT pg_total_relation_size('layout_old') AS old_bytes, pg_total_relation_size('layout_new') AS new_bytes;
EXPLAIN (ANALYZE, BUFFERS) SELECT size FROM layout_old WHERE tenant_id=42 AND basket='docs'
  AND created_at=1767225600 AND id='pg://docs/42/1767225600/reports/31337.txt';
EXPLAIN (ANALYZE, BUFFERS) SELECT size FROM layout_new WHERE tenant_id=42 AND path='reports/31337.txt';
EXPLAIN (ANALYZE, BUFFERS) SELECT name FROM layout_old WHERE tenant_id=42 AND basket='docs'
  AND starts_with(name,'reports/') ORDER BY name COLLATE "C" LIMIT 50;
EXPLAIN (ANALYZE, BUFFERS) SELECT path FROM layout_new WHERE tenant_id=42 AND parent_path='reports' ORDER BY path LIMIT 50;
EXPLAIN (ANALYZE, BUFFERS) UPDATE layout_old SET data=repeat('b',1024)::bytea WHERE tenant_id=42
  AND basket='docs' AND created_at=1767225600 AND id='pg://docs/42/1767225600/reports/31337.txt';
EXPLAIN (ANALYZE, BUFFERS) UPDATE layout_new SET data=repeat('b',1024)::bytea,version=gen_random_uuid(),
  modified_at=now() WHERE tenant_id=42 AND path='reports/31337.txt';
EXPLAIN (ANALYZE, BUFFERS) WITH expired AS (
  SELECT tenant_id,path FROM layout_new WHERE expires_at <= '2026-01-03 UTC'
  ORDER BY expires_at LIMIT 1000 FOR UPDATE SKIP LOCKED
) DELETE FROM layout_new f USING expired e WHERE f.tenant_id=e.tenant_id AND f.path=e.path;
ROLLBACK;
