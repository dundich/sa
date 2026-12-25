using Microsoft.Extensions.DependencyInjection;
using Sa.Data.TempFolder;

namespace Sa.Data.TempFolderTests;

/// <summary>
/// Debounced activation: a write or successful read refreshes the top-level folder's activity
/// marker only after a quiet period of <c>TouchDebounce</c>, and a burst of accesses coalesces
/// into one touch. Virtual clock — no sleeping.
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
    public async Task Write_DoesNotTouchImmediately_TouchesAfterTheDebounce()
    {
        using var provider = Build();
        var folder = provider.GetRequiredKeyedService<ITempFolder>("debounce");

        // foo/sub pre-exists; foo's marker is backdated. Writing a file into foo/sub changes
        // foo/sub's own mtime (the file system does that itself) but leaves foo — the top-level
        // folder the cleanup ages — alone until the debounce fires.
        var foo = Path.Combine(_root, "foo");
        Directory.CreateDirectory(Path.Combine(foo, "sub"));
        var stale = Base.AddHours(-1).UtcDateTime;
        Directory.SetLastWriteTimeUtc(foo, stale);

        await folder.WriteAsync(
            new MemoryStream("x"u8.ToArray()), Path.Combine("foo", "sub", "f.txt"), TestTemp.Token);

        Assert.Equal(stale, Directory.GetLastWriteTimeUtc(foo)); // no immediate touch

        _clock.Advance(TimeSpan.FromSeconds(5)); // TouchDebounce default

        Assert.Equal(Base.AddSeconds(5).UtcDateTime, Directory.GetLastWriteTimeUtc(foo));
    }

    [Fact]
    public async Task BurstOfWrites_CoalescesIntoASingleDelayedTouch()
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

        Assert.Equal(stale, Directory.GetLastWriteTimeUtc(foo)); // coalesced, not touched at t=5s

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

        // Немедленного касания нет ни на одном уровне.
        Assert.Equal(stale, Directory.GetLastWriteTimeUtc(a));
        Assert.Equal(stale, Directory.GetLastWriteTimeUtc(Path.Combine(a, "b")));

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
        Assert.Equal(stale, Directory.GetLastWriteTimeUtc(a)); // no immediate touch
        Assert.Equal(stale, Directory.GetLastWriteTimeUtc(Path.Combine(a, "b")));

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

    [Fact]
    public async Task DisposedInstance_DropsPendingTouches()
    {
        var provider = Build();
        var folder = provider.GetRequiredKeyedService<ITempFolder>("debounce");

        var foo = Path.Combine(_root, "foo");
        Directory.CreateDirectory(Path.Combine(foo, "sub"));
        var stale = Base.AddHours(-1).UtcDateTime;
        Directory.SetLastWriteTimeUtc(foo, stale);

        await folder.WriteAsync(
            new MemoryStream("x"u8.ToArray()), Path.Combine("foo", "sub", "f.txt"), TestTemp.Token);

        folder.Dispose(); // pending touch is cancelled — safe direction: the folder only stays older

        _clock.Advance(TimeSpan.FromSeconds(30));

        Assert.Equal(stale, Directory.GetLastWriteTimeUtc(foo));
        provider.Dispose();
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
