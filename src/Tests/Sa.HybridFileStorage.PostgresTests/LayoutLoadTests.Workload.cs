using Npgsql;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;

namespace Sa.HybridFileStorage.PostgresTests;

public sealed partial class LayoutLoadTests
{
    private static readonly DateOnly Epoch = new(2030, 1, 1);
    private static readonly int Expired = Rows / 5;

    private static DateOnly EventDate(string path, DateOnly cutoff)
    {
        var part = path.AsSpan();
        if (part.IndexOf('/') != 8 || !char.IsAsciiDigit(part[0]))
            part = part[(part.IndexOf('/') + 1)..];
        if (part.IndexOf('/') != 8 || !DateOnly.TryParseExact(part[..8], "yyyyMMdd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            throw new FormatException(path);
        }
        if (date < cutoff) throw new InvalidOperationException("Expired period");
        return date;
    }

    private static string PathFor(int n, bool odd, int months)
    {
        int day = Expired;
        var date = Epoch.AddMonths(n < day ? 0 : 1 + (n - day) * (months - 1) / (Rows - day));
        string scope = n % 2 == 0 ? "scope/" : "";
        string hour = n % 4 < 2 ? FormattableString.Invariant($"{n % day * 24 / day:D2}/") : "";
        return FormattableString.Invariant($"{scope}{date:yyyyMMdd}/{hour}somedir/{2 * n + (odd ? 1 : 0):D8}.bin");
    }

    private static string Stats(double[] samples)
    {
        Array.Sort(samples);
        double P(int percentile) => samples[(samples.Length * percentile + 99) / 100 - 1];
        return FormattableString.Invariant($"us[50/95/99]={P(50):F0}/{P(95):F0}/{P(99):F0}");
    }

    private async Task ReadsAsync(NpgsqlConnection db, string catalog, int months, string mode, CancellationToken ct)
    {
        bool hint = mode == "locator";
        bool routed = catalog == "files_meta" && !hint;
        string sql = $"""
            SELECT (SELECT data FROM files_data d WHERE d.tenant_id=f.tenant_id
                AND d.file_key=f.file_key AND d.data_period=f.data_period
                {(hint ? "AND d.file_key=$3 AND d.data_period=$4" : routed ? "AND d.data_period=$3" : "")})
            FROM {catalog} f WHERE tenant_id=$1 AND path=$2
                {(hint ? "AND f.file_key=$3 AND f.data_period=$4 AND f.meta_period=$5" : routed ? "AND f.meta_period=$3" : "")} LIMIT 1
            """;
        var times = new double[Smoke ? 40 : 1000];
        var random = new Random(hint ? 711 : 710);
        for (int i = -50; i < times.Length; i++)
        {
            int n = random.Next(Rows);
            await using var cmd = new NpgsqlCommand(sql, db);
            cmd.Parameters.AddWithValue(1 + n % 100);
            string path = PathFor(n, mode == "miss", months);
            cmd.Parameters.AddWithValue(path);
            if (hint)
            {
                cmd.Parameters.AddWithValue(Guid.ParseExact(n.ToString("x32", CultureInfo.InvariantCulture), "N"));
                cmd.Parameters.AddWithValue(EventDate(path, Epoch));
                cmd.Parameters.AddWithValue(EventDate(path, Epoch));
            }
            long start = Stopwatch.GetTimestamp();
            if (routed) cmd.Parameters.AddWithValue(EventDate(path, Epoch));
            var value = await cmd.ExecuteScalarAsync(ct);
            if (i >= 0) times[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
            if (mode == "miss") Assert.Null(value);
            else Assert.Equal(n, BinaryPrimitives.ReadInt32BigEndian(Assert.IsType<byte[]>(value)));
        }
        Log($"{mode} {Stats(times)}");
    }

    private static async Task<bool> PutAsync(NpgsqlConnection db, int tenant, string path, Guid key,
        bool exclusive, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("SELECT put($1,$2,$3,$4,$5,$6)", db);
        cmd.Parameters.AddWithValue(tenant);
        cmd.Parameters.AddWithValue(path);
        cmd.Parameters.AddWithValue(key);
        cmd.Parameters.AddWithValue(EventDate(path, Epoch));
        cmd.Parameters.AddWithValue(key.ToByteArray()[..4]);
        cmd.Parameters.AddWithValue(exclusive);
        return (bool)(await cmd.ExecuteScalarAsync(ct))!;
    }

    private async Task WritesAsync(NpgsqlDataSource pool, NpgsqlConnection db, string catalog, int months, CancellationToken ct)
    {
        var clients = new List<NpgsqlConnection>();
        int paced = Smoke ? 20 : 240;
        int burst = Smoke ? 200 : 4000;
        int races = Smoke ? 2 : 30;
        try
        {
            for (int i = 0; i < 8; i++) clients.Add(await pool.OpenConnectionAsync(ct));
            await MixAsync([clients[0]], months, 0, paced, ct);
            await MixAsync(clients, months, paced, burst, ct);
            for (int i = 0; i < races; i++)
                await RaceAsync(clients, db, catalog, months, i, ct);
            Log($"CreateNew rounds={races} contenders={clients.Count} winners={races}");
        }
        finally
        {
            foreach (var client in clients) await client.DisposeAsync();
        }
        long expected = Rows + (paced + burst) * 95 / 100 + races;
        foreach (string table in new[] { "files_data", "files_meta", catalog }.Distinct())
            Assert.Equal(expected, await ScalarAsync(db, $"SELECT count(*) FROM {table}", ct));
    }

    private async Task MixAsync(List<NpgsqlConnection> clients, int months, int offset, int count, CancellationToken ct)
    {
        var times = new double[count];
        var clock = Stopwatch.StartNew();
        async Task WorkerAsync(int worker)
        {
            for (int i = worker; i < count; i += clients.Count)
            {
                if (offset == 0)
                {
                    var wait = TimeSpan.FromSeconds(i * 86400d / 2_000_000) - clock.Elapsed;
                    if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
                }
                int n = Expired + (i + offset) * 7919 % (Rows - Expired);
                long start = Stopwatch.GetTimestamp();
                bool ok = await PutAsync(clients[worker], 1 + n % 100, PathFor(n, i % 20 != 0, months),
                    Guid.NewGuid(), false, ct);
                times[i] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                Assert.True(ok);
            }
        }
        await Task.WhenAll(Enumerable.Range(0, clients.Count).Select(WorkerAsync));
        clock.Stop();
        Log($"workers={clients.Count} ops={count} seconds={clock.Elapsed.TotalSeconds:F3} rate={(count - 1) / clock.Elapsed.TotalSeconds:F1} new={Stats(times.Where((_, i) => i % 20 != 0).ToArray())} overwrite={Stats(times.Where((_, i) => i % 20 == 0).ToArray())}");
    }

    private static async Task RaceAsync(List<NpgsqlConnection> clients, NpgsqlConnection db, string catalog,
        int months, int round, CancellationToken ct)
    {
        string path = FormattableString.Invariant($"scope/{Epoch.AddMonths(months - 1):yyyyMMdd}/23/somedir/race{round}.bin");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = clients.Select(async client =>
        {
            Guid key = Guid.NewGuid();
            await gate.Task;
            bool won = await PutAsync(client, 1, path, key, true, ct);
            return (key, won);
        }).ToArray();
        gate.SetResult();
        var winner = Assert.Single(await Task.WhenAll(tasks), item => item.won);
        await using var cmd = new NpgsqlCommand($"""
            SELECT f.file_key,d.data FROM {catalog} f LEFT JOIN files_data d
            USING(tenant_id,file_key,data_period) WHERE f.tenant_id=1 AND f.path=$1
            """, db);
        cmd.Parameters.AddWithValue(path);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        Assert.True(await reader.ReadAsync(ct));
        Assert.Equal(winner.key, reader.GetGuid(0));
        Assert.Equal(winner.key.ToByteArray()[..4], reader.GetFieldValue<byte[]>(1));
        Assert.False(await reader.ReadAsync(ct));
    }
}
