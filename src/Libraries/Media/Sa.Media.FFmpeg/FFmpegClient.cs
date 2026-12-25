using Sa.Media.FFmpeg.Services;

namespace Sa.Media.FFmpeg;

/// <summary>One set of FFmpeg services. Inject this client or create it explicitly without a container.</summary>
public sealed class FFmpegClient
{
    private readonly Func<IFFmpegExecutor> _encoderFactory;
    private readonly Func<IFFprobeExecutor> _probeFactory;
    private readonly Func<IPcmS16LeChannelManipulator> _channelsFactory;
    private IFFmpegExecutor? _encoder;
    private IFFprobeExecutor? _probe;
    private IPcmS16LeChannelManipulator? _channels;

    internal FFmpegClient(Func<IFFmpegExecutor> encoder, Func<IFFprobeExecutor> probe,
        Func<IPcmS16LeChannelManipulator>? channels, string? directory)
    {
        _encoderFactory = encoder;
        _probeFactory = probe;
        _channelsFactory = channels ?? (() => new PcmS16LeChannelManipulator(Encoder, () => Probe, directory));
    }

    /// <summary>Creates a standalone client from a snapshot of the options. Binary discovery is lazy.</summary>
    public static FFmpegClient Create(FFmpegOptions? options = null)
    {
        var settings = options is null ? new FFmpegOptions() : options with { };
        settings.Normalize();
        settings.Validate();
        var factory = new FFmpegExecutorFactory(settings, new FFmpegLocator(), IProcessExecutor.Default);
        return new FFmpegClient(factory.CreateEncoder, factory.CreateProbe, null, settings.WritableDirectory);
    }

    /// <summary>Check both binaries in parallel without caching. Each deadline includes queue wait and defaults to five seconds.</summary>
    /// <remarks>Each tool runs with -version. Expected discovery and command failures are returned separately.
    /// Caller cancellation propagates with its original token. Codec support is not tested.</remarks>
    /// <exception cref="ArgumentOutOfRangeException">The timeout is nonpositive or exceeds the runtime timer range.</exception>
    public Task<FFmpegAvailability> CheckAvailabilityAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(5);
        if (limit <= TimeSpan.Zero || limit > TimeSpan.FromMilliseconds(uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        return AvailabilityCheck.RunAsync(this, limit, cancellationToken);
    }

    /// <summary>File and stream conversions.</summary>
    public IFFmpegExecutor Encoder => LazyInitializer.EnsureInitialized(ref _encoder, _encoderFactory);

    /// <summary>Media metadata and channel information.</summary>
    public IFFprobeExecutor Probe => LazyInitializer.EnsureInitialized(ref _probe, _probeFactory);

    /// <summary>Split and join WAV channels.</summary>
    public IPcmS16LeChannelManipulator Channels => LazyInitializer.EnsureInitialized(ref _channels, _channelsFactory);
}
