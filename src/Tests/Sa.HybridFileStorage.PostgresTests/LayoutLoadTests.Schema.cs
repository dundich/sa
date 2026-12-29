using Npgsql;
using System.Globalization;

namespace Sa.HybridFileStorage.PostgresTests;

public sealed partial class LayoutLoadTests
{
    // Private SQL prototypes. Every test schema is fresh. Build indexes after loading
    // to keep preparation time out of the measured write workload.
    private const string CommonFields = """
        tenant_id int NOT NULL, path varchar(512) COLLATE "C" NOT NULL,
        file_key uuid NOT NULL, version uuid NOT NULL, extension varchar(64) NOT NULL,
        created_at timestamptz NOT NULL, modified_at timestamptz NOT NULL,
        expires_at timestamptz NOT NULL, metadata_expires_at timestamptz NOT NULL,
        data_period date NOT NULL, meta_period date NOT NULL,
        parent_path text COLLATE "C" GENERATED ALWAYS AS
            (CASE WHEN strpos(path,'/')=0 THEN '' ELSE left(path,length(path)-strpos(reverse(path),'/')) END) STORED,
        file_name text COLLATE "C" GENERATED ALWAYS AS (reverse(split_part(reverse(path),'/',1))) STORED
        """;
    private const string CommonColumns = """
        tenant_id,path,file_key,version,extension,created_at,modified_at,
        expires_at,metadata_expires_at,data_period,meta_period
        """;
    private const string Attributes = "size bigint NOT NULL,content_type text,metadata jsonb";

    private static string Roots(bool indexed) => $"""
        CREATE TABLE files_data(file_key uuid NOT NULL, tenant_id int NOT NULL, data_period date NOT NULL,
            expires_at timestamptz NOT NULL, data bytea NOT NULL) PARTITION BY RANGE(data_period);
        {(indexed ? $"""
            CREATE TABLE files_index({CommonFields},
                cleanup_day date GENERATED ALWAYS AS ((metadata_expires_at AT TIME ZONE 'UTC')::date) STORED)
                WITH (fillfactor=80);
            CREATE TABLE files_meta(file_key uuid NOT NULL,tenant_id int NOT NULL,meta_period date NOT NULL,
                expires_at timestamptz NOT NULL,{Attributes}) PARTITION BY RANGE(meta_period);
            """ : $"CREATE TABLE files_meta({CommonFields},{Attributes},CHECK (split_part(path,'/',CASE WHEN left(path,6)='scope/' THEN 2 ELSE 1 END)=to_char(meta_period,'YYYYMMDD') AND data_period=meta_period)) PARTITION BY RANGE(meta_period);")}
        """;

    private static string Leaves(int months)
    {
        var sql = new System.Text.StringBuilder();
        for (int i = 0; i < months; i++)
        {
            var date = Epoch.AddMonths(i);
            sql.Append(CultureInfo.InvariantCulture, $"CREATE TABLE data_{i} PARTITION OF files_data FOR VALUES FROM ('{date:yyyy-MM-dd}') TO ('{date.AddDays(1):yyyy-MM-dd}');");
            sql.Append(CultureInfo.InvariantCulture, $"CREATE TABLE meta_{i} PARTITION OF files_meta FOR VALUES FROM ('{date:yyyy-MM-dd}') TO ('{date.AddMonths(1):yyyy-MM-dd}') WITH (fillfactor=80);");
        }
        return sql.ToString();
    }

    private static string Seed(bool indexed, int months, int start, int count)
    {
        string extra = indexed ? "" : ",size";
        string value = indexed ? "" : ",4";
        string source = FormattableString.Invariant($"""
            FROM (SELECT n,1+n%100 AS tenant,lpad(to_hex(n),32,'0')::uuid AS k,
                (date '2030-01-01'+make_interval(months=>CASE WHEN n<{Expired} THEN 0
                    ELSE 1+((n-{Expired})*{months - 1})/{Rows - Expired} END))::date AS dp
                FROM generate_series({start},{start + count - 1}) n) seed
            """);
        string metadata = indexed ? $"""
            INSERT INTO files_meta(file_key,tenant_id,meta_period,expires_at,size)
            SELECT k,tenant,dp,dp+interval '60 months',4 {source};
            """ : "";
        return $"""
            INSERT INTO files_data SELECT k,tenant,dp,dp+interval '60 months',int4send(n) {source};
            INSERT INTO {(indexed ? "files_index" : "files_meta")}({CommonColumns}{extra})
                SELECT tenant,(CASE WHEN n%2=0 THEN 'scope/' ELSE '' END)
                    ||replace(dp::text,'-','')||'/'
                    ||(CASE WHEN n%4<2 THEN lpad(((n%{Expired})*24/{Expired})::text,2,'0')||'/' ELSE '' END)
                    ||'somedir/'||lpad((2*n)::text,8,'0')||'.bin',k,k,'bin',dp,dp,
                    dp+interval '60 months',dp+interval '60 months',dp,dp{value} {source};
            {metadata}
            """;
    }

    private static string Indexes(bool indexed)
    {
        string catalog = indexed ? "files_index" : "files_meta";
        return $"""
            ALTER TABLE files_data ADD PRIMARY KEY(file_key,data_period);
            {(indexed ? """
                ALTER TABLE files_index ADD PRIMARY KEY(tenant_id,path);
                CREATE INDEX ON files_index(cleanup_day) WHERE cleanup_day IS NOT NULL;
                ALTER TABLE files_meta ADD PRIMARY KEY(file_key,meta_period);
                """ : "ALTER TABLE files_meta ADD PRIMARY KEY(tenant_id,path,meta_period);")}
            CREATE INDEX ON {catalog}(tenant_id,parent_path,path);
            CREATE INDEX ON {catalog}(tenant_id,created_at,path);
            """;
    }

    private static string PutFunction(bool indexed)
    {
        string catalog = indexed ? "files_index" : "files_meta";
        return $"""
            CREATE FUNCTION discard_previous() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                DELETE FROM files_data WHERE file_key=OLD.file_key AND data_period=OLD.data_period AND tenant_id=OLD.tenant_id;
                {(indexed ? "DELETE FROM files_meta WHERE file_key=OLD.file_key AND meta_period=OLD.meta_period AND tenant_id=OLD.tenant_id;" : "")}
                RETURN NULL;
            END $$;
            CREATE TRIGGER sa_replace AFTER UPDATE OF file_key ON {catalog} FOR EACH ROW
                WHEN (OLD.file_key IS DISTINCT FROM NEW.file_key) EXECUTE FUNCTION discard_previous();
            CREATE FUNCTION put(t int,p text,k uuid,dt date,b bytea,exclusive_create boolean)
            RETURNS boolean LANGUAGE plpgsql VOLATILE AS $$
            DECLARE deadline timestamptz := dt+interval '60 months';
            BEGIN
                INSERT INTO {catalog}({CommonColumns}{(indexed ? "" : ",size")})
                VALUES(t,p,k,k,'bin',dt,dt,deadline,deadline,dt,dt{(indexed ? "" : ",octet_length(b)")})
                ON CONFLICT (tenant_id,path{(indexed ? "" : ",meta_period")}) DO UPDATE SET
                    file_key=k,version=k,modified_at=excluded.modified_at{(indexed ? "" : ",size=excluded.size")}
                    WHERE NOT exclusive_create;
                IF NOT FOUND THEN RETURN false; END IF;
                {(indexed ? "INSERT INTO files_meta(file_key,tenant_id,meta_period,expires_at,size) VALUES(k,t,dt,deadline,octet_length(b));" : "")}
                INSERT INTO files_data VALUES(k,t,dt,deadline,b);
                RETURN true;
            END $$;
            """;
    }

    private async Task ProvisionAsync(NpgsqlConnection db, bool indexed, int months, CancellationToken ct)
    {
        await using var transaction = await db.BeginTransactionAsync(ct);
        await ExecuteAsync(db, Roots(indexed) + Leaves(months), ct);
        int chunk = Math.Min(200_000, Rows);
        for (int i = 0; i < Rows; i += chunk)
        {
            int inserted = await ExecuteAsync(db, Seed(indexed, months, i, chunk), ct);
            Assert.Equal(chunk * (indexed ? 3 : 2), inserted);
            if ((i + chunk) % 2_000_000 == 0) Log($"seeded={i + chunk}");
        }
        Log($"building indexes for {months} months");
        await ExecuteAsync(db, Indexes(indexed) + PutFunction(indexed), ct);
        await transaction.CommitAsync(ct);
        await ExecuteAsync(db, "ANALYZE files_data; ANALYZE files_meta;" + (indexed ? " ANALYZE files_index;" : "") + " CHECKPOINT", ct);
        Assert.Equal(months, await ScalarAsync(db, "SELECT count(*) FROM (SELECT tableoid FROM files_meta GROUP BY tableoid) q", ct));
        Assert.Equal(Rows, await ScalarAsync(db, "SELECT count(*) FROM files_meta", ct));
        long bytes = await ScalarAsync(db, "SELECT pg_database_size(current_database())", ct);
        Log($"bytes={bytes}");
    }
}
