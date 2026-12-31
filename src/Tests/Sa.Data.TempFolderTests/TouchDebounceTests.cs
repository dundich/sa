using Microsoft.Extensions.DependencyInjection;
using Sa.Data.TempFolder;

namespace Sa.Data.TempFolderTests;

/// <summary>
/// Debounced activation: a write or successful read refreshes the top-level folder's activity
/// marker immediately and coalesces later accesses into a trailing refresh. Virtual clock — no sleeping.
/// </summary>
public sealed class TouchDebounceTests : IDisposable
{
    private static readonly DateTimeOffset Base = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly string _root = TestTemp.NewRoot();
    private readonly ManualTimeProvider _clock = new(Base);

    public void Dispose() => TestTemp.TryDelete(_root);

    private ServiceProvider Build(Action<TempFolderOptions>? options = null)
    {
        var services = new ServiceCollection();

        // Registered before AddSaTempFolder: its TryAddSingleton(TimeProvider.System) then
        // leaves the manual clock in place for the debouncer (and everything else).
        services.AddSingleton<TimeProvider>(_clock);

        services.AddSaTempFolder("debounce", b => b.Options(ob => ob.Configure(o =>
        {
            o.RootPath = _root;
            options?.Invoke(o);
        })));
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Write_TouchesImmediatelyAndAfterTheDebounce()
    {
        using var provider = Build();
        var folder = provider.GetRequiredKeyedService<ITempFolder>("debounce");

        // foo/sub pre-exists; foo's marker is backdated. Writing a file into foo/sub changes
        // foo/sub's own mtime (the file system does that itself) but leaves foo — the top-level
        // folder the cleanup ages — alone until the marker walk.
        var foo = Path.Combine(_root, "foo");
        Directory.CreateDirectory(Path.Combine(foo, "sub"));
        var stale = Base.AddHours(-1).UtcDateTime;
        Directory.SetLastWriteTimeUtc(foo, stale);

        await folder.WriteAsync(
            new MemoryStream("x"u8.ToArray()), Path.Combine("foo", "sub", "f.txt"), TestTemp.Token);

        Assert.Equal(Base.UtcDateTime, Directory.GetLastWriteTimeUtc(foo));

        _clock.Advance(TimeSpan.FromSeconds(5)); // TouchDebounce default

        Assert.Equal(Base.AddSeconds(5).UtcDateTime, Directory.GetLastWriteTimeUtc(foo));
    }

    [Fact]
    public async Task BurstOfWrites_CoalescesSubsequentTouches()
    {
        using var provider = Build();
        var folder = provider.GetRequiredKeyedService<ITempFolder>("debounce");

        var foo = Path.Combine(_root, "foo");
        Directory.CreateDirectory(Path.Combine(foo, "sub"));
        var stale = Base.AddHours(-1).UtcDateTime;
        Directory.SetLastWriteTimeUtc(foo, stale);

        // Write #1 arms the timer for t=5s.
        await folder.WriteAsync(
            new MemoryStream("x"u8.ToArray()), Path.Combine("foo", "sub", "a.txt"), TestTemp.Token);

        _clock.Advance(TimeSpan.FromSeconds(2));

        // Write #2 at t=2s re-arms: the touch moves to t=7s.
        await folder.WriteAsync(
            new MemoryStream("x"u8.ToArray()), Path.Combine("foo", "sub", "b.txt"), TestTemp.Token);

        _clock.Advance(TimeSpan.FromSeconds(4)); // t=6s — still inside the window

        Assert.Equal(Base.UtcDateTime, Directory.GetLastWriteTimeUtc(foo)); // coalesced, not touched at t=5s

        _clock.Advance(TimeSpan.FromSeconds(1)); // t=7s — the re-armed timer fires

        Assert.Equal(Base.AddSeconds(7).UtcDateTime, Directory.GetLastWriteTimeUtc(foo));
    }

    [Fact]
    public async Task Write_TouchesTheFileDirectoryAndEveryAncestor()
    {
        using var provider = Build();
        var folder = provider.GetRequiredKeyedService<ITempFolder>("debounce");

        // The nested-cleanup contract: after the debounce, the written file's own directory and
        // every ancestor up to the root carry the fresh marker — the levels a nested age
        // criterion judges. Overwrites alone never move a directory's mtime, so the chain touch
        // is what keeps an active hierarchy alive at every level.
        var a = Path.Combine(_root, "a");
        Directory.CreateDirectory(Path.Combine(a, "b", "c"));
        var stale = Base.AddHours(-1).UtcDateTime;
        Directory.SetLastWriteTimeUtc(a, stale);
        Directory.SetLastWriteTimeUtc(Path.Combine(a, "b"), stale);

        await folder.WriteAsync(
            new MemoryStream("x"u8.ToArray()), Path.Combine("a", "b", "c", "f.txt"), TestTemp.Token);

        // The first touch protects every ancestor even if the process exits now.
        Assert.Equal(Base.UtcDateTime, Directory.GetLastWriteTimeUtc(a));
        Assert.Equal(Base.UtcDateTime, Directory.GetLastWriteTimeUtc(Path.Combine(a, "b")));

        _clock.Advance(TimeSpan.FromSeconds(5));

        var expected = Base.AddSeconds(5).UtcDateTime;
        Assert.Equal(expected, Directory.GetLastWriteTimeUtc(Path.Combine(a, "b", "c")));
        Assert.Equal(expected, Directory.GetLastWriteTimeUtc(Path.Combine(a, "b")));
        Assert.Equal(expected, Directory.GetLastWriteTimeUtc(a));
        Assert.NotEqual(expected, Directory.GetLastWriteTimeUtc(_root)); // корень не трогаем
    }

    [Fact]
    public async Task FileWrittenDirectlyInTheRoot_NeedsNoTopLevelTouch()
    {
        using var provider = Build();
        var folder = provider.GetRequiredKeyedService<ITempFolder>("debounce");

        await folder.WriteAsync(new MemoryStream("x"u8.ToArray()), "loose.txt", TestTemp.Token);

        // No top-level folder is involved; nothing to schedule — the clock has no armed timers
        // beyond what the write itself created (none).
        Assert.Equal(0, _clock.ArmedCount);
        Assert.True(File.Exists(Path.Combine(_root, "loose.txt")));
    }

    [Fact]
    public async Task Read_TouchesTheFileDirectoryAndEveryAncestor()
    {
        using var provider = Build();
        var folder = provider.GetRequiredKeyedService<ITempFolder>("debounce");

        // A read is activity too: a folder that is only ever read from keeps its marker fresh at
        // every level the nested cleanup ages, exactly like a written-to folder.
        var a = Path.Combine(_root, "a");
        Directory.CreateDirectory(Path.Combine(a, "b", "c"));
        File.WriteAllText(Path.Combine(a, "b", "c", "f.txt"), "content");

        var stale = Base.AddHours(-1).UtcDateTime;
        Directory.SetLastWriteTimeUtc(a, stale);
        Directory.SetLastWriteTimeUtc(Path.Combine(a, "b"), stale);

        var read = await folder.ReadAsync(
            Path.Combine("a", "b", "c", "f.txt"),
            async (stream, ct) => await stream.CopyToAsync(Stream.Null, ct),
            TestTemp.Token);

        Assert.True(read);
        Assert.Equal(Base.UtcDateTime, Directory.GetLastWriteTimeUtc(a));
        Assert.Equal(Base.UtcDateTime, Directory.GetLastWriteTimeUtc(Path.Combine(a, "b")));

        _clock.Advance(TimeSpan.FromSeconds(5));

        var expected = Base.AddSeconds(5).UtcDateTime;
        Assert.Equal(expected, Directory.GetLastWriteTimeUtc(Path.Combine(a, "b", "c")));
        Assert.Equal(expected, Directory.GetLastWriteTimeUtc(Path.Combine(a, "b")));
        Assert.Equal(expected, Directory.GetLastWriteTimeUtc(a));
        Assert.NotEqual(expected, Directory.GetLastWriteTimeUtc(_root)); // корень не трогаем
    }

    [Fact]
    public async Task ReadOfMissingFile_SchedulesNoTouch()
    {
        using var provider = Build();
        var folder = provider.GetRequiredKeyedService<ITempFolder>("debounce");

        Directory.CreateDirectory(Path.Combine(_root, "foo"));

        var read = await folder.ReadAsync(
            Path.Combine("foo", "missing.txt"),
            (_, _) => throw new InvalidOperationException("callback must not run for a missing file"),
            TestTemp.Token);

        // Nothing was handed to the callback and no marker walk was armed — a vanished file is
        // not activity.
        Assert.False(read);
        Assert.Equal(0, _clock.ArmedCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_ProtectsDeepWriteBeforeTimerFires(bool disposeFirst)
    {
        using var provider = Build();
        var folder = provider.GetRequiredKeyedService<ITempFolder>("debounce");
        var top = Path.Combine(_root, "old");
        Directory.CreateDirectory(Path.Combine(top, "sub"));
        Directory.SetLastWriteTimeUtc(top, Base.AddDays(-3).UtcDateTime);
        var file = await folder.WriteAsync(Stream.Null, "old/sub/new", TestTemp.Token);
        if (disposeFirst) provider.Dispose();

        using var restarted = Build();
        var other = restarted.GetRequiredKeyedService<ITempFolder>("debounce");
        Assert.Equal(0, await other.CleanupExpiredAsync(TestTemp.Token));
        Assert.True(File.Exists(file.AbsolutePath));
    }

    [Fact]
    public async Task Dispose_FlushesLatestAccessAndStopsTimer()
    {
        using var provider = Build();
        var folder = provider.GetRequiredKeyedService<ITempFolder>("debounce");
        var file = await folder.WriteAsync(Stream.Null, "old/sub/a", TestTemp.Token);
        _clock.Advance(TimeSpan.FromSeconds(2));
        Assert.True(await folder.ReadAsync(file.AbsolutePath, static (_, _) => Task.CompletedTask, TestTemp.Token));
        var top = Path.Combine(_root, "old");
        Assert.Equal(Base.UtcDateTime, Directory.GetLastWriteTimeUtc(top));
        folder.Dispose();
        Assert.Equal(0, _clock.ArmedCount);
        _clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(Base.AddSeconds(2).UtcDateTime, Directory.GetLastWriteTimeUtc(top));
    }

    [Fact]
    public async Task WriteFinishingAfterDispose_StillRefreshesParents()
    {
        using var provider = Build();
        var folder = provider.GetRequiredKeyedService<ITempFolder>("debounce");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var source = new GatedStream([1], entered, release.Task);
        var write = folder.WriteAsync(source, "old/sub/a", TestTemp.Token).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestTemp.Token);
        folder.Dispose();
        release.SetResult();
        await write;
        Assert.Equal(Base.UtcDateTime, Directory.GetLastWriteTimeUtc(Path.Combine(_root, "old")));
        Assert.Equal(0, _clock.ArmedCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateSubfolder_RefreshesOldAncestors(bool exists)
    {
        using var provider = Build();
        var folder = provider.GetRequiredKeyedService<ITempFolder>("debounce");
        var top = Path.Combine(_root, "old");
        Directory.CreateDirectory(Path.Combine(top, exists ? "mid/new" : "mid"));
        Directory.SetLastWriteTimeUtc(top, Base.AddDays(-3).UtcDateTime);
        var child = folder.CreateSubfolder("old/mid/new");
        Assert.Equal(Base.UtcDateTime, Directory.GetLastWriteTimeUtc(top));
        Assert.Equal(0, await folder.CleanupExpiredAsync(TestTemp.Token));
        Assert.True(Directory.Exists(child));
    }

    [Fact]
    public void CreateSubfolder_CreationAgeDoesNotScheduleARefresh()
    {
        using var provider = Build(o => o.AgeSource = TempFolderAgeSource.CreationTime);
        var folder = provider.GetRequiredKeyedService<ITempFolder>("debounce");
        folder.CreateSubfolder("old/mid/new");
        Assert.Equal(0, _clock.ArmedCount);
    }

    [Fact]
    public async Task BrokenTimer_DoesNotFailPublishedWriteCopyOrMove()
    {
        using var provider = new ServiceCollection()
            .AddSingleton<TimeProvider>(new BrokenTimerProvider())
            .AddSaTempFolder("broken", b => b.Defaults(o => o.RootPath = _root))
            .BuildServiceProvider();
        var folder = Assert.IsAssignableFrom<ITempFolderTransfers>(provider.GetRequiredKeyedService<ITempFolder>("broken"));
        var first = await folder.WriteAsync(Stream.Null, "a/sub/first", TestTemp.Token);
        var second = await folder.CreateNewAsync(Stream.Null, "a/sub/second", TestTemp.Token);
        var copy = await folder.TransferAsync(first.RelativePath, folder, "b/sub/copy", new(), TestTemp.Token);
        var moved = await folder.TransferAsync(second.RelativePath, folder, "c/sub/moved",
            new() { Mode = FileTransferMode.Move }, TestTemp.Token);
        Assert.True(File.Exists(first.AbsolutePath));
        Assert.False(File.Exists(second.AbsolutePath));
        Assert.True(File.Exists(copy.AbsolutePath));
        Assert.True(File.Exists(moved.AbsolutePath));
        foreach (var name in new[] { "a", "b", "c" })
            Assert.Equal(Base.UtcDateTime, Directory.GetLastWriteTimeUtc(Path.Combine(_root, name)));
    }

    private sealed class BrokenTimerProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Base;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => throw new InvalidOperationException("Timer unavailable");
    }

    [Fact]
    public async Task ZeroDebounce_TouchesImmediatelyWithoutATimer()
    {
        // TouchDebounce = 0 is the "no coalescing, touch now" branch: the walk runs synchronously
        // under the write's own lease, so no timer is ever armed.
        using var provider = Build(o => o.TouchDebounce = TimeSpan.Zero);
        var folder = provider.GetRequiredKeyedService<ITempFolder>("debounce");

        var foo = Path.Combine(_root, "foo");
        Directory.CreateDirectory(foo);
        Directory.SetLastWriteTimeUtc(foo, Base.AddHours(-1).UtcDateTime);

        await folder.WriteAsync(
            new MemoryStream("x"u8.ToArray()), Path.Combine("foo", "f.txt"), TestTemp.Token);

        Assert.Equal(0, _clock.ArmedCount);
        Assert.Equal(Base.UtcDateTime, Directory.GetLastWriteTimeUtc(foo));
    }

    [Fact]
    public void DisposedDebouncer_HasNoPendingWithin()
    {
        using var gate = new CleanupGate();
        var debouncer = new TouchDebouncer(gate, _root, TimeSpan.FromSeconds(5), _clock);
        var folder = Path.Combine(_root, "foo");
        Directory.CreateDirectory(folder);

        debouncer.Request(folder);
        Assert.True(debouncer.HasPendingWithin(folder));

        debouncer.Dispose();

        // Nothing may stay "pending" forever after the instance is gone — a pass that outlives
        // it must not keep skipping the folder.
        Assert.False(debouncer.HasPendingWithin(folder));
        Assert.Equal(0, _clock.ArmedCount);
    }

    [Fact]
    public void RootNormalisation_KeepsAFilesystemOrDriveRootIntact()
    {
        // A root that is itself "/" or "C:\" must keep its separator: trimming it would leave the
        // relative-looking "C:" and the upward walk would stop at the wrong string.
        var filesystemRoot = TestValue.Required(Path.GetPathRoot(Path.GetFullPath(_root)));

        using var debouncer = new TouchDebouncer(new CleanupGate(), filesystemRoot, TimeSpan.Zero);

        Assert.Equal(filesystemRoot, debouncer.NormalisedRootPath);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    public async Task ReadOnly_ReadLeavesDirectoryTimestampUnchanged(int seconds)
    {
        using var provider = Build(o =>
        {
            o.ReadOnly = true;
            o.TouchDebounce = TimeSpan.FromSeconds(seconds);
        });
        var folder = provider.GetRequiredKeyedService<ITempFolder>("debounce");
        var path = Directory.CreateDirectory(Path.Combine(_root, "sub")).FullName;
        var file = Path.Combine(path, "file");
        await File.WriteAllTextAsync(file, "data", TestTemp.Token);
        TestTemp.MakeExpired(path);
        var before = Directory.GetLastWriteTimeUtc(path);

        Assert.True(await folder.ReadAsync(file, (_, _) => Task.CompletedTask, TestTemp.Token));
        _clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(before, Directory.GetLastWriteTimeUtc(path));
    }
}
