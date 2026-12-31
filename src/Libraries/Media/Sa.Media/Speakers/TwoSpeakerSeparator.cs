namespace Sa.Media.Speakers;

/// <summary>
/// Offline separation of a mono conversation into two time-aligned tracks.
/// Both speakers must have some solo speech. Track order is arbitrary.
/// </summary>
public sealed class TwoSpeakerSeparator
{
    private readonly SemaphoreSlim? _limit;

    internal TwoSpeakerSeparator(ISpeakerModel segmentation, ISpeakerModel embedding, ISpeakerModel separation, SemaphoreSlim limit)
        : this(segmentation, embedding, separation) => _limit = limit;

    private readonly ISpeakerModel _segmentation;
    private readonly ISpeakerModel _embedding;
    private readonly ISpeakerModel _separation;

    /// <summary>Creates a separator using three caller-owned models.</summary>
    /// <param name="segmentation">Pyannote 3.0, 160000 samples at 16 kHz to 589 × 7 powerset scores.</param>
    /// <param name="embedding">Speaker encoder, variable length at 16 kHz to a fixed-size voice vector.</param>
    /// <param name="separation">SepFormer, N samples at 8 kHz to 2N interleaved samples.</param>
    public TwoSpeakerSeparator(ISpeakerModel segmentation, ISpeakerModel embedding, ISpeakerModel separation)
    {
        _segmentation = segmentation ?? throw new ArgumentNullException(nameof(segmentation));
        _embedding = embedding ?? throw new ArgumentNullException(nameof(embedding));
        _separation = separation ?? throw new ArgumentNullException(nameof(separation));
    }

    /// <summary>Separates normalized mono samples at 8 kHz.</summary>
    public (double[] First, double[] Second) Separate(double[] samples, CancellationToken cancellationToken)
        => Separate(samples, Wave.Rate, cancellationToken);

    /// <summary>
    /// Separates normalized mono samples at 4000–384000 Hz, preserving sample rate and length.
    /// Speech assignment is estimated. Pauses can be silent in both tracks.
    /// </summary>
    public (double[] First, double[] Second) Separate(double[] samples, int sampleRate, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(samples);
        cancellationToken.ThrowIfCancellationRequested();
        if (samples.Length == 0 || Array.Exists(samples, x => !double.IsFinite(x) || Math.Abs(x) > 1))
            throw new ArgumentException("Expected normalized samples in [-1, 1].", nameof(samples));

        _limit?.Wait(cancellationToken);
        try
        {
            var input = new SampleSource(samples, sampleRate);
            var writer = new TrackWriter(input);
            Process(input, writer, cancellationToken);
            return writer.Buffers;
        }
        finally
        {
            _limit?.Release();
        }
    }

    /// <summary>
    /// Processes a mono WAV in blocks and creates two new Float64 WAV files at the input rate.
    /// Existing files are never overwritten. The recording is analyzed before rendering starts.
    /// </summary>
    public async Task SeparateAsync(string inputPath, string firstPath, string secondPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var input = File.OpenRead(inputPath);
        using var first = File.Open(firstPath, FileMode.CreateNew);
        try
        {
            using var second = File.Open(secondPath, FileMode.CreateNew);
            try
            {
                await SeparateAsync(input, first, second, cancellationToken).ConfigureAwait(false);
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

    /// <summary>
    /// Reads a mono WAV at the current position. Writes two complete Float64 WAVs sequentially
    /// without seeking the outputs. A non-seekable input is spooled to a temporary file.
    /// Streams remain open. On failure discard any partial output. Inference and block I/O
    /// are synchronous. The streams must support synchronous reads or writes respectively.
    /// </summary>
    public Task SeparateAsync(Stream input, Stream first, Stream second, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        if (!input.CanRead || !first.CanWrite || !second.CanWrite)
            throw new ArgumentException("Expected readable input and two writable outputs.");
        if (ReferenceEquals(input, first) || ReferenceEquals(input, second) || ReferenceEquals(first, second))
            throw new ArgumentException("Three distinct streams are required.");
        return SeparateCoreAsync(input, first, second, cancellationToken);
    }

    private async Task SeparateCoreAsync(Stream input, Stream first, Stream second, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_limit != null) await _limit.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ProcessStreamsAsync(input, first, second, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _limit?.Release();
        }
    }

    private async Task ProcessStreamsAsync(Stream input, Stream first, Stream second, CancellationToken cancellationToken)
    {
        using var spool = input.CanSeek ? null : CreateSpool();
        if (spool != null)
        {
            await input.CopyToAsync(spool, cancellationToken).ConfigureAwait(false);
            spool.Position = 0;
        }
        var source = await SampleSource.OpenAsync(spool ?? input, cancellationToken).ConfigureAwait(false);
        Process(source, new TrackWriter(source, first, second), cancellationToken);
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

    private void Process(SampleSource source, TrackWriter writer, CancellationToken cancellationToken)
    {
        var input = new AnalysisSource(source);
        var tensor = new ModelInput();
        var (activity, profiles) = Diarizer.Analyze(input, tensor, _segmentation, _embedding, cancellationToken);
        var splitter = new OverlapSeparator(_separation, _embedding, profiles, tensor);
        Tracks.Render(input, activity, splitter.Split, writer, cancellationToken);
    }
}
