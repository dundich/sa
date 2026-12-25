using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Sa.Data.TempFolder;
using Sa.Data.TempFolder.Cleanup;
using Sa.Data.TempFolder.Naming;

namespace Sa.Data.TempFolderTests;

/// <summary>
/// Registration-level behaviour: keyed multi-instances, the options pipeline (section → configure
/// → normalisation → validation), fail-fast validation — and the background service being
/// registered exactly once no matter how many instances there are.
/// </summary>
public sealed class RegistrationTests : IDisposable
{
    private readonly string _root = TestTemp.NewRoot();

    public void Dispose() => TestTemp.TryDelete(_root);

    [Fact]
    public void Register_Rejects_NullServices()
    {
        IServiceCollection services = TestValue.Null<IServiceCollection>();

        Assert.Throws<ArgumentNullException>(() => services.AddSaTempFolder("x"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Register_Rejects_ABlankName(string? name)
    {
        var services = new ServiceCollection();

        Assert.Throws<ArgumentException>(() => services.AddSaTempFolder(name ?? TestValue.Null<string>()));
    }

    [Fact]
    public void Register_SameNameTwice_Throws()
    {
        var services = new ServiceCollection();
        services.AddSaTempFolder("dup");

        var ex = Assert.Throws<InvalidOperationException>(() => services.AddSaTempFolder("dup"));

        Assert.Contains("already registered", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Register_TwoNames_TwoIndependentRoots()
    {
        var otherRoot = TestTemp.NewRoot();

        try
        {
            var services = new ServiceCollection();
            services.AddSaTempFolder("first", b => b.Options(o => o.Configure(x => x.RootPath = _root)));
            services.AddSaTempFolder("second", b => b.Options(o => o.Configure(x => x.RootPath = otherRoot)));

            using var provider = services.BuildServiceProvider();

            var first = provider.GetRequiredKeyedService<ITempFolder>("first");
            var second = provider.GetRequiredKeyedService<ITempFolder>("second");

            Assert.NotSame(first, second);
            Assert.Equal(Path.GetFullPath(_root), first.RootPath);
            Assert.Equal(Path.GetFullPath(otherRoot), second.RootPath);
        }
        finally
        {
            TestTemp.TryDelete(otherRoot);
        }
    }

    [Fact]
    public void Register_InvalidOptions_FailOnResolve_NotOnRegistration()
    {
        var services = new ServiceCollection();
        services.AddSaTempFolder("bad", b => b.Options(o => o.Configure(x => x.MaxAge = TimeSpan.Zero)));

        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredKeyedService<ITempFolder>("bad"));

        Assert.Contains("MaxAge", ex.Message, StringComparison.Ordinal);

        // The message must point at the way out: a zero TTL is not a way to switch the cleanup off
        // (it would expire everything on the first pass).
        Assert.Contains("CleanupEnabled", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Register_MaxAgeZero_WithTheCleanupDisabled_Resolves()
    {
        // With the cleanup off the TTL is not read at all, so a zero ("no TTL") is a legal value
        // there — while it stays an error while the cleanup is on.
        var services = new ServiceCollection();
        services.AddSaTempFolder("off", b => b.Options(o => o.Configure(x =>
        {
            x.RootPath = _root;
            x.MaxAge = TimeSpan.Zero;
            x.CleanupEnabled = false;
        })));

        using var provider = services.BuildServiceProvider();

        var folder = (Sa.Data.TempFolder.TempFolder)provider.GetRequiredKeyedService<ITempFolder>("off");

        Assert.False(folder.OptionsSnapshot.CleanupEnabled);
        Assert.Equal(TimeSpan.Zero, folder.OptionsSnapshot.MaxAge);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Register_NegativeMaxAge_FailsValidation_WhateverTheCleanupDoes(bool cleanupEnabled)
    {
        // A negative TTL is a mistake either way — even with the cleanup off.
        var services = new ServiceCollection();
        services.AddSaTempFolder("neg", b => b.Options(o => o.Configure(x =>
        {
            x.RootPath = _root;
            x.MaxAge = TimeSpan.FromSeconds(-1);
            x.CleanupEnabled = cleanupEnabled;
        })));

        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredKeyedService<ITempFolder>("neg"));

        Assert.Contains("MaxAge", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Register_CleanupDisabled_AllowsZeroCleanupKnobs()
    {
        // The cleanup-only knobs are inert while the cleanup is off: a zero is an explicit
        // "not used" there.
        var services = new ServiceCollection();
        services.AddSaTempFolder("off", b => b.Options(o => o.Configure(x =>
        {
            x.RootPath = _root;
            x.CleanupEnabled = false;
            x.MaxFoldersPerPass = 0;
            x.CleanupInterval = TimeSpan.Zero;
        })));

        using var provider = services.BuildServiceProvider();

        var folder = provider.GetRequiredKeyedService<ITempFolder>("off");

        Assert.Equal(Path.GetFullPath(_root), folder.RootPath);
    }

    [Theory]
    [InlineData(0, 3600)] // MaxFoldersPerPass = 0
    [InlineData(100, 0)] // CleanupInterval = 0
    public void Register_ZeroCleanupKnobs_FailValidation_WhileTheCleanupIsEnabled(
        int maxFoldersPerPass,
        int cleanupIntervalSeconds)
    {
        // The same zeros are an error while the cleanup runs — they would make the pass a no-op
        // or a busy loop.
        var services = new ServiceCollection();
        services.AddSaTempFolder("on", b => b.Options(o => o.Configure(x =>
        {
            x.RootPath = _root;
            x.MaxFoldersPerPass = maxFoldersPerPass;
            x.CleanupInterval = TimeSpan.FromSeconds(cleanupIntervalSeconds);
        })));

        using var provider = services.BuildServiceProvider();

        Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredKeyedService<ITempFolder>("on"));
    }

    [Fact]
    public void Register_BindsCleanupEnabledFromAConfigurationSection()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TempFolder:RootPath"] = _root,
                ["TempFolder:CleanupEnabled"] = "false",
                ["TempFolder:MaxAge"] = "00:00:00",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddSaTempFolder("cfg", b => b.FromConfiguration("TempFolder"));

        using var provider = services.BuildServiceProvider();
        var folder = (Sa.Data.TempFolder.TempFolder)provider.GetRequiredKeyedService<ITempFolder>("cfg");
        var options = folder.OptionsSnapshot;

        Assert.False(options.CleanupEnabled);
        Assert.Equal(TimeSpan.Zero, options.MaxAge);
    }

    [Fact]
    public void Register_SystemTempRootWithoutPrefix_FailsValidation_EvenWithTheCleanupDisabled()
    {
        // The scope rule is not a cleanup rule: an unscoped instance on the shared system temp
        // folder stays invalid, cleanup enabled or not.
        var services = new ServiceCollection();
        services.AddSaTempFolder("sysscope", b => b.Options(o => o.Configure(x =>
        {
            x.RootPath = Path.GetTempPath();
            x.CleanupEnabled = false;
        })));

        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredKeyedService<ITempFolder>("sysscope"));

        Assert.Contains("system temp", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("..")] // path segment
    [InlineData("we>ird")] // shell redirection
    [InlineData("~tmp")] // tilde expansion
    public void Register_HostilePrefix_FailsValidation(string prefix)
    {
        // Guard: a hostile prefix must surface through the validator at resolution time —
        // it never reaches folder-name generation or the cleanup filter.
        var services = new ServiceCollection();
        services.AddSaTempFolder("prefix", b => b.Options(o => o.Configure(x => x.FolderPrefix = prefix)));

        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredKeyedService<ITempFolder>("prefix"));

        Assert.Contains("FolderPrefix", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Register_SystemTempRootWithoutPrefix_FailsValidation()
    {
        // The system temp folder is shared: an unscoped (empty-prefix) instance would treat every
        // top-level folder there as its own and age-based-clean it away. Reject at validation.
        var services = new ServiceCollection();
        services.AddSaTempFolder("sysscope",
            b => b.Options(o => o.Configure(x => x.RootPath = Path.GetTempPath())));

        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredKeyedService<ITempFolder>("sysscope"));

        Assert.Contains("FolderPrefix", ex.Message, StringComparison.Ordinal);
        Assert.Contains("system temp", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Register_SystemTempRootWithPrefix_Resolves()
    {
        // A prefix scopes the instance to its own folders — the system temp root is then usable.
        var services = new ServiceCollection();
        services.AddSaTempFolder("sysscope", b => b.Options(o => o.Configure(x =>
        {
            x.RootPath = Path.GetTempPath();
            x.FolderPrefix = "sa_";
        })));

        using var provider = services.BuildServiceProvider();
        var folder = provider.GetRequiredKeyedService<ITempFolder>("sysscope");

        // Resolving constructs only — nothing is created in the system temp folder.
        Assert.Equal(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())),
            Path.TrimEndingDirectorySeparator(folder.RootPath));
    }

    [Fact]
    public void Register_PrivateRootWithoutPrefix_Resolves()
    {
        // A dedicated root needs no prefix: its folders all belong to this instance anyway.
        var services = new ServiceCollection();
        services.AddSaTempFolder("private", b => b.Options(o => o.Configure(x => x.RootPath = _root)));

        using var provider = services.BuildServiceProvider();
        var folder = provider.GetRequiredKeyedService<ITempFolder>("private");

        Assert.Equal(Path.GetFullPath(_root), folder.RootPath);
    }

    [Fact]
    public void Register_PostConfiguresRootToAFullPath()
    {
        var services = new ServiceCollection();
        services.AddSaTempFolder("relative", b => b.Options(o => o.Configure(x => x.RootPath = "just_a_name")));

        using var provider = services.BuildServiceProvider();
        var folder = provider.GetRequiredKeyedService<ITempFolder>("relative");

        Assert.True(Path.IsPathFullyQualified(folder.RootPath), $"'{folder.RootPath}' is not rooted.");
    }

    [Fact]
    public void Register_BindsScalarsFromAConfigurationSection()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TempFolder:RootPath"] = _root,
                ["TempFolder:MaxAge"] = "1.00:00:00",
                ["TempFolder:FolderPrefix"] = "cfg_",
                ["TempFolder:MaxFoldersPerPass"] = "7",
                ["TempFolder:Cleanup"] = "AgeBased",
                ["TempFolder:AgeSource"] = "CreationTime",
                ["TempFolder:TrackVolume"] = "true",
                ["TempFolder:MaxTotalSize"] = "1234",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddSaTempFolder("cfg", b => b.FromConfiguration("TempFolder"));

        using var provider = services.BuildServiceProvider();
        var folder = (Sa.Data.TempFolder.TempFolder)provider.GetRequiredKeyedService<ITempFolder>("cfg");
        var options = folder.OptionsSnapshot;

        Assert.Equal(Path.GetFullPath(_root), options.RootPath);
        Assert.Equal(TimeSpan.FromDays(1), options.MaxAge);
        Assert.Equal("cfg_", options.FolderPrefix);
        Assert.Equal(7, options.MaxFoldersPerPass);
        Assert.Equal(TempFolderCleanupKind.AgeBased, options.Cleanup);
        Assert.Equal(TempFolderAgeSource.CreationTime, options.AgeSource);
        Assert.True(options.TrackVolume);
        Assert.Equal(1234, options.MaxTotalSize);
    }

    [Fact]
    public void Register_CodeConfigure_WinsOverTheSection_AndTheDelegateSurvivesBinding()
    {
        // The options type carries a delegate property (OnVolumeExceeded) the binder must leave
        // alone — binding the section never throws and never clears the code-assigned callback.
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TempFolder:FolderPrefix"] = "from_config_",
                ["TempFolder:MaxAge"] = "1.00:00:00",
            })
            .Build();

        var invoked = false;
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddSaTempFolder("code", b => b
            .FromConfiguration("TempFolder")
            .Options(ob => ob.Configure(x =>
            {
                x.FolderPrefix = "from_code_";
                x.OnVolumeExceeded = _ => invoked = true;
            })));

        using var provider = services.BuildServiceProvider();
        var folder = (Sa.Data.TempFolder.TempFolder)provider.GetRequiredKeyedService<ITempFolder>("code");

        Assert.Equal("from_code_", folder.OptionsSnapshot.FolderPrefix);
        Assert.NotNull(folder.OptionsSnapshot.OnVolumeExceeded);

        folder.OptionsSnapshot.OnVolumeExceeded(new TempFolderVolumeArgs("code", _root, 1, 1, true));
        Assert.True(invoked);
    }

    [Fact]
    public void Register_Defaults_ApplyWhenNothingElseSetsTheValue()
    {
        var services = new ServiceCollection();
        services.AddSaTempFolder("seed", b => b
            .Defaults(x => x.MaxAge = TimeSpan.FromDays(30))
            .Options(o => o.Configure(x => x.RootPath = _root)));

        using var provider = services.BuildServiceProvider();
        var folder = (Sa.Data.TempFolder.TempFolder)provider.GetRequiredKeyedService<ITempFolder>("seed");

        Assert.Equal(TimeSpan.FromDays(30), folder.OptionsSnapshot.MaxAge);
    }

    [Fact]
    public void Register_Defaults_LoseToTheSection()
    {
        // The defaults channel is the lowest precedence: a value bound from the section wins.
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TempFolder:RootPath"] = _root,
                ["TempFolder:MaxAge"] = "1.00:00:00",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddSaTempFolder("layered", b => b
            .Defaults(x => x.MaxAge = TimeSpan.FromDays(30))
            .FromConfiguration("TempFolder"));

        using var provider = services.BuildServiceProvider();
        var folder = (Sa.Data.TempFolder.TempFolder)provider.GetRequiredKeyedService<ITempFolder>("layered");

        Assert.Equal(TimeSpan.FromDays(1), folder.OptionsSnapshot.MaxAge);
    }

    [Fact]
    public void Register_Defaults_LoseToACodeConfigure()
    {
        var services = new ServiceCollection();
        services.AddSaTempFolder("beats", b => b
            .Defaults(x => x.MaxAge = TimeSpan.FromDays(30))
            .Options(ob => ob.Configure(x =>
            {
                x.RootPath = _root;
                x.MaxAge = TimeSpan.FromDays(60);
            })));

        using var provider = services.BuildServiceProvider();
        var folder = (Sa.Data.TempFolder.TempFolder)provider.GetRequiredKeyedService<ITempFolder>("beats");

        Assert.Equal(TimeSpan.FromDays(60), folder.OptionsSnapshot.MaxAge);
    }

    [Fact]
    public void Register_ValidationSeesTheNormalisedRoot()
    {
        // RootPath is normalised (trimmed, made absolute) before validation runs — a value that
        // is only invalid because of surrounding whitespace must pass.
        var services = new ServiceCollection();
        services.AddSaTempFolder("trimmed", b => b.Options(o => o.Configure(x =>
            x.RootPath = $"  {_root}  ")));

        using var provider = services.BuildServiceProvider();
        var folder = provider.GetRequiredKeyedService<ITempFolder>("trimmed");

        Assert.Equal(Path.GetFullPath(_root), folder.RootPath);
    }

    [Fact]
    public void Register_BackgroundService_IsRegisteredOnceForManyInstances()
    {
        var services = new ServiceCollection();
        services.AddSaTempFolder("a");
        services.AddSaTempFolder("b");
        services.AddSaTempFolder("c");

        using var provider = services.BuildServiceProvider();

        var hosts = provider.GetServices<IHostedService>()
            .OfType<TempFolderCleanerHost>()
            .Count();

        Assert.Equal(1, hosts);
    }

    [Fact]
    public void Register_CustomValidate_AddsToTheBuiltInChecks()
    {
        // The builder's Validate is additive: a caller's own rule can pass while a built-in one
        // still fails, and the registration must not let a green custom rule mask it.
        var services = new ServiceCollection();
        services.AddSaTempFolder("both", b => b.Options(o => o
            .Validate(_ => true)
            .Configure(x =>
            {
                x.RootPath = _root;
                x.MaxAge = TimeSpan.Zero; // built-in rule: invalid with the cleanup enabled
            })));

        using var provider = services.BuildServiceProvider();

        Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredKeyedService<ITempFolder>("both"));
    }

    [Fact]
    public void Register_TwoInstancesOnTheSameSection_DoNotShareOptions()
    {
        // Both registrations bind the same section, so only the per-registration options name
        // keeps their Configure callbacks apart. Without it the second MaxAge would leak into the
        // first instance.
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Shared:RootPath"] = _root,
                ["Shared:MaxAge"] = "1.00:00:00",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddSaTempFolder("one", b => b.FromConfiguration("Shared"));
        services.AddSaTempFolder("two", b => b
            .FromConfiguration("Shared")
            .Options(o => o.Configure(x => x.MaxAge = TimeSpan.FromDays(7))));

        using var provider = services.BuildServiceProvider();

        var one = (Sa.Data.TempFolder.TempFolder)provider.GetRequiredKeyedService<ITempFolder>("one");
        var two = (Sa.Data.TempFolder.TempFolder)provider.GetRequiredKeyedService<ITempFolder>("two");

        Assert.Equal(TimeSpan.FromDays(1), one.OptionsSnapshot.MaxAge);
        Assert.Equal(TimeSpan.FromDays(7), two.OptionsSnapshot.MaxAge);
    }

    [Fact]
    public void Register_FromConfigurationTwice_LastPathWins()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["First:RootPath"] = _root,
                ["First:FolderPrefix"] = "first_",
                ["Second:RootPath"] = _root,
                ["Second:FolderPrefix"] = "second_",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddSaTempFolder("last", b => b
            .FromConfiguration("First")
            .FromConfiguration("Second"));

        using var provider = services.BuildServiceProvider();
        var folder = (Sa.Data.TempFolder.TempFolder)provider.GetRequiredKeyedService<ITempFolder>("last");

        Assert.Equal("second_", folder.OptionsSnapshot.FolderPrefix);
    }

    [Fact]
    public void Register_NamingDateFromConfiguration_SelectsTheDateStrategy()
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2030, 6, 15, 14, 30, 0, TimeSpan.Zero));

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Dated:RootPath"] = _root,
                ["Dated:Naming"] = "Date",
                ["Dated:FolderNameFormat"] = "yyyyMMdd",
                ["Dated:FolderPrefix"] = "cfg_",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<TimeProvider>(clock);
        services.AddSaTempFolder("dated", b => b.FromConfiguration("Dated"));

        using var provider = services.BuildServiceProvider();
        var folder = provider.GetRequiredKeyedService<ITempFolder>("dated");

        // The enum came from configuration — the strategy is selected at resolve time from it.
        Assert.Equal("cfg_20300615", Path.GetRelativePath(_root, folder.CreateSubfolder()));
    }

    [Fact]
    public void Register_ResolvingTheSameKeyTwice_ReturnsTheSameInstance()
    {
        var services = new ServiceCollection();
        services.AddSaTempFolder("single", b => b.Options(o => o.Configure(x => x.RootPath = _root)));

        using var provider = services.BuildServiceProvider();

        Assert.Same(
            provider.GetRequiredKeyedService<ITempFolder>("single"),
            provider.GetRequiredKeyedService<ITempFolder>("single"));
    }

    [Fact]
    public void Register_DefaultNameOverload_ResolvesUnderTheDefaultKey()
    {
        var services = new ServiceCollection();
        services.AddSaTempFolder(b => b.Options(o => o.Configure(x => x.RootPath = _root)));

        using var provider = services.BuildServiceProvider();

        var folder = provider.GetRequiredKeyedService<ITempFolder>(Setup.DefaultName);
        Assert.Equal(Path.GetFullPath(_root), folder.RootPath);
    }

    [Fact]
    public void Register_CodeOverrideStrategies_AreOneInstancePerRegistration()
    {
        var services = new ServiceCollection();
        services.AddSaTempFolder("one", b => b
            .Options(o => o.Configure(x => x.RootPath = _root))
            .UseCleanupStrategy<TrackingCleanupStrategy>());
        services.AddSaTempFolder("two", b => b
            .Options(o => o.Configure(x => x.RootPath = _root))
            .UseCleanupStrategy<TrackingCleanupStrategy>());

        using var provider = services.BuildServiceProvider();

        var first = provider.GetRequiredKeyedService<TrackingCleanupStrategy>("one");
        var second = provider.GetRequiredKeyedService<TrackingCleanupStrategy>("two");

        // A stateful strategy must not leak its state across instances: each registration owns
        // its own instance, while resolving the same key twice stays a singleton.
        Assert.NotSame(first, second);
        Assert.Same(first, provider.GetRequiredKeyedService<TrackingCleanupStrategy>("one"));
    }

    /// <summary>Code-override sample with no behaviour — only identity matters here.</summary>
    private sealed class TrackingCleanupStrategy : ICleanupStrategy
    {
        public IReadOnlyList<string> SelectForDeletion(CleanupContext context) => [];
    }

    [Fact]
    public void Register_NormalisesAfterCallerPostConfigure()
    {
        var services = new ServiceCollection();
        services.AddSaTempFolder("post", b => b.Options(ob => ob.PostConfigure(o =>
        {
            o.RootPath = $"  {_root}  ";
            o.FolderPrefix = "  job_  ";
        }).Validate(o => o.RootPath == _root && o.FolderPrefix == "job_")));
        using var provider = services.BuildServiceProvider();
        Assert.Equal(_root, provider.GetRequiredKeyedService<ITempFolder>("post").RootPath);
    }

    [Fact]
    public async Task Register_DisposesEachStrategyOnce()
    {
        var services = new ServiceCollection();
        services.AddSaTempFolder("owned", b => b.Defaults(o => o.RootPath = _root)
            .UseCleanupStrategy<OwnedCleanup>().UseNamingStrategy<OwnedNaming>());
        OwnedCleanup cleanup;
        OwnedNaming naming;
        await using (var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true,
        }))
        {
            var folder = provider.GetRequiredKeyedService<ITempFolder>("owned");
            cleanup = provider.GetRequiredKeyedService<OwnedCleanup>("owned");
            naming = provider.GetRequiredKeyedService<OwnedNaming>("owned");
            Assert.Equal(Path.Combine(_root, "owned"), folder.CreateSubfolder());
            Assert.Equal(0, await folder.CleanupExpiredAsync(TestTemp.Token));
        }
        Assert.Equal(1, cleanup.Disposals);
        Assert.Equal(1, naming.Disposals);
    }

    private sealed class OwnedCleanup : ICleanupStrategy, IDisposable
    {
        public int Disposals { get; private set; }
        public void Dispose() => Disposals++;
        public IReadOnlyList<string> SelectForDeletion(CleanupContext context) => [];
    }

    private sealed class OwnedNaming : IFolderNameStrategy, IAsyncDisposable
    {
        public int Disposals { get; private set; }
        public ValueTask DisposeAsync()
        {
            Disposals++;
            return ValueTask.CompletedTask;
        }

        public string CreateFolderName(TempFolderOptions options) => "owned";
    }
}
