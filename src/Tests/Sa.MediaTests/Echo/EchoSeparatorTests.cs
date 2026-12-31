using Microsoft.Extensions.DependencyInjection;
using Sa.Media.Echo;
using Sa.Media.Echo.Core;

namespace Sa.MediaTests.Echo;

public sealed class EchoSeparatorTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(EchoProcessingMode.Auto, false)]
    [InlineData(EchoProcessingMode.MaximumSpeed, true)]
    [InlineData(EchoProcessingMode.MinimumMemory, false)]
    [InlineData(EchoProcessingMode.MinimumMemoryFastNormalize, true)]
    [InlineData(EchoProcessingMode.Aggressive, false)]
    public async Task Streams_MatchFilesAndPreservePrefixes(EchoProcessingMode mode, bool forwardOnly)
    {
        using TempDirectory directory = new();
        string source = WavTestData.CreateCrossTalkStereo(directory.Path, sampleRate: 8000, streamingDataSize: true);
        string target = directory.Combine("out.wav");
        using var provider = new ServiceCollection().AddKeyedSaEcho("call", o => o.Processing = mode).BuildServiceProvider();
        var echo = provider.GetRequiredKeyedService<IEchoSeparator>("call");
        await echo.SeparateAsync(source, target, TestToken);

        using var input = new MemoryStream();
        input.WriteByte(42);
        input.Write(await File.ReadAllBytesAsync(source, TestToken));
        input.Position = 1;
        using var output = new MemoryStream();
        output.WriteByte(17);
        using var forward = new ForwardStream(input.ToArray()[1..]);
        using var destination = new ForwardStream();
        await echo.SeparateAsync(forwardOnly ? forward : input, forwardOnly ? destination : output, TestToken);

        var expected = await File.ReadAllBytesAsync(target, TestToken);
        Assert.True(input.CanRead && forward.CanRead);
        Assert.True(output.CanWrite && destination.CanWrite);
        Assert.Equal(17, output.GetBuffer()[0]);
        Assert.Equal(expected, forwardOnly ? destination.ToArray() : output.ToArray()[1..]);
        if (!forwardOnly) Assert.Equal(expected.Length + 1, output.Position);
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(8000)]
    public async Task ExactStreaming_MatchesBothChannelsAcrossBatchesAndPartialWindow(int rate)
    {
        using TempDirectory directory = new();
        string source = WavTestData.CreateCrossTalkStereo(directory.Path, sampleRate: rate, seconds: 6.037);
        using var input = new MemoryStream(await File.ReadAllBytesAsync(source, TestToken));
        using var expected = new MemoryStream();
        using var actual = new MemoryStream();
        var buffered = new EchoSeparator(new EchoOptions { Processing = EchoProcessingMode.MaximumSpeed });
        var streaming = new EchoSeparator(new EchoOptions { Processing = EchoProcessingMode.MinimumMemory });
        await buffered.SeparateAsync(input, expected, TestToken);
        input.Position = 0;
        await streaming.SeparateAsync(input, actual, TestToken);

        Assert.Equal(input.Length, actual.Length);
        Assert.Equal(expected.ToArray(), actual.ToArray());
    }

    [Theory]
    [InlineData(EchoProcessingMode.MaximumSpeed, 1)]
    [InlineData(EchoProcessingMode.Aggressive, 1)]
    [InlineData(EchoProcessingMode.MinimumMemoryFastNormalize, 2)]
    [InlineData(EchoProcessingMode.MinimumMemory, 3)]
    public async Task ReusesBufferedHeaderAndReadsOnlyRequiredPasses(EchoProcessingMode mode, int passes)
    {
        using TempDirectory directory = new();
        string source = WavTestData.CreateCrossTalkStereo(directory.Path, sampleRate: 8000);
        using var input = new CountingStream(await File.ReadAllBytesAsync(source, TestToken));
        using var output = new MemoryStream();
        var echo = new EchoSeparator(new EchoOptions { Processing = mode });
        await echo.SeparateAsync(input, output, TestToken);
        Assert.Equal(passes * input.Length, input.BytesRead);
    }

    private sealed class CountingStream(byte[] data) : MemoryStream(data)
    {
        public long BytesRead { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            int read = await base.ReadAsync(buffer, cancellationToken);
            BytesRead += read;
            return read;
        }
    }

    [Fact]
    public async Task DefaultService_RejectsAliasingAndPreservesCancellation()
    {
        using var provider = new ServiceCollection().AddSaEcho().BuildServiceProvider();
        var echo = provider.GetRequiredService<IEchoSeparator>();
        Assert.Same(echo, provider.GetRequiredService<IEchoSeparator>());
        Assert.Null(provider.GetService<EchoSeparator>());
        using var input = new MemoryStream();
        using var output = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentException>(() => echo.SeparateAsync(input, input, TestToken));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        stop.Cancel();
        var streams = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => echo.SeparateAsync(input, output, stop.Token));
        var files = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => echo.SeparateAsync("missing.wav", null, stop.Token));
        Assert.Equal(stop.Token, streams.CancellationToken);
        Assert.Equal(stop.Token, files.CancellationToken);
        Assert.Equal(0, output.Length);
    }

    private sealed class ForwardStream : MemoryStream
    {
        public ForwardStream() { }
        public ForwardStream(byte[] data) : base(data) { }
        public override bool CanSeek => false;
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }
        public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();
    }
}
