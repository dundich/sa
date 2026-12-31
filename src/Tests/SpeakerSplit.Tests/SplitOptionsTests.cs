using Sa.Media.Onnx;
using Sa.Media.Onnx.Core;
using SpeakerSplitOnnx;

namespace SpeakerSplit.Tests;

public sealed class SplitOptionsTests
{
    [Fact]
    public void ShortCommand_UsesLocalSampleModels()
    {
        var options = SplitOptions.Parse(["audio.wav", "out", "--stats"]);
        Assert.NotNull(options);
        Assert.True(options.Stats);
        Assert.Equal("out", options.Output);
        Assert.Equal("models", Path.GetFileName(SplitOptions.DefaultModels()));
        Assert.Equal("Sa.Media.Onnx", Directory.GetParent(SplitOptions.DefaultModels())!.Name);
    }

    [Fact]
    public void SepFormer_EvenWithCache_RequiresLocalFileOnlyOnFirstOverlap()
    {
        string directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        using var model = new CpuModel(directory, "sepformer", directory);
        var error = Assert.Throws<FileNotFoundException>(() => ((ISpeakerModel)model).InferWindow(new float[1], TestContext.Current.CancellationToken));
        Assert.Equal(Path.Combine(directory, "sepformer.onnx"), error.FileName);
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public void Defaults_RunWithoutCacheOrStats()
    {
        var options = SplitOptions.Parse(["call.mp3", "models", "out"]);
        Assert.Equal(new SplitOptions("call.mp3", "models", "out", null, null, false), options);
    }

    [Fact]
    public void Flags_AllowOneThreadAndBothCacheForms()
    {
        var expected = new SplitOptions("call.wav", "models", "out", "private cache", 1, true);
        Assert.Equal(expected, SplitOptions.Parse(["call.wav", "models", "out", "--threads", "1", "--stats", "--cache", "private cache"]));
        Assert.Equal(expected, SplitOptions.Parse(["call.wav", "models", "out", "private cache", "--stats", "--threads", "1"]));
    }

    [Theory]
    [InlineData("--threads")]
    [InlineData("--threads", "0")]
    [InlineData("--threads", "999999")]
    [InlineData("--threads", "1", "--threads", "1")]
    [InlineData("--cache", "--stats")]
    [InlineData("cache", "--cache", "other")]
    [InlineData("--unknown")]
    public void InvalidFlags_FailBeforeProcessing(params string[] flags)
        => Assert.Null(SplitOptions.Parse(["call.wav", "models", "out", .. flags]));
}
