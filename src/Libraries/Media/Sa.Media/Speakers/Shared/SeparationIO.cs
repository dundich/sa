namespace Sa.Media.Speakers.Shared;

internal static class SeparationIO
{
    public static async Task SeparateAsync(string inputPath, string firstPath, string secondPath,
        Action<SampleSource, TrackWriter, CancellationToken> process, SemaphoreSlim? limit, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var input = File.OpenRead(inputPath);
        using var first = File.Open(firstPath, FileMode.CreateNew);
        try
        {
            using var second = File.Open(secondPath, FileMode.CreateNew);
            try
            {
                await SeparateAsync(input, first, second, process, limit, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                second.Dispose();
                File.Delete(secondPath);
                throw;
            }
        }
        catch
        {
            first.Dispose();
            File.Delete(firstPath);
            throw;
        }
    }

    public static Task SeparateAsync(Stream input, Stream first, Stream second,
        Action<SampleSource, TrackWriter, CancellationToken> process, SemaphoreSlim? limit, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        if (!input.CanRead || !first.CanWrite || !second.CanWrite)
            throw new ArgumentException("Expected readable input and two writable outputs.");
        if (ReferenceEquals(input, first) || ReferenceEquals(input, second) || ReferenceEquals(first, second))
            throw new ArgumentException("Three distinct streams are required.");
        return SeparateCoreAsync(input, first, second, process, limit, cancellationToken);
    }

    private static async Task SeparateCoreAsync(Stream input, Stream first, Stream second,
        Action<SampleSource, TrackWriter, CancellationToken> process, SemaphoreSlim? limit, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (limit != null) await limit.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ProcessStreamsAsync(input, first, second, process, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            limit?.Release();
        }
    }

    private static async Task ProcessStreamsAsync(Stream input, Stream first, Stream second,
        Action<SampleSource, TrackWriter, CancellationToken> process, CancellationToken cancellationToken)
    {
        using var spool = input.CanSeek ? null : CreateSpool();
        if (spool != null)
        {
            await input.CopyToAsync(spool, cancellationToken).ConfigureAwait(false);
            spool.Position = 0;
        }
        var source = await SampleSource.OpenAsync(spool ?? input, cancellationToken).ConfigureAwait(false);
        process(source, new TrackWriter(source, first, second), cancellationToken);
    }

    private static FileStream CreateSpool()
    {
        FileStreamOptions options = new()
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), options);
    }
}
