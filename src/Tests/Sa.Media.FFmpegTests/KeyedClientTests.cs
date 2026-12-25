using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sa.Media.FFmpeg;

namespace Sa.Media.FFmpegTests;

public sealed class KeyedClientTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private static Task ValidateAsync(IServiceProvider sp)
    {
#if NET11_0_OR_GREATER
        return sp.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(TestToken);
#else
        sp.GetRequiredService<IStartupValidator>().Validate();
        return Task.CompletedTask;
#endif
    }

    [Fact]
    public async Task KeyedClients_UseNamedOptionsAndTheirOwnServices()
    {
        using var work = new TempDirectory();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Audio:TimeoutSeconds"] = "33",
            ["Audio:WritableDirectory"] = work.Path
        }).Build();
        using var sp = new ServiceCollection().AddSingleton<IConfiguration>(config)
            .AddKeyedSaFFmpeg("voice", b => b.Configure(o => o.TimeoutSeconds = 12).FromConfiguration("Audio"))
            .AddSaFFmpeg(b => b.Configure(o => o.TimeoutSeconds = 20))
            .AddKeyedSaFFmpeg("Voice", b => b.Configure(o => o.TimeoutSeconds = 45))
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        await ValidateAsync(sp);
        var voice = sp.GetRequiredKeyedService<FFmpegClient>("voice");
        // Resolving the client freezes the snapshot before either tool is resolved.
        sp.GetRequiredService<IOptionsMonitor<FFmpegOptions>>().Get("voice").TimeoutSeconds = 99;
        var other = sp.GetRequiredKeyedService<FFmpegClient>("Voice");
        Assert.Same(voice, sp.GetRequiredKeyedService<FFmpegClient>("voice"));
        Assert.Same(voice.Encoder, sp.GetRequiredKeyedService<IFFmpegExecutor>("voice"));
        Assert.Same(voice.Probe, sp.GetRequiredKeyedService<IFFprobeExecutor>("voice"));
        Assert.Same(voice.Channels, sp.GetRequiredKeyedService<IPcmS16LeChannelManipulator>("voice"));
        Assert.NotSame(other, voice);
        Assert.Equal(TimeSpan.FromSeconds(12), voice.Probe.Raw.DefaultTimeout);
        Assert.Equal(TimeSpan.FromSeconds(45), other.Encoder.Raw.DefaultTimeout);
        Assert.Equal(TimeSpan.FromSeconds(20), sp.GetRequiredService<FFmpegClient>().Encoder.Raw.DefaultTimeout);
        var files = await voice.Channels.SplitAsync("./data/12345.wav", "voice.wav", cancellationToken: TestToken);
        Assert.Equal(work.Path, Path.GetDirectoryName(Assert.Single(files)));
    }

    [Fact]
    public void KeyedOnly_RejectsDuplicatesAndRollsBackFailedRegistration()
    {
        var services = new ServiceCollection().AddKeyedSaFFmpeg("a");
        int count = services.Count;
        Assert.Throws<ArgumentException>(() => services.AddKeyedSaFFmpeg("   "));
        Assert.Throws<InvalidOperationException>(() => services.AddKeyedSaFFmpeg("a"));
        Assert.Throws<InvalidOperationException>(() => services.AddKeyedSaFFmpeg("b", b =>
            b.Configure(o => o.TimeoutSeconds = 6).Options(_ => throw new InvalidOperationException())));
        Assert.Equal(count, services.Count);
        services.AddKeyedSaFFmpeg("b");
        Assert.Single(services, d => d.ServiceType == typeof(IValidateOptions<FFmpegOptions>));
        using var sp = services.BuildServiceProvider();
        Assert.Null(sp.GetService<FFmpegClient>());
        Assert.Null(sp.GetService<IFFmpegExecutor>());
        Assert.Null(sp.GetRequiredService<IOptionsMonitor<FFmpegOptions>>().Get("b").TimeoutSeconds);
        Assert.NotNull(sp.GetRequiredKeyedService<FFmpegClient>("a"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidOptions_FailOnClientResolutionAndAtStartup(bool keyed)
    {
        var services = new ServiceCollection();
        static void Invalid(IFFmpegBuilder b) => b.Configure(o => o.MaxConcurrentConversions = 0);
        if (keyed) services.AddKeyedSaFFmpeg("bad", Invalid);
        else services.AddSaFFmpeg(Invalid);
        using var sp = services.AddKeyedSaFFmpeg("ok").BuildServiceProvider();
        Assert.NotNull(sp.GetRequiredKeyedService<FFmpegClient>("ok"));
        Assert.Throws<OptionsValidationException>(() => keyed
            ? sp.GetRequiredKeyedService<FFmpegClient>("bad")
            : sp.GetRequiredService<FFmpegClient>());
        await Assert.ThrowsAsync<OptionsValidationException>(() => ValidateAsync(sp));
    }

    [Fact]
    public async Task SharedServiceOverridesAndKeyedOverridesStayIndependent()
    {
        var encoder = FFmpegClient.Create().Encoder;
        using var sp = new ServiceCollection()
            .AddKeyedSingleton("override", encoder)
            .AddKeyedSingleton<IFFmpegLocator>("missing", new MissingLocator())
            .AddKeyedSaFFmpeg("override")
            .AddKeyedSaFFmpeg("missing")
            .AddSaFFmpeg()
            .BuildServiceProvider();
        var client = sp.GetRequiredKeyedService<FFmpegClient>("missing");
        Assert.Same(encoder, sp.GetRequiredKeyedService<FFmpegClient>("override").Encoder);
        Assert.NotSame(encoder, sp.GetRequiredService<FFmpegClient>().Encoder);
        var status = await client.CheckAvailabilityAsync(cancellationToken: TestToken);
        Assert.IsType<FileNotFoundException>(status.FFmpeg.Error);
        Assert.IsType<FileNotFoundException>(status.FFprobe.Error);
    }

    [Fact]
    public async Task SaturatedKey_DoesNotBlockAnotherKeyOrProbe()
    {
        static void Single(IFFmpegBuilder b) => b.Configure(o =>
        {
            o.MaxConcurrentConversions = 1;
            o.MaxQueuedProcesses = 0;
        });
        using var sp = new ServiceCollection().AddKeyedSaFFmpeg("busy", Single)
            .AddKeyedSaFFmpeg("free", Single).BuildServiceProvider();
        var busy = sp.GetRequiredKeyedService<FFmpegClient>("busy");
        var free = sp.GetRequiredKeyedService<FFmpegClient>("free");
        await busy.Encoder.Raw.ExecuteStdOutAsync(["-version"], Stream.Null, async (output, ct) =>
        {
            await output.CopyToAsync(Stream.Null, ct);
            var busyStatus = await busy.CheckAvailabilityAsync(cancellationToken: ct);
            Assert.IsType<ProcessQueueFullException>(busyStatus.FFmpeg.Error);
            Assert.True(busyStatus.FFprobe.IsAvailable);
            Assert.True((await free.CheckAvailabilityAsync(cancellationToken: ct)).IsAvailable);
        }, cancellationToken: TestToken);
    }

    private sealed class MissingLocator : IFFmpegLocator
    {
        public string FindFFmpegExecutablePath() => throw new FileNotFoundException();
        public string FindFFprobeExecutablePath(string ffmpegExecutablePath) => throw new FileNotFoundException();
    }
}
