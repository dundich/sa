using Npgsql;
using Sa.Data.PostgreSql;
using Sa.HybridFileStorage.Domain;
using Sa.HybridFileStorage.Postgres;
using System.Diagnostics;
using System.Globalization;

namespace Sa.HybridFileStorage.PostgresTests;

public sealed partial class IndexedCrashRecoveryTests
{
    [Theory(Explicit = true)]
    [InlineData("data", true, false)]
    [InlineData("data", false, false)]
    [InlineData("meta", true, false)]
    [InlineData("meta", false, false)]
    [InlineData("data", true, true)]
    [InlineData("data", false, true)]
    [InlineData("meta", true, true)]
    [InlineData("meta", false, true)]
    public Task SurvivorsResumeAfterOwnerKill(string kind, bool pending, bool beforeCommit)
        => RecoverAsync(kind, pending, beforeCommit ? Recovery.BeforeCommit : Recovery.BeforeDrop);

    private async Task<StorageResult> KillOwnerAsync(Race race, IPgDataSource db, IPgDataSource[] pools,
        bool beforeCommit, CancellationToken ct)
    {
        await using var connection = await db.OpenDbConnectionAsync(ct);
        await using var gate = new NpgsqlCommand("SELECT pg_advisory_lock(8101, 42)", connection);
        await gate.ExecuteNonQueryAsync(ct);
        var settings = race.Options with { CleanupInterval = TimeSpan.FromMilliseconds(200) };
        var survivors = pools.Select(pool => new ExpiryWorker(pool, settings, race.Clock, null)).ToArray();
        using var owner = StartOwner();
        try
        {
            await owner.StandardInput.WriteLineAsync(server.CurrentConnection);
            await owner.StandardInput.WriteLineAsync(race.Options.TableName);
            await owner.StandardInput.WriteLineAsync(race.Clock.Now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
            owner.StandardInput.Close();
            int pid = await WaitForOwnerAsync(owner, db, connection.ProcessID, ct);
            await Task.WhenAll(survivors.Select(worker => worker.SweepAsync(ct)));
            await Task.WhenAll(survivors.Select(worker => worker.StartAsync(ct)));
            Assert.Equal(beforeCommit, await db.ExecuteScalarTypedAsync<bool>("SELECT is_called FROM drop_attempts", cancellationToken: ct));
            using var during = new MemoryStream([3]);
            var latest = await race.Storage.UploadAsync(race.Path, during, ct);
            Assert.Equal(pid, await WaitForOwnerAsync(owner, db, connection.ProcessID, ct));

            // Only kill the child process. The server and all other workers stay up.
            owner.Kill();
            await owner.WaitForExitAsync(ct);
            Assert.NotEqual(0, owner.ExitCode);
            gate.CommandText = "SELECT pg_advisory_unlock(8101, 42)";
            Assert.True(Assert.IsType<bool>(await gate.ExecuteScalarAsync(ct)));

            // No manual sweep until a survivor's timer has committed the removal.
            while (!await db.ExecuteScalarTypedAsync<bool>($"""
                SELECT EXISTS(SELECT FROM committed_drops WHERE pid<>{pid})
                    AND NOT EXISTS(SELECT FROM pg_stat_activity WHERE pid={pid})
                """, cancellationToken: ct))
            {
                foreach (var worker in survivors) Assert.False(worker.ExecuteTask!.IsCompleted);
                await Task.Delay(20, ct);
            }
            await Task.WhenAll(survivors.Select(worker => worker.StopAsync(ct)));
            // Replay only after the automatic takeover. It must not issue another DROP.
            await Task.WhenAll(survivors.Select(worker => worker.SweepAsync(ct)));
            return latest;
        }
        finally
        {
            if (!owner.HasExited)
            {
                owner.Kill();
                await owner.WaitForExitAsync(TestToken);
            }
            await Task.WhenAll(survivors.Where(worker => worker.ExecuteTask is { IsCompleted: false })
                .Select(worker => worker.StopAsync(TestToken)));
            foreach (var worker in survivors) worker.Dispose();
        }
    }

    private static Process StartOwner()
    {
        var info = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardInput = true
        };
        info.ArgumentList.Add(typeof(IndexedCrashRecoveryTests).Assembly.Location);
        info.ArgumentList.Add("-explicit");
        info.ArgumentList.Add("only");
        info.ArgumentList.Add("-method");
        info.ArgumentList.Add(typeof(RetirementOwnerProcess).FullName + "." + nameof(RetirementOwnerProcess.RunOwner));
        info.Environment["SA_RETIREMENT_CHILD"] = "1";
        return Process.Start(info)!;
    }

    private static async Task<int> WaitForOwnerAsync(Process owner, IPgDataSource db, int blocker, CancellationToken ct)
    {
        while (!owner.HasExited)
        {
            int pid = await db.ExecuteScalarTypedAsync<int>($"""
                SELECT coalesce((SELECT a.pid FROM pg_stat_activity a
                    WHERE a.application_name='sa-retirement-owner' AND {blocker}=ANY(pg_blocking_pids(a.pid))
                    AND EXISTS(SELECT FROM pg_locks WHERE pid=a.pid AND locktype='advisory' AND granted)),0)
                """, cancellationToken: ct);
            if (pid != 0) return pid;
            await Task.Delay(20, ct);
        }
        throw new InvalidOperationException($"Owner exited before the barrier with code {owner.ExitCode}.");
    }
}

// Separate from the container fixture so the child cannot own or dispose the parent's server.
public sealed class RetirementOwnerProcess
{
    [Fact(Explicit = true)]
    public async Task RunOwner()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("SA_RETIREMENT_CHILD") == "1", "Child process only.");
        var ct = TestContext.Current.CancellationToken;
        var connection = new NpgsqlConnectionStringBuilder(await Console.In.ReadLineAsync(ct))
        {
            ApplicationName = "sa-retirement-owner"
        };
        var options = IndexedCrashRecoveryTests.Settings((await Console.In.ReadLineAsync(ct))!);
        var clock = new IndexedCrashRecoveryTests.Clock
        {
            Now = DateTimeOffset.FromUnixTimeSeconds(long.Parse((await Console.In.ReadLineAsync(ct))!, CultureInfo.InvariantCulture))
        };
        await using var db = IPgDataSource.Create(connection.ConnectionString);
        using var worker = new ExpiryWorker(db, options, clock, null);
        await worker.SweepAsync(ct);
    }
}
