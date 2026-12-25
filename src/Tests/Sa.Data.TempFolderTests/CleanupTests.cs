using Microsoft.Extensions.DependencyInjection;
using Sa.Data.TempFolder;
using Sa.Data.TempFolder.Cleanup;

namespace Sa.Data.TempFolderTests;

/// <summary>
/// Age-based cleanup: expired folders go (prefix-filtered at the top level, budget-capped,
/// oldest-first), fresh ones and loose root files stay — including the nested rule: a fresh
/// top-level folder is descended into and its expired inner folders are selected, while an
/// expired top-level folder goes wholesale. Read-only instances do nothing, and a code-override
/// strategy wins over the enum.
/// </summary>
public sealed class CleanupTests : IDisposable
{
    private const string Key = "cleanup";
    private readonly string _root = TestTemp.NewRoot();

    public void Dispose() => TestTemp.TryDelete(_root);

    private ServiceProvider Build(Action<ITempFolderBuilder>? configure = null, Action<TempFolderOptions>? options = null)
    {
        var services = new ServiceCollection();
        services.AddSaTempFolder(Key, builder =>
        {
            configure?.Invoke(builder);
            builder.Options(ob => ob.Configure(o =>
            {
                o.RootPath = _root;
                options?.Invoke(o);
            }));
        });
        return services.BuildServiceProvider();
    }

    private ITempFolder Resolve(ServiceProvider provider)
        => provider.GetRequiredKeyedService<ITempFolder>(Key);

    private string MakeSubfolder(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public async Task Cleanup_DeletesExpiredKeepsFreshAndLooseFiles()
    {
        using var provider = Build();
        var folder = Resolve(provider);

        var expired = MakeSubfolder("expired");
        TestTemp.MakeExpired(expired);
        var fresh = MakeSubfolder("fresh");
        var loose = Path.Combine(_root, "loose.txt");
        File.WriteAllText(loose, "old");
        File.SetLastWriteTimeUtc(loose, DateTime.UtcNow.AddHours(-48));

        var removed = await folder.CleanupExpiredAsync(TestTemp.Token);

        Assert.Equal(1, removed);
        Assert.False(Directory.Exists(expired));
        Assert.True(Directory.Exists(fresh));
        Assert.True(File.Exists(loose)); // files directly in the root are out of scope
    }

    [Fact]
    public async Task Cleanup_OnlyConsidersFoldersWithThePrefix()
    {
        using var provider = Build(options: o => o.FolderPrefix = "p_");
        var folder = Resolve(provider);

        var prefixed = MakeSubfolder("p_old");
        TestTemp.MakeExpired(prefixed);
        var other = MakeSubfolder("other_old");
        TestTemp.MakeExpired(other);

        var removed = await folder.CleanupExpiredAsync(TestTemp.Token);

        Assert.Equal(1, removed);
        Assert.False(Directory.Exists(prefixed));
        Assert.True(Directory.Exists(other)); // expired, but the prefix filter excludes it
    }

    [Fact]
    public async Task Cleanup_RespectsThePerPassBudget_AndTakesTheOldestFirst()
    {
        using var provider = Build(options: o => o.MaxFoldersPerPass = 2);
        var folder = Resolve(provider);

        var oldest = MakeSubfolder("e1_oldest");
        TestTemp.MakeExpired(oldest, TimeSpan.FromHours(72));
        var middle = MakeSubfolder("e2_middle");
        TestTemp.MakeExpired(middle, TimeSpan.FromHours(71));
        var youngest = MakeSubfolder("e3_youngest");
        TestTemp.MakeExpired(youngest, TimeSpan.FromHours(70));

        var removed = await folder.CleanupExpiredAsync(TestTemp.Token);

        Assert.Equal(2, removed);
        Assert.False(Directory.Exists(oldest));
        Assert.False(Directory.Exists(middle));
        Assert.True(Directory.Exists(youngest)); // over budget — the freshest expired one waits
    }

    [Fact]
    public async Task Cleanup_AgeSourceCreationTime_AgesFromCreationNotFromWriteTime()
    {
        // The same folder judged by two clocks: backdating the write time must not expire it
        // under AgeSource=CreationTime.
        using var provider = Build(options: o => o.AgeSource = TempFolderAgeSource.CreationTime);
        var folder = Resolve(provider);

        var dir = MakeSubfolder("forged");
        TestTemp.MakeExpired(dir); // backdates the write time only

        // Portable caveat: on platforms where .NET maps Directory.GetCreationTimeUtc onto the
        // write time (some Linux setups without a usable statx birth time), the two age sources
        // are physically indistinguishable on that machine — then the case cannot be tested at all.
        if (Directory.GetCreationTimeUtc(dir) == Directory.GetLastWriteTimeUtc(dir))
        {
            Assert.Skip(
                "This platform maps creation time onto the write time; AgeSource=CreationTime cannot be distinguished.");
        }

        var removed = await folder.CleanupExpiredAsync(TestTemp.Token);

        // A real creation time exists, so the forged write time is ignored: the folder is not
        // expired and survives the pass.
        Assert.Equal(0, removed);
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public async Task Cleanup_AgeSourceLastWriteTime_ExpiresBackdatedFolders()
    {
        using var provider = Build(options: o => o.AgeSource = TempFolderAgeSource.LastWriteTime);
        var folder = Resolve(provider);

        var dir = MakeSubfolder("backdated");
        TestTemp.MakeExpired(dir);

        var removed = await folder.CleanupExpiredAsync(TestTemp.Token);

        Assert.Equal(1, removed);
        Assert.False(Directory.Exists(dir));
    }

    [Fact]
    public async Task Cleanup_MaxAgeIsHonoured()
    {
        using var provider = Build(options: o => o.MaxAge = TimeSpan.FromHours(1));
        var folder = Resolve(provider);

        var tooOld = MakeSubfolder("three_hours");
        TestTemp.MakeExpired(tooOld, TimeSpan.FromHours(3));
        var young = MakeSubfolder("ten_minutes");
        TestTemp.MakeExpired(young, TimeSpan.FromMinutes(10));

        var removed = await folder.CleanupExpiredAsync(TestTemp.Token);

        Assert.Equal(1, removed);
        Assert.False(Directory.Exists(tooOld));
        Assert.True(Directory.Exists(young));
    }

    [Fact]
    public async Task Cleanup_ReadOnlyInstance_DoesNothing()
    {
        using var provider = Build(options: o => o.ReadOnly = true);
        var folder = Resolve(provider);

        var expired = MakeSubfolder("expired");
        TestTemp.MakeExpired(expired);

        var removed = await folder.CleanupExpiredAsync(TestTemp.Token);

        Assert.Equal(0, removed);
        Assert.True(Directory.Exists(expired));
    }

    [Fact]
    public async Task Cleanup_PreCancelledCallerToken_ThrowsBeforeDeleting()
    {
        using var provider = Build();
        var folder = Resolve(provider);

        var expired = MakeSubfolder("expired");
        TestTemp.MakeExpired(expired);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // A pass cancelled by its own caller propagates (unlike an activity interrupt, which
        // returns the partial count): the caller must know its cleanup did not run.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => folder.CleanupExpiredAsync(cts.Token).AsTask());

        Assert.True(Directory.Exists(expired));
    }

    // ---------- nested descent: "если внешняя не подходит" ----------

    [Fact]
    public async Task Cleanup_ExpiredNestedInsideAFreshTopLevel_Goes()
    {
        // The date-hierarchy case: the year container is fresh (it keeps gaining months), but a
        // month inside it has been untouched for ages — the outer folder does not fit the age
        // criterion, so the strategy descends and the inner one goes.
        using var provider = Build(options: o => o.FolderPrefix = "y_");
        var folder = Resolve(provider);

        var year = MakeSubfolder("y_2030");
        var oldMonth = Path.Combine(year, "01");
        Directory.CreateDirectory(oldMonth);
        var freshMonth = Path.Combine(year, "06");
        Directory.CreateDirectory(freshMonth);
        TestTemp.MakeExpired(oldMonth); // только месяц; год остаётся свежим

        var removed = await folder.CleanupExpiredAsync(TestTemp.Token);

        Assert.Equal(1, removed);
        Assert.False(Directory.Exists(oldMonth));
        Assert.True(Directory.Exists(year));
        Assert.True(Directory.Exists(freshMonth));
    }

    [Fact]
    public async Task Cleanup_DescendsThroughSeveralFreshLevels()
    {
        using var provider = Build(options: o => o.FolderPrefix = "y_");
        var folder = Resolve(provider);

        var year = MakeSubfolder("y_2030");
        var month = Path.Combine(year, "06");
        Directory.CreateDirectory(month);
        var oldDay = Path.Combine(month, "01");
        Directory.CreateDirectory(oldDay);
        var freshDay = Path.Combine(month, "15");
        Directory.CreateDirectory(freshDay);
        TestTemp.MakeExpired(oldDay);

        var removed = await folder.CleanupExpiredAsync(TestTemp.Token);

        Assert.Equal(1, removed);
        Assert.False(Directory.Exists(oldDay));
        Assert.True(Directory.Exists(freshDay));
        Assert.True(Directory.Exists(month));
        Assert.True(Directory.Exists(year));
    }

    [Fact]
    public async Task Cleanup_ExpiredTopLevel_GoesWholesaleWithItsFreshChildren()
    {
        // The other half of the rule: when the outer folder DOES fit, it is deleted whole —
        // a fresher child inside it is not spared (and is never considered on its own).
        using var provider = Build();
        var folder = Resolve(provider);

        var top = MakeSubfolder("y_old");
        var freshChild = Path.Combine(top, "fresh_child");
        Directory.CreateDirectory(freshChild);
        TestTemp.MakeExpired(top); // только топ

        var removed = await folder.CleanupExpiredAsync(TestTemp.Token);

        Assert.Equal(1, removed);
        Assert.False(Directory.Exists(top));
        Assert.False(Directory.Exists(freshChild)); // ушёл вместе с родителем
    }

    [Fact]
    public async Task Cleanup_DoesNotDescendIntoANonPrefixedTopLevel()
    {
        // The prefix defines this instance's scope: a foreign top-level folder is skipped
        // entirely — its expired children are none of this instance's business either.
        using var provider = Build(options: o => o.FolderPrefix = "p_");
        var folder = Resolve(provider);

        var foreign = MakeSubfolder("other");
        var foreignOld = Path.Combine(foreign, "inner_old");
        Directory.CreateDirectory(foreignOld);
        TestTemp.MakeExpired(foreignOld);
        var mine = MakeSubfolder("p_new");

        var removed = await folder.CleanupExpiredAsync(TestTemp.Token);

        Assert.Equal(0, removed);
        Assert.True(Directory.Exists(foreign));
        Assert.True(Directory.Exists(foreignOld));
        Assert.True(Directory.Exists(mine));
    }

    [Fact]
    public async Task Cleanup_FreshNestedHierarchy_IsUntouched()
    {
        using var provider = Build();
        var folder = Resolve(provider);

        var top = MakeSubfolder("fresh_top");
        var mid = Path.Combine(top, "fresh_mid");
        Directory.CreateDirectory(mid);
        var deep = Path.Combine(mid, "fresh_deep");
        Directory.CreateDirectory(deep);

        var removed = await folder.CleanupExpiredAsync(TestTemp.Token);

        Assert.Equal(0, removed);
        Assert.True(Directory.Exists(deep));
    }

    [Fact]
    public async Task Cleanup_CodeOverrideStrategy_WinsOverTheEnum()
    {
        // The enum says AgeBased, the code says "delete everything": the override must win —
        // even folders that are seconds old go.
        using var provider = Build(configure: b => b.UseCleanupStrategy<DeleteEverythingStrategy>());
        var folder = Resolve(provider);

        var first = MakeSubfolder("f1");
        var second = MakeSubfolder("f2");

        var removed = await folder.CleanupExpiredAsync(TestTemp.Token);

        Assert.Equal(2, removed);
        Assert.False(Directory.Exists(first));
        Assert.False(Directory.Exists(second));
    }

    [Fact]
    public async Task Cleanup_StrategyReturningAnEscapingPath_IsSkippedNotDeleted()
    {
        using var provider = Build(configure: b => b.UseCleanupStrategy<EscapingStrategy>());
        var folder = Resolve(provider);

        var inside = MakeSubfolder("inside");

        // The sibling the hostile strategy aims at: without the guard, its "../<name>" candidate
        // would normalise straight onto this directory and delete it.
        var outside = Path.Combine(TestValue.Required(Path.GetDirectoryName(_root)), "victim_" + Path.GetRandomFileName());
        Directory.CreateDirectory(outside);
        EscapingStrategy.TargetName = Path.GetFileName(outside);

        try
        {
            var removed = await folder.CleanupExpiredAsync(TestTemp.Token);

            // The legitimate candidate goes, the escaping one is skipped (and logged):
            // nothing outside the root is ever touched.
            Assert.Equal(1, removed);
            Assert.False(Directory.Exists(inside));
            Assert.True(Directory.Exists(outside));
        }
        finally
        {
            TestTemp.TryDelete(outside);
        }
    }

    [Fact]
    public async Task Cleanup_VanishedCandidate_IsNotCountedAsDeleted()
    {
        // The strategy points at a folder that is not there: nothing is deleted, so the pass must
        // report 0 — a phantom "deleted" would inflate the metrics and the log line.
        using var provider = Build(configure: b => b.UseCleanupStrategy<PhantomPathStrategy>());
        var folder = Resolve(provider);

        Assert.Equal(0, await folder.CleanupExpiredAsync(TestTemp.Token));
    }

    [Fact]
    public async Task Cleanup_Disabled_DeletesNothing()
    {
        // The flag is about deletion only: an expired folder survives, and the pass reports 0
        // without touching the disk.
        using var provider = Build(options: o => o.CleanupEnabled = false);
        var folder = Resolve(provider);

        var expired = MakeSubfolder("expired");
        TestTemp.MakeExpired(expired);

        var removed = await folder.CleanupExpiredAsync(TestTemp.Token);

        Assert.Equal(0, removed);
        Assert.True(Directory.Exists(expired), "a cleanup-disabled instance must never delete");
    }

    [Fact]
    public async Task Cleanup_Disabled_IgnoresACodeOverrideStrategyToo()
    {
        // Even a strategy that asks for everything gets nothing while the cleanup is off.
        using var provider = Build(
            configure: b => b.UseCleanupStrategy<DeleteEverythingStrategy>(),
            options: o => o.CleanupEnabled = false);
        var folder = Resolve(provider);

        var dir = MakeSubfolder("gone");

        var removed = await folder.CleanupExpiredAsync(TestTemp.Token);

        Assert.Equal(0, removed);
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public async Task Cleanup_CustomStrategyOverTheBudget_IsTruncatedByTheInstance()
    {
        // The strategy ignores the budget and asks for everything: the instance owns the cap, so a
        // custom strategy can never make one pass unbounded.
        using var provider = Build(
            configure: b => b.UseCleanupStrategy<DeleteEverythingStrategy>(),
            options: o => o.MaxFoldersPerPass = 2);
        var folder = Resolve(provider);

        for (var i = 0; i < 5; i++)
        {
            MakeSubfolder($"f{i}");
        }

        var removed = await folder.CleanupExpiredAsync(TestTemp.Token);

        Assert.Equal(2, removed);
        Assert.Equal(3, Directory.GetDirectories(_root).Length);
    }

    [Fact]
    public async Task Cleanup_PrefixMatch_FollowsThePlatformCaseRule()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Only Windows compares folder names case-insensitively by default.");
        }

        using var provider = Build(options: o => o.FolderPrefix = "p_");
        var folder = Resolve(provider);

        var differentlyCased = MakeSubfolder("P_OLD");
        TestTemp.MakeExpired(differentlyCased);

        Assert.Equal(1, await folder.CleanupExpiredAsync(TestTemp.Token));
        Assert.False(Directory.Exists(differentlyCased));
    }

    [Fact]
    public async Task Cleanup_StrategyThrows_PassIsSkippedWithoutCrash()
    {
        // A buggy strategy must cost one pass, not the process: the failure is logged and the
        // pass reports 0 — nothing is deleted, nothing propagates.
        using var provider = Build(configure: b => b.UseCleanupStrategy<ThrowingStrategy>());
        var folder = Resolve(provider);

        var expired = MakeSubfolder("expired");
        TestTemp.MakeExpired(expired);

        Assert.Equal(0, await folder.CleanupExpiredAsync(TestTemp.Token));
        Assert.True(Directory.Exists(expired));
    }

    [Fact]
    public async Task Cleanup_StrategyThrowsOperationCanceled_EndsThePassQuietly()
    {
        // Current contract: an OperationCanceledException out of the selection is treated like an
        // interrupt of the pass (the instance cannot tell a strategy's own cancellation from the
        // one an arriving write raises) — 0, nothing deleted, no crash. A caller cancellation is
        // different and does propagate: see Cleanup_PreCancelledCallerToken_ThrowsBeforeDeleting.
        using var provider = Build(configure: b => b.UseCleanupStrategy<CancellingStrategy>());
        var folder = Resolve(provider);

        var expired = MakeSubfolder("expired");
        TestTemp.MakeExpired(expired);

        Assert.Equal(0, await folder.CleanupExpiredAsync(TestTemp.Token));
        Assert.True(Directory.Exists(expired));
    }

    [Fact]
    public async Task Cleanup_DescentStopsAtMaxSearchDepth()
    {
        using var provider = Build();
        var folder = Resolve(provider);

        // Top-level folder is depth 0. A folder at depth MaxSearchDepth is still reached (its
        // parent at depth-1 descends into it), one level deeper is not.
        var reachable = MakeFreshChain("reachable", AgeBasedCleanupStrategy.MaxSearchDepth - 1);
        var selected = Path.Combine(reachable, "expired");
        Directory.CreateDirectory(selected);
        TestTemp.MakeExpired(selected);

        var unreachable = MakeFreshChain("unreachable", AgeBasedCleanupStrategy.MaxSearchDepth);
        var skipped = Path.Combine(unreachable, "expired");
        Directory.CreateDirectory(skipped);
        TestTemp.MakeExpired(skipped);

        var removed = await folder.CleanupExpiredAsync(TestTemp.Token);

        Assert.Equal(1, removed);
        Assert.False(Directory.Exists(selected));  // at the cap — inspected and taken
        Assert.True(Directory.Exists(skipped));    // beyond the cap — never inspected
        Assert.True(Directory.Exists(unreachable));
    }

    /// <summary>Creates <c>root/top</c> plus <paramref name="extraLevels"/> fresh nested folders and returns the deepest.</summary>
    private string MakeFreshChain(string top, int extraLevels)
    {
        var path = MakeSubfolder(top);

        for (var i = 0; i < extraLevels; i++)
        {
            path = Path.Combine(path, $"d{i}");
            Directory.CreateDirectory(path);
        }

        return path;
    }

    /// <summary>Code-override sample: no age filter at all — everything top-level goes.</summary>
    private sealed class DeleteEverythingStrategy : ICleanupStrategy
    {
        public IReadOnlyList<string> SelectForDeletion(CleanupContext context)
            => [.. Directory.EnumerateDirectories(context.RootPath)];
    }

    /// <summary>A hostile/buggy strategy trying to walk out of the root.</summary>
    private sealed class EscapingStrategy : ICleanupStrategy
    {
        /// <summary>Name of the sibling directory outside the root the strategy aims at.</summary>
        public static string? TargetName { get; set; }

        public IReadOnlyList<string> SelectForDeletion(CleanupContext context)
        {
            // One legitimate candidate and one that normalises outside the root.
            var escape = Path.Combine(context.RootPath, "..", TargetName ?? "victim");
            return [Path.Combine(context.RootPath, "inside"), escape];
        }
    }

    /// <summary>Code-override sample: points at a folder that was never there.</summary>
    private sealed class PhantomPathStrategy : ICleanupStrategy
    {
        public IReadOnlyList<string> SelectForDeletion(CleanupContext context)
            => [Path.Combine(context.RootPath, "never_existed")];
    }

    /// <summary>A buggy strategy: selection itself blows up.</summary>
    private sealed class ThrowingStrategy : ICleanupStrategy
    {
        public IReadOnlyList<string> SelectForDeletion(CleanupContext context)
            => throw new InvalidOperationException("strategy boom");
    }

    /// <summary>A strategy that honours the pass token by throwing from selection.</summary>
    private sealed class CancellingStrategy : ICleanupStrategy
    {
        public IReadOnlyList<string> SelectForDeletion(CleanupContext context)
            => throw new OperationCanceledException(context.Options.RootPath);
    }

    [Fact]
    public async Task Cleanup_RejectsRootAndAliases_ButDeletesValidChild()
    {
        using var provider = Build(b => b.UseCleanupStrategy<RootStrategy>());
        var keep = MakeSubfolder("keep");
        var victim = MakeSubfolder("victim");

        Assert.Equal(1, await Resolve(provider).CleanupExpiredAsync(TestTemp.Token));
        Assert.True(Directory.Exists(keep));
        Assert.False(Directory.Exists(victim));
    }

    private sealed class RootStrategy : ICleanupStrategy
    {
        public IReadOnlyList<string> SelectForDeletion(CleanupContext context)
            => [context.RootPath, Path.Combine(context.RootPath, "keep", ".."),
                Path.Combine(context.RootPath, "victim")];
    }

    [Fact]
    public async Task Cleanup_RejectsCandidateThroughDirectoryLink()
    {
        using var provider = Build(b => b.UseCleanupStrategy<LinkStrategy>());
        var outside = TestTemp.NewRoot();
        try
        {
            var keep = Directory.CreateDirectory(Path.Combine(outside, "keep")).FullName;
            TestTemp.CreateDirectoryLink(Path.Combine(_root, "link"), outside);
            var victim = MakeSubfolder("victim");

            Assert.Equal(1, await Resolve(provider).CleanupExpiredAsync(TestTemp.Token));
            Assert.True(Directory.Exists(keep));
            Assert.False(Directory.Exists(victim));
        }
        finally
        {
            TestTemp.TryDelete(outside);
        }
    }

    private sealed class LinkStrategy : ICleanupStrategy
    {
        public IReadOnlyList<string> SelectForDeletion(CleanupContext context)
            => [Path.Combine(context.RootPath, "link", "keep"), Path.Combine(context.RootPath, "victim")];
    }

    [Fact]
    public async Task Cleanup_PreCancelledEmptyRoot_PreservesCallerToken()
    {
        using var provider = Build();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Resolve(provider).CleanupExpiredAsync(cts.Token).AsTask());
        Assert.Equal(cts.Token, error.CancellationToken);
    }

    [Fact]
    public async Task Cleanup_CancelledByVolumeCallback_PropagatesEvenWithDeletionDisabled()
    {
        using var cts = new CancellationTokenSource();
        using var provider = Build(options: o =>
        {
            o.CleanupEnabled = false;
            o.TrackVolume = true;
            o.MaxTotalSize = 1;
            o.OnVolumeExceeded = _ => cts.Cancel();
        });
        await File.WriteAllTextAsync(Path.Combine(_root, "data"), "large", TestTemp.Token);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Resolve(provider).CleanupExpiredAsync(cts.Token).AsTask());
        Assert.Equal(cts.Token, error.CancellationToken);
    }
}
