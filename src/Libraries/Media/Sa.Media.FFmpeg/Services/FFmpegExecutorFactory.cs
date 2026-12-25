using Microsoft.Extensions.Logging;

namespace Sa.Media.FFmpeg.Services;

internal sealed class FFmpegExecutorFactory(
    FFmpegOptions options,
    IFFmpegLocator locator,
    IProcessExecutor process,
    ILoggerFactory? loggerFactory = null)
{
    private readonly QueuedProcessExecutor _encoder = new(process, "FFmpeg", options.MaxConcurrentConversions, options);
    private readonly QueuedProcessExecutor _probe = new(process, "FFprobe", options.MaxConcurrentProbes, options);
    private string? _encoderPath;

    internal string? WritableDirectory => options.WritableDirectory;

    private string EncoderPath => LazyInitializer.EnsureInitialized(ref _encoderPath,
        () => options.ExecutablePath ?? locator.FindFFmpegExecutablePath());

    public IFFmpegExecutor CreateEncoder()
    {
        var raw = CreateRaw(EncoderPath, _encoder);
        options.EnsureWritableDirectory();
        return new FFmpegExecutor(raw, options.WritableDirectory);
    }

    public IFFprobeExecutor CreateProbe()
    {
        var path = options.ProbeExecutablePath ?? locator.FindFFprobeExecutablePath(EncoderPath);
        return new FFprobeExecutor(CreateRaw(path, _probe), loggerFactory?.CreateLogger<FFprobeExecutor>());
    }

    private FFRawExecutor CreateRaw(string path, IProcessExecutor executor)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"Executable not found: '{path}'.", path);
        return new FFRawExecutor(executor, Path.GetFullPath(path), options.Timeout ?? Constants.DefaultTimeout);
    }
}
