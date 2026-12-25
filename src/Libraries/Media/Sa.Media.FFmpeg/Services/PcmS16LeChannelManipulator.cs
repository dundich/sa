namespace Sa.Media.FFmpeg.Services;

internal sealed class PcmS16LeChannelManipulator(
    IFFmpegExecutor ffmpeg,
    Func<IFFprobeExecutor> probe,
    string? writableDirectory = null)
    : IPcmS16LeChannelManipulator
{
    private static readonly SplitOptions SplitDefaults = new();
    private static readonly ChannelOptions JoinDefaults = new();

    private string ResolveOutput(string outputFileName)
        => Path.GetFullPath(OutputPaths.Resolve(outputFileName, writableDirectory));

    public Task<IReadOnlyList<string>> SplitAsync(string inputFileName, string outputFileName,
        SplitOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= SplitDefaults;
        options.Validate();
        return ProcessDeadline.RunAsync(options.Timeout,
            ct => SplitCoreAsync(inputFileName, outputFileName, options, ct),
            () => $"Split channels in '{inputFileName}'", cancellationToken);
    }

    private async Task<IReadOnlyList<string>> SplitCoreAsync(
        string inputFileName, string outputFileName, SplitOptions options, CancellationToken cancellationToken)
    {
        var channelSuffix = options.ChannelSuffix;
        var outputSampleRate = options.SampleRate;
        ArgumentNullException.ThrowIfNullOrWhiteSpace(inputFileName);
        ArgumentNullException.ThrowIfNullOrWhiteSpace(outputFileName);

        // Суффикс подставляется в имя выходного файла, а значит попадает в командную строку.
        FFmpegArgs.ValidateFileNameToken(channelSuffix, nameof(channelSuffix));

        // Получаем количество каналов из метаданных
        var (channels, _) = await probe().GetChannelsAndSampleRateAsync(inputFileName, cancellationToken)
            .ConfigureAwait(false);

        if (!channels.HasValue || channels.Value <= 0)
        {
            throw new ProcessExecutionException(0,
                $"Failed to determine the number of audio channels in '{inputFileName}'.");
        }

        if (channels > 2)
        {
            throw new NotSupportedException(
                $"Only mono (1 channel) and stereo (2 channels) audio formats are supported, but '{inputFileName}' has {channels}.");
        }

        var outFileExtension = Path.GetExtension(outputFileName) is { Length: > 0 } ext ? ext : ".wav";

        // Сначала разрешаем базовое имя (возможно, относительно WritableDirectory), и только
        // потом строим имена каналов: иначе возвращённые пути не совпадали бы с созданными файлами.
        string resolvedBase = ResolveOutput(outputFileName);
        string outFilePrefix = Path.Combine(
            Path.GetDirectoryName(resolvedBase) ?? string.Empty,
            Path.GetFileNameWithoutExtension(resolvedBase));

        if (channels == 1)
        {
            var file0 = $"{outFilePrefix}{channelSuffix}0{outFileExtension}";
            await ffmpeg.ConvertFileAsync(inputFileName, file0,
                new AudioConversionOptions { SampleRate = outputSampleRate, Channels = 1, Timeout = options.Timeout },
                options.Overwrite, cancellationToken).ConfigureAwait(false);
            return [file0];
        }

        var files = new[]
        {
            $"{outFilePrefix}{channelSuffix}0{outFileExtension}",
            $"{outFilePrefix}{channelSuffix}1{outFileExtension}"
        };

        FFmpegExecutor.CheckFiles(inputFileName, files[0]);
        FFmpegExecutor.CheckFiles(inputFileName, files[1]);
        var left = new StagedOutput(files[0], options.Overwrite);
        var right = new StagedOutput(files[1], options.Overwrite);
        var cmd = BuildSplitCommand(inputFileName, left.TemporaryPath, right.TemporaryPath, outputSampleRate);
        await new FileCommand(cmd, left, right).ExecuteAsync(ffmpeg.Raw, options.Timeout, cancellationToken).ConfigureAwait(false);

        return files;
    }


    public async Task<string> JoinAsync(string leftFileName, string rightFileName, string outputFileName,
        ChannelOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= JoinDefaults;
        options.Validate();
        var outputSampleRate = options.SampleRate;
        ArgumentNullException.ThrowIfNullOrWhiteSpace(leftFileName);
        ArgumentNullException.ThrowIfNullOrWhiteSpace(rightFileName);
        ArgumentNullException.ThrowIfNullOrWhiteSpace(outputFileName);

        string resolvedOutput = ResolveOutput(outputFileName);
        FFmpegExecutor.CheckFiles(leftFileName, resolvedOutput);
        FFmpegExecutor.CheckFiles(rightFileName, resolvedOutput);
        var output = new StagedOutput(resolvedOutput, options.Overwrite);
        var cmd = BuildJoinCommand(leftFileName, rightFileName, output.TemporaryPath, outputSampleRate);
        await new FileCommand(cmd, output).ExecuteAsync(ffmpeg.Raw, options.Timeout, cancellationToken).ConfigureAwait(false);

        return resolvedOutput;
    }

    #region Private command builders

    private static string BuildSplitCommand(
        string inputFileName,
        string left,
        string right,
        int? outputSampleRate)
    {
        var b = new ValueStringBuilder(Constants.StringBuilderInitialCapacity);
        b.Append(Constants.CleanBannerFlags);
        // Флаг перезаписи — после баннера, иначе он склеивается с ним в «-y-nostdin».
        b.Append(" -y");
        b.Append(" -i ");
        FFmpegArgs.AppendQuoted(ref b, inputFileName);
        b.Append(" -filter_complex \"[0:a]channelsplit=channel_layout=stereo[left][right]\" ");
        b.Append($"-map \"[left]\" {WavOutput(outputSampleRate, left)} ");
        b.Append($"-map \"[right]\" {WavOutput(outputSampleRate, right)}");
        return b.ToString();
    }

    private static string BuildJoinCommand(
        string leftFileName,
        string rightFileName,
        string outputFileName,
        int? outputSampleRate)
    {
        var b = new ValueStringBuilder(Constants.StringBuilderInitialCapacity);
        b.Append(Constants.CleanBannerFlags);
        b.Append(" -y");
        b.Append(" -i ");
        FFmpegArgs.AppendQuoted(ref b, leftFileName);
        b.Append(" -i ");
        FFmpegArgs.AppendQuoted(ref b, rightFileName);
        b.Append(" -filter_complex \"[0:a][1:a]amerge=inputs=2[a]\" -map \"[a]\" -ac 2 ");
        b.Append($"-acodec pcm_s16le -sample_fmt s16 {SampleRate(outputSampleRate)} -f wav ");
        b.Append(Constants.CleanWavOutputFlags);
        b.Append(' ');
        FFmpegArgs.AppendQuoted(ref b, outputFileName);
        return b.ToString();
    }

    /// <summary>
    /// Общий кусок для обоих выходов SplitAsync.
    /// Раньше здесь стоял «-f wav» без CleanWavOutputFlags, и на выходе получался WAV с
    /// LIST/INFO и data-размером 0xFFFFFFFF — то есть не воспроизводимый побайтово файл,
    /// в отличие от JoinAsync и всех ConvertToPcm*, которые эти флаги ставили.
    /// </summary>
    static string WavOutput(int? outputSampleRate, string outputFile)
    {
        var result = $"-acodec pcm_s16le -ac 1 -sample_fmt s16 {SampleRate(outputSampleRate)} -f wav {Constants.CleanWavOutputFlags} ";
        return result + FFmpegArgs.Quote(outputFile);
    }

    static string SampleRate(int? outputSampleRate) => outputSampleRate is { } r ? $"-ar {r}" : string.Empty;

    #endregion
}
