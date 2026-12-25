using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Sa.Media.FFmpeg;
using Sa.Media.FFmpeg.Services;
using Sa.Media.FFmpegTests.Fakes;
using System.ComponentModel.DataAnnotations;

namespace Sa.Media.FFmpegTests;

public sealed class ClientTests : IDisposable
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private const string Input = "./data/12345.wav";
    private readonly TempDirectory _work = new();

    public void Dispose() => _work.Dispose();

    [Fact]
    public void ConfigurationPrecedesCodeAndAllServicesShareTheClientSettings()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Media:TimeoutSeconds"] = "33",
            ["Media:ProbeExecutablePath"] = $" {Input} "
        }).Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddSaFFmpeg(b => b.Configure(o => o.TimeoutSeconds = 12)
            .FromConfiguration("Media")
            .Options(o => o.PostConfigure(x => x.ExecutablePath = " ./data/input.wav ")));

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });
        var client = provider.GetRequiredService<FFmpegClient>();
        Assert.Same(client, provider.GetRequiredService<FFmpegClient>());
        Assert.Same(client.Encoder, provider.GetRequiredService<IFFmpegExecutor>());
        Assert.Same(client.Probe, provider.GetRequiredService<IFFprobeExecutor>());
        Assert.Same(client.Channels, provider.GetRequiredService<IPcmS16LeChannelManipulator>());
        Assert.Equal(Path.GetFullPath(Input), client.Probe.Raw.ExecutablePath);
        Assert.Equal(Path.GetFullPath("./data/input.wav"), client.Encoder.Raw.ExecutablePath);
        Assert.Equal(TimeSpan.FromSeconds(12), client.Encoder.Raw.DefaultTimeout);
        Assert.Equal(client.Encoder.Raw.DefaultTimeout, client.Probe.Raw.DefaultTimeout);
    }

    [Fact]
    public void RegistrationFailureDoesNotConsumeRegistrationOrLeaveOptions()
    {
        var services = new ServiceCollection();
        Assert.Throws<ArgumentException>(() => services.AddSaFFmpeg(b => b.FromConfiguration(" ")));
        Assert.Throws<InvalidOperationException>(() => services.AddSaFFmpeg(b =>
            b.FromConfiguration("Media").FromConfiguration("Other")));
        Assert.Throws<InvalidOperationException>(() => services.AddSaFFmpeg(b =>
            b.Configure(x => x.TimeoutSeconds = 42).Options(_ => throw new InvalidOperationException())));
        Assert.Empty(services);

        services.AddSaFFmpeg();
        using var provider = services.BuildServiceProvider();
        Assert.Null(provider.GetRequiredService<IOptions<FFmpegOptions>>().Value.TimeoutSeconds);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InvalidExplicitBinaryIsRejectedInBothModes(bool probe)
    {
        var path = _work.Combine("missing");
        void Configure(FFmpegOptions options)
        {
            if (probe) options.ProbeExecutablePath = path;
            else options.ExecutablePath = path;
        }

        var settings = new FFmpegOptions();
        Configure(settings);
        Assert.Throws<ValidationException>(() => FFmpegClient.Create(settings));
        using var provider = new ServiceCollection().AddSaFFmpeg(b => b.Configure(Configure)).BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<FFmpegOptions>>().Value);
    }

    [Fact]
    public void StandaloneSnapshotsSettingsAndRetriesMissingSibling()
    {
        string binary = _work.Combine("encoder");
        File.WriteAllText(binary, "");
        var options = new FFmpegOptions { ExecutablePath = $" {binary} ", TimeoutSeconds = 8 };
        var client = FFmpegClient.Create(options);
        Assert.Equal($" {binary} ", options.ExecutablePath);
        options.ExecutablePath = null;
        options.TimeoutSeconds = 1;

        Assert.Equal(binary, client.Encoder.Raw.ExecutablePath);
        Assert.Equal(TimeSpan.FromSeconds(8), client.Encoder.Raw.DefaultTimeout);
        Assert.Same(client.Channels, client.Channels);
        Assert.Throws<FileNotFoundException>(() => client.Probe);

        string sibling = _work.Combine(Constants.FFprobeExecutableFileName);
        File.WriteAllText(sibling, "");
        Assert.Equal(sibling, client.Probe.Raw.ExecutablePath);
        Assert.Same(client.Probe, client.Probe);
    }

    [Fact]
    public async Task JoinUsesRegisteredEncoderWithoutResolvingProbe()
    {
        var encoder = FFmpegClient.Create().Encoder;
        var services = new ServiceCollection();
        services.AddSingleton(encoder);
        services.AddSingleton<IFFprobeExecutor>(_ => throw new InvalidOperationException());
        services.AddSaFFmpeg(b => b.Configure(o => o.WritableDirectory = _work.Path));
        using var provider = services.BuildServiceProvider();

        var client = provider.GetRequiredService<FFmpegClient>();
        Assert.Same(encoder, client.Encoder);
        string output = await client.Channels.JoinAsync(Input, Input, "joined.wav", cancellationToken: TestToken);
        Assert.Equal(_work.Combine("joined.wav"), output);
        Assert.True(File.Exists(output));
    }

    [Theory]
    [InlineData(AudioOutputFormat.WavS16Le)]
    [InlineData(AudioOutputFormat.WavS32Le)]
    [InlineData(AudioOutputFormat.WavF32Le)]
    [InlineData(AudioOutputFormat.RawS16Le)]
    [InlineData(AudioOutputFormat.RawF32Le)]
    [InlineData(AudioOutputFormat.OggOpus)]
    [InlineData(AudioOutputFormat.OggVorbis)]
    [InlineData(AudioOutputFormat.Mp3)]
    public async Task FileAndStreamSupportTheSameFormats(AudioOutputFormat format)
    {
        var client = FFmpegClient.Create(new FFmpegOptions { WritableDirectory = _work.Path });
        var options = new AudioConversionOptions(format) { SampleRate = 16000, Channels = 1 };
        var result = await client.Encoder.ConvertFileAsync(Input, "audio.bin", options, overwrite: false, cancellationToken: TestToken);
        Assert.Equal(_work.Combine("audio.bin"), result.OutputPath);
        Assert.True(new FileInfo(result.OutputPath).Length > 0);
        using var input = File.OpenRead(Input);
        using var output = new MemoryStream();
        await client.Encoder.ConvertStreamAsync(input, "wav", (stream, ct) => stream.CopyToAsync(output, ct), options, TestToken);
        Assert.True(output.Length > 0);
        if (format is AudioOutputFormat.RawF32Le or AudioOutputFormat.RawS16Le)
            Assert.Equal(File.ReadAllBytes(result.OutputPath), output.ToArray());
    }

    [Fact]
    public async Task InvalidSettingsFailBeforeStartingAnyCommand()
    {
        var process = new RecordingProcessExecutor();
        var encoder = new FFmpegExecutor(new FFRawExecutor(process, "/ffmpeg", TimeSpan.FromSeconds(5)));
        var channels = new PcmS16LeChannelManipulator(encoder, () => throw new InvalidOperationException());
        AudioConversionOptions[] invalid =
        [
            new() { Channels = 0 },
            new() { SampleRate = -1 },
            new((AudioOutputFormat)999)
        ];
        foreach (var options in invalid)
        {
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                encoder.ConvertFileAsync(Input, _work.Combine("out"), options, cancellationToken: TestToken));
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                encoder.ConvertStreamAsync(Stream.Null, "wav", (_, _) => Task.CompletedTask, options, TestToken));
        }

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            channels.SplitAsync(Input, "out", new SplitOptions { SampleRate = 0 }, TestToken));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            channels.JoinAsync(Input, Input, "out", new ChannelOptions { SampleRate = 0 }, TestToken));
        Assert.Empty(process.Commands);
    }

    [Fact]
    public async Task RawTokensPreserveArgumentBoundariesForBothModes()
    {
        var process = new RecordingProcessExecutor();
        IFFRawExecutor raw = new FFRawExecutor(process, "/ffprobe", TimeSpan.FromSeconds(5));
        string[] tokens = ["-show_format", "space and \"quote\"", "trailing slash\\", "tab\tinside"];
        await raw.ExecuteAsync(tokens, cancellationToken: TestToken);
        Assert.Equal(tokens, FFmpegArgsTests.SplitArguments(process.LastCommand));
        await raw.ExecuteStdOutAsync(tokens, Stream.Null, (_, _) => Task.CompletedTask, cancellationToken: TestToken);
        Assert.Equal(tokens, FFmpegArgsTests.SplitArguments(process.LastCommand));
        await raw.ExecuteAsync([""], cancellationToken: TestToken);
        Assert.Equal("\"\"", process.LastCommand);
        await Assert.ThrowsAsync<ArgumentException>(() => raw.ExecuteAsync(["bad\0arg"], cancellationToken: TestToken));
    }
}
