using Sa.Media.FFmpeg;
using Sa.Media.FFmpeg.Services;
using Sa.Media.FFmpegTests.Fakes;
using System.Buffers.Binary;
using System.Diagnostics;

namespace Sa.Media.FFmpegTests;

public sealed class ConversionSafetyTests : IDisposable
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private readonly TempDirectory _work = new();
    private readonly FFmpegClient _client = FFmpegClient.Create();
    private string Output => _work.Combine("out.wav");

    public void Dispose() => _work.Dispose();

    private string Wave(string name, int frames, short value, int rate = 8000)
    {
        string path = _work.Combine(name);
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write("RIFF"u8);
        writer.Write(36 + frames * 2);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(frames * 2);
        for (int i = 0; i < frames; i++) writer.Write(value);
        return path;
    }

    private void AssertPreserved()
    {
        Assert.Equal("old", File.ReadAllText(Output));
        Assert.Empty(Directory.GetFiles(_work.Path, ".sa-ffmpeg-*"));
    }

    [Theory]
    [InlineData(AudioOutputFormat.Mp3)]
    [InlineData(AudioOutputFormat.OggVorbis)]
    [InlineData(AudioOutputFormat.OggOpus)]
    [InlineData(AudioOutputFormat.WavS16Le)]
    [InlineData(AudioOutputFormat.RawS16Le)]
    public async Task EmptyAudioFailsForFilesAndStreamsEvenInRecoveryMode(AudioOutputFormat format)
    {
        var path = Wave("empty.wav", 0, 0);
        File.WriteAllText(Output, "old");
        foreach (var policy in Enum.GetValues<DecodingErrorPolicy>())
        {
            var options = new AudioConversionOptions(format) { DecodingErrorPolicy = policy };
            await Assert.ThrowsAnyAsync<ProcessExecutionException>(() =>
                _client.Encoder.ConvertFileAsync(path, Output, options, cancellationToken: TestToken));
            AssertPreserved();

            using var input = File.OpenRead(path);
            await Assert.ThrowsAnyAsync<ProcessExecutionException>(() =>
                _client.Encoder.ConvertStreamAsync(input, "wav", (s, ct) => s.CopyToAsync(Stream.Null, ct), options, TestToken));
        }
    }

    [Fact]
    public async Task CorruptInputRequiresExplicitRecovery()
    {
        const string input = "./data/input.wav";
        File.WriteAllText(Output, "old");
        await Assert.ThrowsAnyAsync<ProcessExecutionException>(() =>
            _client.Encoder.ConvertFileAsync(input, Output, cancellationToken: TestToken));
        AssertPreserved();

        using var stream = File.OpenRead(input);
        await Assert.ThrowsAnyAsync<ProcessExecutionException>(() =>
            _client.Encoder.ConvertStreamAsync(stream, "wav", (s, ct) => s.CopyToAsync(Stream.Null, ct), cancellationToken: TestToken));

        var options = new AudioConversionOptions { DecodingErrorPolicy = DecodingErrorPolicy.BestEffort };
        var result = await _client.Encoder.ConvertFileAsync(input, Output, options, cancellationToken: TestToken);
        Assert.NotEmpty(result.StandardError);
        Assert.True(new FileInfo(Output).Length > 44);
        stream.Position = 0;
        using var recovered = new MemoryStream();
        await _client.Encoder.ConvertStreamAsync(stream, "wav", (s, ct) => s.CopyToAsync(recovered, ct), options, TestToken);
        Assert.True(recovered.Length > 44);
    }

    [Fact]
    public async Task ErrorDiagnosticsOverrideZeroExitOnlyForStrictConversions()
    {
        var process = new RecordingProcessExecutor { StandardError = "CRC mismatch!" };
        var encoder = new FFmpegExecutor(new FFRawExecutor(process, "/ffmpeg", TimeSpan.FromSeconds(5)));
        File.WriteAllText(Output, "old");
        var ex = await Assert.ThrowsAsync<ProcessExecutionException>(() =>
            encoder.ConvertFileAsync("./data/12345.wav", Output, cancellationToken: TestToken));
        Assert.Equal(0, ex.ExitCode);
        Assert.Contains(process.StandardError, ex.Message, StringComparison.Ordinal);
        AssertPreserved();
        await Assert.ThrowsAsync<ProcessExecutionException>(() =>
            encoder.ConvertStreamAsync(Stream.Null, "wav", (_, _) => Task.CompletedTask, cancellationToken: TestToken));
        var raw = await encoder.Raw.ExecuteAsync(["-version"], cancellationToken: TestToken);
        Assert.Equal(process.StandardError, raw.StandardError);
    }

    [Theory]
    [InlineData(8000, 4000, ChannelLengthPolicy.PadWithSilence, 8000)]
    [InlineData(4000, 8000, ChannelLengthPolicy.PadWithSilence, 8000)]
    [InlineData(8000, 4000, ChannelLengthPolicy.TrimToShortest, 4000)]
    [InlineData(8000, 8000, ChannelLengthPolicy.RequireEqual, 8000)]
    public async Task JoinPreservesSampleValuesAndOrder(int leftCount, int rightCount,
        ChannelLengthPolicy policy, int expected)
    {
        var left = Wave("left.wav", leftCount, 321);
        var right = Wave("right.wav", rightCount, -123);
        ChannelOptions? options = policy == ChannelLengthPolicy.PadWithSilence ? null : new() { LengthPolicy = policy };
        await _client.Channels.JoinAsync(left, right, Output, options, TestToken);
        var bytes = File.ReadAllBytes(Output);
        int start = bytes.AsSpan().IndexOf("data"u8) + 8;
        Assert.Equal(expected * 4, bytes.Length - start);
        for (int i = 0; i < expected; i++)
        {
            Assert.Equal(i < leftCount ? 321 : 0, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(start + 4 * i)));
            Assert.Equal(i < rightCount ? -123 : 0, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(start + 4 * i + 2)));
        }
        Assert.Empty(Directory.GetFiles(_work.Path, ".sa-ffmpeg-*"));
    }

    [Fact]
    public async Task EqualDurationsAtDifferentRatesAreAccepted()
    {
        string left = Wave("left.wav", 8000, 100);
        string right = Wave("right.wav", 16000, 200, 16000);
        await _client.Channels.JoinAsync(left, right, Output,
            new() { LengthPolicy = ChannelLengthPolicy.RequireEqual, SampleRate = 16000 }, TestToken);
        var metadata = await _client.Probe.GetFileMetadataAsync(Output, TestToken);
        Assert.Equal(1d, metadata.Duration);
    }

    [Fact]
    public void ContainerHeadersWithoutAudioDoNotPassValidation()
    {
        byte[] mp3 = new byte[576];
        mp3[0] = 0xff;
        mp3[1] = 0xf3;
        mp3[2] = 0xc8;
        mp3[3] = 0xc0;
        "Info"u8.CopyTo(mp3.AsSpan(13));
        mp3[20] = 1;
        File.WriteAllBytes(Output, mp3);
        Assert.False(OutputValidation.IsValid(new FileInfo(Output), "mp3"));

        byte[] ogg = new byte[47];
        "OggS"u8.CopyTo(ogg);
        ogg[26] = 1;
        ogg[27] = 19;
        "OpusHead"u8.CopyTo(ogg.AsSpan(28));
        File.WriteAllBytes(Output, ogg);
        Assert.False(OutputValidation.IsValid(new FileInfo(Output), "ogg"));
    }

    [Theory]
    [InlineData(3999, ChannelLengthPolicy.RequireEqual)]
    [InlineData(0, ChannelLengthPolicy.PadWithSilence)]
    [InlineData(0, ChannelLengthPolicy.TrimToShortest)]
    public async Task JoinRejectsUnequalOrEmptyChannelsBeforePublication(int frames, ChannelLengthPolicy policy)
    {
        var left = Wave("left.wav", 4000, 100);
        var right = Wave("right.wav", frames, 200);
        File.WriteAllText(Output, "old");
        await Assert.ThrowsAnyAsync<ProcessExecutionException>(() =>
            _client.Channels.JoinAsync(left, right, Output, new() { LengthPolicy = policy }, TestToken));
        AssertPreserved();
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    [InlineData(1, -1)]
    [InlineData(2, 10000)]
    [InlineData(1, null)]
    [InlineData(2, null)]
    public async Task SplitUsesOneOverrideOrEachCommandDefault(int channels, int? milliseconds)
    {
        var probe = new RecordingProcessExecutor { StandardOutput = $"channels={channels}" };
        var encoder = new RecordingProcessExecutor();
        var manipulator = new PcmS16LeChannelManipulator(
            new FFmpegExecutor(new FFRawExecutor(encoder, "/ffmpeg", TimeSpan.FromSeconds(2))),
            () => new FFprobeExecutor(new FFRawExecutor(probe, "/ffprobe", TimeSpan.FromSeconds(1))));
        var options = new SplitOptions { Timeout = milliseconds is int ms ? TimeSpan.FromMilliseconds(ms) : null };
        await manipulator.SplitAsync("./data/12345.wav", Output, options, TestToken);
        Assert.Equal(milliseconds.HasValue ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(1), probe.LastTimeout);
        Assert.Equal(milliseconds.HasValue ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(2), encoder.LastTimeout);
    }

    [Fact]
    public async Task RelativeNameStartingWithDashIsAlwaysAFile()
    {
        string name = $"-voice {Guid.NewGuid():N}.wav";
        File.Copy("./data/12345.wav", name);
        try
        {
            var info = await _client.Probe.GetFileMetadataAsync(name, TestToken);
            Assert.Equal("wav", info.FormatName);
            Assert.Equal(1, (await _client.Probe.GetChannelsAndSampleRateAsync(name, cancellationToken: TestToken)).channels);
            await _client.Encoder.ConvertFileAsync(name, Output, cancellationToken: TestToken);
            var files = await _client.Channels.SplitAsync(name, Output, cancellationToken: TestToken);
            await _client.Channels.JoinAsync(name, Assert.Single(files), Output, cancellationToken: TestToken);
        }
        finally
        {
            File.Delete(name);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StderrWithoutNewlinesIsBoundedAndKeepsTail(bool stream)
    {
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("powershell.exe")
            {
                ArgumentList = { "-NoProfile", "-NonInteractive", "-Command", "[Console]::Error.Write(('x' * 200000) + 'END'); exit 1" }
            }
            : new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", "printf '%0200000dEND' 1 >&2; exit 1" } };
        var error = await Assert.ThrowsAsync<ProcessExecutionResultException>(() => stream
            ? IProcessExecutor.Default.ExecuteStdOutAsync(start, Stream.Null,
                (s, ct) => s.CopyToAsync(Stream.Null, ct), cancellationToken: TestToken)
            : IProcessExecutor.Default.ExecuteWithResultAsync(start, cancellationToken: TestToken));
        Assert.Equal(IProcessExecutor.StandardErrorTailLimit, error.Result.StandardError.Length);
        Assert.StartsWith(BoundedStringBuilder.TruncationMarker, error.Result.StandardError);
        Assert.EndsWith("END", error.Result.StandardError);
    }
}
