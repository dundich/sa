using Sa.Media.FFmpeg;
using Sa.Media.FFmpeg.Services;
using Sa.Media.FFmpegTests.Fakes;

namespace Sa.Media.FFmpegTests;

public sealed class AtomicOutputTests : IDisposable
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;
    private static readonly string Input = Path.GetFullPath("./data/12345.wav");
    private readonly TempDirectory _work = new();
    private string Output => _work.Combine("out.wav");
    private string Left => _work.Combine("out_channel_0.wav");
    private string Right => _work.Combine("out_channel_1.wav");

    public void Dispose() => _work.Dispose();

    private void AssertClean() => Assert.Empty(Directory.GetFileSystemEntries(_work.Path, ".sa-ffmpeg-*"));

    private static FFmpegExecutor Encoder(RecordingProcessExecutor process)
        => new(new FFRawExecutor(process, "/ffmpeg", TimeSpan.FromSeconds(10)));

    private static FFprobeExecutor Probe(RecordingProcessExecutor process)
        => new(new FFRawExecutor(process, "/ffprobe", TimeSpan.FromSeconds(10)));

    private static PcmS16LeChannelManipulator Channels(RecordingProcessExecutor process)
        => new(Encoder(process), () => Probe(new() { StandardOutput = RecordingProcessExecutor.AudioJson(2, 44100) }));

    [Fact]
    public async Task RealEncoder_InvalidInputPreservesDestination()
    {
        string invalid = _work.Combine("invalid.wav");
        File.WriteAllText(invalid, "invalid audio");
        File.WriteAllText(Output, "old");

        var error = await Assert.ThrowsAsync<ProcessExecutionResultException>(() =>
            FFmpegClient.Create().Encoder.ConvertFileAsync(invalid, Output, cancellationToken: TestToken));

        Assert.NotEqual(0, error.ExitCode);
        Assert.NotEmpty(error.Result.StandardError);
        Assert.Equal("old", File.ReadAllText(Output));
        AssertClean();
    }

    [Fact]
    public async Task Split_OverwriteBothRemovesBackup()
    {
        File.WriteAllText(Left, "old left");
        File.WriteAllText(Right, "old right");

        await Channels(new()).SplitAsync(Input, Output, cancellationToken: TestToken);

        Assert.Equal(File.ReadAllBytes(Input), File.ReadAllBytes(Left));
        Assert.Equal(File.ReadAllBytes(Input), File.ReadAllBytes(Right));
        AssertClean();
    }

    [Fact]
    public async Task Split_NoChannelInformationFailsBeforeEncoding()
    {
        var process = new RecordingProcessExecutor();
        var channels = new PcmS16LeChannelManipulator(Encoder(process), () => Probe(new() { StandardOutput = RecordingProcessExecutor.AudioJson(0, 44100) }));
        var error = await Assert.ThrowsAsync<OutputValidationException>(() =>
            channels.SplitAsync(Input, Output, cancellationToken: TestToken));
        Assert.Equal(0, error.ExitCode);
        Assert.Empty(process.Commands);
        AssertClean();
    }

    [Fact]
    public async Task Join_RejectsOutputMatchingEitherInput()
    {
        var process = new RecordingProcessExecutor();
        var channels = Channels(process);
        File.Copy(Input, Output);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            channels.JoinAsync(Output, Input, Output, cancellationToken: TestToken));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            channels.JoinAsync(Input, Output, Output, cancellationToken: TestToken));
        Assert.Empty(process.Commands);
        AssertClean();
    }

    [Fact]
    public async Task Replace_LeavesOriginalVisibleUntilSuccess()
    {
        File.WriteAllText(Output, "old");
        var encoder = Encoder(new()
        {
            WriteOutputs = paths =>
            {
                string temporary = Assert.Single(paths);
                Assert.Equal(_work.Path, Path.GetDirectoryName(temporary));
                Assert.True(File.Exists(temporary));
                File.Copy(Input, temporary, true);
                Assert.Equal("old", File.ReadAllText(Output));
            }
        });

        await encoder.ConvertFileAsync(Input, Output, cancellationToken: TestToken);

        Assert.Equal(File.ReadAllBytes(Input), File.ReadAllBytes(Output));
        AssertClean();
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("truncated")]
    public async Task ZeroExit_RejectsUnusableOutput(string failure)
    {
        File.WriteAllText(Output, "old");
        var encoder = Encoder(new()
        {
            StandardError = "diagnostic",
            WriteOutputs = paths =>
            {
                if (failure == "missing") File.Delete(paths[0]);
                if (failure == "truncated") File.WriteAllBytes(paths[0], File.ReadAllBytes(Input)[..44]);
            }
        });

        var error = await Assert.ThrowsAsync<OutputValidationException>(() =>
            encoder.ConvertFileAsync(Input, Output, cancellationToken: TestToken));

        Assert.Equal(0, error.ExitCode);
        Assert.Contains(Output, error.Message, StringComparison.Ordinal);
        Assert.Contains("diagnostic", error.Message, StringComparison.Ordinal);
        Assert.Equal("old", File.ReadAllText(Output));
        AssertClean();
    }

    [Theory]
    [InlineData("mp3", "ID3abcdefghijklm")]
    [InlineData("ogg", "OggSabcdefghijklmnopqrstuvwxyz1234")]
    [InlineData("s16le", "123")]
    [InlineData("f32le", "12")]
    public void RejectsIncompleteEncodedOrRawData(string format, string data)
    {
        File.WriteAllText(Output, data);
        Assert.False(OutputValidation.IsValid(new FileInfo(Output), format));
    }

    [Fact]
    public async Task Join_NonZeroExitPreservesOldFileAndReportsDiagnostics()
    {
        File.WriteAllText(Output, "old");
        var channels = Channels(new()
        {
            WriteOutputs = paths => File.Copy(Input, paths[0], true),
            ExitCode = 7,
            StandardError = "encoder failed"
        });

        var error = await Assert.ThrowsAsync<ProcessExecutionResultException>(() =>
            channels.JoinAsync(Input, Input, Output, cancellationToken: TestToken));

        Assert.Equal(7, error.ExitCode);
        Assert.Contains("encoder failed", error.Result.StandardError, StringComparison.Ordinal);
        Assert.Equal("old", File.ReadAllText(Output));
        AssertClean();
    }

    [Fact]
    public async Task CancellationAfterWrite_PreventsPublication()
    {
        using var source = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        File.WriteAllText(Output, "old");
        var encoder = Encoder(new()
        {
            WriteOutputs = paths =>
            {
                File.Copy(Input, paths[0], true);
                source.Cancel();
            }
        });

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            encoder.ConvertFileAsync(Input, Output, cancellationToken: source.Token));

        Assert.Equal(source.Token, error.CancellationToken);
        Assert.Equal("old", File.ReadAllText(Output));
        AssertClean();
    }

    [Fact]
    public async Task Timeout_RemovesPartialOutput()
    {
        var encoder = Encoder(new()
        {
            WriteOutputs = paths =>
            {
                File.WriteAllText(paths[0], "partial");
                throw new ProcessTimeoutException("timeout");
            }
        });
        await Assert.ThrowsAsync<ProcessTimeoutException>(() =>
            encoder.ConvertFileAsync(Input, Output, options: new AudioConversionOptions(AudioOutputFormat.Mp3), cancellationToken: TestToken));
        Assert.False(File.Exists(Output));
        AssertClean();
    }

    [Fact]
    public async Task Split_NoOverwriteChecksBothNamesBeforeEncoding()
    {
        File.WriteAllText(Right, "old");
        var process = new RecordingProcessExecutor();
        await Assert.ThrowsAsync<IOException>(() =>
            Channels(process).SplitAsync(Input, Output, new SplitOptions { Overwrite = false }, cancellationToken: TestToken));

        Assert.Empty(process.Commands);
        Assert.False(File.Exists(Left));
        Assert.Equal("old", File.ReadAllText(Right));
        AssertClean();
    }

    [Fact]
    public async Task Split_ValidatesBothBeforePublishingEither()
    {
        File.WriteAllText(Left, "old");
        var channels = Channels(new() { WriteOutputs = paths => File.Copy(Input, paths[0], true) });

        var error = await Assert.ThrowsAsync<OutputValidationException>(() =>
            channels.SplitAsync(Input, Output, cancellationToken: TestToken));

        Assert.Contains(Right, error.Message, StringComparison.Ordinal);
        Assert.Equal("old", File.ReadAllText(Left));
        Assert.False(File.Exists(Right));
        AssertClean();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Split_SecondPublishFails_RollsBackFirst(bool overwrite)
    {
        if (overwrite) File.WriteAllText(Left, "old");
        var channels = Channels(new()
        {
            WriteOutputs = paths =>
            {
                foreach (string path in paths) File.Copy(Input, path, true);
                if (overwrite)
                    Directory.CreateDirectory(Right);
                else
                    File.WriteAllText(Right, "competing writer");
            }
        });

        var error = await Record.ExceptionAsync(() =>
            channels.SplitAsync(Input, Output, new SplitOptions { Overwrite = overwrite }, cancellationToken: TestToken));

        Assert.True(error is IOException or UnauthorizedAccessException);
        if (overwrite)
        {
            Assert.Equal("old", File.ReadAllText(Left));
            Assert.True(Directory.Exists(Right));
        }
        else
        {
            Assert.False(File.Exists(Left));
            Assert.Equal("competing writer", File.ReadAllText(Right));
        }
        AssertClean();
    }

    [Theory]
    [InlineData("garbage", 0)]
    [InlineData("null", 0)]
    [InlineData("{}", 0)]
    [InlineData("garbage", 3)]
    public async Task Metadata_FileAndStreamUseSameErrors(string output, int exitCode)
    {
        var probe = Probe(new() { StandardOutput = output, ExitCode = exitCode, StandardError = "probe error" });
        using var input = File.OpenRead(Input);
        var fileError = await Assert.ThrowsAnyAsync<ProcessExecutionException>(() =>
            probe.GetAudioInfoAsync(Input, cancellationToken: TestToken));
        var streamError = await Assert.ThrowsAnyAsync<ProcessExecutionException>(() =>
            probe.GetAudioInfoAsync(input, "wav", cancellationToken: TestToken));

        Assert.Equal(fileError.GetType(), streamError.GetType());
        Assert.Equal(exitCode, streamError.ExitCode);
        Assert.Equal(exitCode, fileError.ExitCode);
        if (exitCode != 0)
        {
            var failure = Assert.IsType<ProcessExecutionResultException>(streamError);
            Assert.Equal("probe error", failure.Result.StandardError);
        }
        Assert.True(input.CanRead);
    }
}
