-- Private Testcontainers database only. Sa.Partitional owns both RANGE trees.
-- The catalog uses the unpartitioned layout (IndexPartitions = 0).
-- Run from the repository root, including the optional plan and timing comparison:
-- dotnet run --project src/Tests/Sa.HybridFileStorage.PostgresTests -f net10.0 -- -class "*IndexedPrototypeTests" -explicit on -showLiveOutput
-- Fixed clock: lookups in December 2029, cleanup at March 1, 2030. Only the first
-- day of each month is provisioned for payloads. The fixture supplies lookup SQL.
CREATE TABLE files_index (
    tenant_id int NOT NULL,
    path varchar(512) COLLATE "C" NOT NULL,
    version uuid NOT NULL,
    data_period date NOT NULL,
    meta_period date NOT NULL,
    data_expires_at timestamptz NOT NULL,
    metadata_expires_at timestamptz NOT NULL,
    cleanup_day date GENERATED ALWAYS AS ((metadata_expires_at AT TIME ZONE 'UTC')::date) STORED,
    PRIMARY KEY (tenant_id, path),
    CHECK (data_expires_at <= metadata_expires_at)
);
CREATE INDEX files_index_cleanup ON files_index (cleanup_day) WHERE cleanup_day IS NOT NULL;

-- READ COMMITTED. Retry the absent-key case if another creator won the unique index.
-- A stale IfMatch must never recreate an entry removed by cleanup.
CREATE FUNCTION put_file(t int, p text, bytes bytea, data_until timestamptz,
                         meta_until timestamptz, expected uuid DEFAULT NULL)
RETURNS uuid LANGUAGE plpgsql AS $$
DECLARE
    prev files_index%ROWTYPE;
    v uuid := gen_random_uuid();
    dp date := (data_until AT TIME ZONE 'UTC')::date;
    mp date := date_trunc('month', meta_until AT TIME ZONE 'UTC')::date;
    created timestamptz := statement_timestamp();
BEGIN
    LOOP
        SELECT * INTO prev FROM files_index WHERE tenant_id=t AND path=p FOR UPDATE;
        IF FOUND THEN
            IF expected IS NOT NULL AND prev.version <> expected THEN RETURN NULL; END IF;
            DELETE FROM files_meta WHERE tenant_id=t AND meta_period=prev.meta_period
                AND version=prev.version RETURNING created_at INTO STRICT created;
            DELETE FROM files_data WHERE tenant_id=t AND data_period=prev.data_period
                AND version=prev.version;
            UPDATE files_index SET version=v, data_period=dp, meta_period=mp,
                data_expires_at=data_until, metadata_expires_at=meta_until
                WHERE tenant_id=t AND path=p;
            EXIT;
        END IF;
        IF expected IS NOT NULL THEN RETURN NULL; END IF;
        INSERT INTO files_index (tenant_id,path,version,data_period,meta_period,
                                 data_expires_at,metadata_expires_at)
            VALUES (t,p,v,dp,mp,data_until,meta_until) ON CONFLICT DO NOTHING;
        EXIT WHEN FOUND;
    END LOOP;
    INSERT INTO files_meta (version,tenant_id,meta_period,size,created_at,modified_at)
        VALUES (v,t,mp,octet_length(bytes),created,statement_timestamp());
    INSERT INTO files_data (version,tenant_id,data_period,data) VALUES (v,t,dp,bytes);
    RETURN v;
END $$;

-- Catalog only. Period retirement is independent.
CREATE FUNCTION sweep(cutoff timestamptz, batch_size int)
RETURNS SETOF uuid LANGUAGE sql AS $$
    WITH expired AS (
        SELECT tenant_id,path,version FROM files_index
        WHERE cleanup_day < (cutoff AT TIME ZONE 'UTC')::date
          AND metadata_expires_at <= cutoff
        ORDER BY cleanup_day LIMIT batch_size FOR UPDATE SKIP LOCKED
    )
    DELETE FROM files_index i USING expired e
    WHERE i.tenant_id=e.tenant_id AND i.path=e.path AND i.version=e.version
      AND i.metadata_expires_at <= cutoff
    RETURNING i.version
$$;
