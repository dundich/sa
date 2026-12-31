using Sa.Media.Speakers.Onnx.Core;
using System.Buffers.Binary;

namespace Sa.MediaTests.Speakers;

public sealed class ModelStreamTests
{
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private sealed class Echo : ISpeakerModel
    {
        float[] ISpeakerModel.InferWindow(Memory<float> input, CancellationToken cancellationToken) => input.ToArray();
    }

    private sealed class Forward(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
    }

    private static Forward Samples(params float[] values)
    {
        byte[] bytes = new byte[values.Length * sizeof(float)];
        for (int i = 0; i < values.Length; i++)
            BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(i * sizeof(float)), values[i]);
        return new Forward(bytes);
    }

    private static ISpeakerModel Model { get; } = new Echo();

    [Fact]
    public async Task WindowSpansMultipleReads()
    {
        byte[] bytes = new byte[4097 * sizeof(float)];
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(4096 * sizeof(float)), -0.75f);
        using var input = new MemoryStream(bytes);
        var result = await Model.RunStreamAsync(input, 4097, 4097, TestToken).SingleAsync(TestToken);
        Assert.Equal(4097, result.Length);
        Assert.Equal(-0.75f, result[^1]);
    }

    [Fact]
    public async Task ShortReads_OverlapAndPaddedTail()
    {
        using var input = Samples(1, 2, 3, 4, 5, 6, 7);
        var results = await Model.RunStreamAsync(input, 4, 2, TestToken).ToListAsync(TestToken);
        Assert.Equal(3, results.Count);
        Assert.Equal(new float[] { 1, 2, 3, 4 }, results[0]);
        Assert.Equal(new float[] { 3, 4, 5, 6 }, results[1]);
        Assert.Equal(new float[] { 5, 6, 7, 0 }, results[2]);
    }

    [Fact]
    public async Task StopsAtWindowBoundaryAndLeavesStreamOpen()
    {
        using var input = Samples(1, 2, 3, 4, 5);
        var first = await Model.RunStreamAsync(input, 3, 3, TestToken).FirstAsync(TestToken);
        Assert.Equal(new float[] { 1, 2, 3 }, first);
        Assert.True(input.CanRead);
        var rest = await Model.RunStreamAsync(input, 2, 1, TestToken).SingleAsync(TestToken);
        Assert.Equal(new float[] { 4, 5 }, rest);
        Assert.False(await Model.RunStreamAsync(input, 2, 1, TestToken).AnyAsync(TestToken));
    }

    [Fact]
    public async Task RejectsTruncatedSamples()
    {
        using var input = new Forward([1, 2, 3]);
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
            await Model.RunStreamAsync(input, 2, 2, TestToken).FirstAsync(TestToken));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(1, 2)]
    public async Task ValidatesWindow(int size, int hop)
    {
        using var input = Samples(1);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await Model.RunStreamAsync(input, size, hop, TestToken).FirstAsync(TestToken));
    }

    [Fact]
    public async Task CancellationBetweenWindows()
    {
        using var input = Samples(1, 2);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        await using var windows = Model.RunStreamAsync(input, 1, 1, source.Token).GetAsyncEnumerator(TestToken);
        Assert.True(await windows.MoveNextAsync());
        await source.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await windows.MoveNextAsync());
    }
}
