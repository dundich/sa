namespace Sa.Media.Echo.Core;

// Delay file creation until analysis has succeeded. Caller streams are borrowed.
internal sealed class EchoOutput
{
    private readonly Stream? _stream;
    private readonly string? _path;

    public EchoOutput(Stream stream) => _stream = stream;
    public EchoOutput(string path) => _path = path;

    public async Task WriteAsync(int sampleRate, ReadOnlyMemory<float> samples, CancellationToken cancellationToken)
    {
        await using var file = OpenFile();
        await WavIO.WriteWavFileAsync(file ?? _stream!, sampleRate, samples, cancellationToken).ConfigureAwait(false);
    }

    public async Task WriteAsync(int sampleRate, long frames, IAsyncEnumerable<ReadOnlyMemory<float>> samples, CancellationToken cancellationToken)
    {
        await using var file = OpenFile();
        await WavIO.WriteWavStreamAsync(file ?? _stream!, sampleRate, frames, samples, cancellationToken).ConfigureAwait(false);
    }

    private FileStream? OpenFile()
    {
        if (_path == null) return null;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        return new FileStream(_path, new FileStreamOptions
        {
            Access = FileAccess.Write,
            Mode = FileMode.Create,
            Share = FileShare.None,
            BufferSize = 1,
            Options = FileOptions.SequentialScan | FileOptions.Asynchronous
        });
    }
}
