using Sa.Media.FFmpeg;
using Sa.Media.FFmpeg.Services;
using Sa.Media.FFmpegTests.Fakes;

namespace Sa.Media.FFmpegTests;

public sealed class AudioInfoTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private const string Input = "./data/12345.wav";

    [Fact]
    public async Task FileAndPipe_DescribeSameAudio_WithoutRequiringSeekableMetadata()
    {
        var probe = FFmpegClient.Create().Probe;
        var file = await probe.GetAudioInfoAsync(Input, cancellationToken: TestToken);
        using var source = File.OpenRead(Input);
        var pipe = await probe.GetAudioInfoAsync(source, "wav", cancellationToken: TestToken);
        Assert.True(source.CanRead);
        Assert.Equal("wav", file.FormatName);
        Assert.Equal("pcm_s16le", file.CodecName);
        Assert.Equal("s16", file.SampleFormat);
        Assert.Equal(16, file.BitsPerSample);
        Assert.Equal(source.Length, file.SizeBytes);
        Assert.True(file.Duration > TimeSpan.Zero);
        Assert.Equal(file.CodecName, pipe.CodecName);
        Assert.Equal(file.Channels, pipe.Channels);
        Assert.Equal(file.SampleRate, pipe.SampleRate);
        Assert.Equal(file.BitsPerSample, pipe.BitsPerSample);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SingleInvocation_PrefersFirstAudioAndPreservesLargeValues(bool stream)
    {
        var process = new RecordingProcessExecutor
        {
            StandardOutput = """
                {"format":{"duration":"10","bit_rate":"5000000000","size":"6000000000"},
                 "streams":[{"channels":2,"sample_rate":"48000","bits_per_sample":32,
                 "bits_per_raw_sample":"24","duration":"1.234567","bit_rate":"128000"},{"channels":8}]}
                """
        };
        var probe = new FFprobeExecutor(new FFRawExecutor(process, "/ffprobe", TimeSpan.FromSeconds(10)));
        var timeout = TimeSpan.FromSeconds(3);
        var info = stream
            ? await probe.GetAudioInfoAsync(Stream.Null, "wav", timeout, TestToken)
            : await probe.GetAudioInfoAsync(Input, timeout, TestToken);
        Assert.Equal(2, info.Channels);
        Assert.Equal(48000, info.SampleRate);
        Assert.Equal(24, info.BitsPerSample);
        Assert.Equal(TimeSpan.FromTicks(12345670), info.Duration);
        Assert.Equal(128000, info.BitRate);
        Assert.Equal(6000000000, info.SizeBytes);
        Assert.Equal(timeout, process.LastTimeout);
        Assert.Contains("-select_streams a:0", Assert.Single(process.Commands), StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnknownValues_UseContainerFallbackOrNull()
    {
        var process = new RecordingProcessExecutor
        {
            StandardOutput = """
                {"format":{"duration":"2.75","bit_rate":"5000000000","size":"-1"},
                 "streams":[{"duration":"N/A","bits_per_sample":0,"sample_rate":"invalid","bit_rate":"0"}]}
                """
        };
        var probe = new FFprobeExecutor(new FFRawExecutor(process, "/ffprobe", TimeSpan.FromSeconds(10)));
        var info = await probe.GetAudioInfoAsync(Input, cancellationToken: TestToken);
        Assert.Equal(TimeSpan.FromMilliseconds(2750), info.Duration);
        Assert.Equal(5000000000, info.BitRate);
        Assert.Null(info.SizeBytes);
        Assert.Null(info.BitsPerSample);
        Assert.Null(info.Channels);
        Assert.Null(info.SampleRate);
        process.StandardOutput = """{"format":{},"streams":[{"duration":"99999999999999999"}]}""";
        Assert.Null((await probe.GetAudioInfoAsync(Input, cancellationToken: TestToken)).Duration);
    }

    [Theory]
    [InlineData("""{"format":{},"streams":[]}""")]
    [InlineData("""{"format":{},"streams":[null]}""")]
    [InlineData("""{"streams":[{"channels":2}]}""")]
    [InlineData("invalid")]
    public async Task MissingAudioOrInvalidMetadata_IsValidationFailure(string json)
    {
        var process = new RecordingProcessExecutor { StandardOutput = json };
        var probe = new FFprobeExecutor(new FFRawExecutor(process, "/ffprobe", TimeSpan.FromSeconds(10)));
        var error = await Assert.ThrowsAsync<OutputValidationException>(() => probe.GetAudioInfoAsync(Input, cancellationToken: TestToken));
        Assert.Equal(0, error.ExitCode);
        await Assert.ThrowsAsync<OutputValidationException>(() => probe.GetAudioInfoAsync(Stream.Null, "wav", cancellationToken: TestToken));
    }
}
