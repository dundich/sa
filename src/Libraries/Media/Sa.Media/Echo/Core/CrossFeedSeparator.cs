namespace Sa.Media.Echo.Core;

internal static class CrossFeedSeparator
{
    /// <summary>
    /// Runs the separation pipeline for the given options.
    /// </summary>
    /// <param name="options">The separation options.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <exception cref="ArgumentException">
    /// <see cref="AudioSeparationOptions.OutputPath"/> points at the input file itself.
    /// </exception>
    public static Task ExecuteAsync(AudioSeparationOptions options, CancellationToken cancellationToken = default)
    {
        // Аргументы проверяем до обращения к файловой системе: неверные опции должны падать
        // с ArgumentException/ArgumentNullException, а не с FileNotFoundException на чужом пути.
        // Проверки живут в не-async обёртке (S4457): асинхронная часть — ExecuteCoreAsync.
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.InputPath);

        if (options.SpectralMaskPower <= 0)
            throw new ArgumentException("--spectral-mask-power must be greater than zero", nameof(options));

        if (options.MaskFloor is < 0 or > 1)
            throw new ArgumentException("--mask-floor must be between zero and one", nameof(options));

        return ExecuteCoreAsync(options, cancellationToken);
    }

    private static async Task ExecuteCoreAsync(AudioSeparationOptions options, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string inputPath = Path.GetFullPath(options.InputPath);
        if (!File.Exists(inputPath)) throw new FileNotFoundException($"Input file not found: {inputPath}");

        bool isAggressive = options.Processing == EchoProcessingMode.Aggressive;

        var modeName = isAggressive
            ? "aggressive"
            : "linear";

        string inputDirectory = Path.GetDirectoryName(inputPath) ?? Directory.GetCurrentDirectory();
        string outputPath = Path.GetFullPath(options.OutputPath
            ?? Path.Combine(inputDirectory, $"{Path.GetFileNameWithoutExtension(inputPath)}_{modeName}.wav"));

        // Проверяем до создания каталога и до любого чтения: выход, совпадающий с входом,
        // в потоковых режимах открывается на запись (FileMode.Create) до конца первого прохода
        // и обрезает запись, которую ещё читает InvertWithGainAsync. Наблюдаемый результат —
        // IOException «file is being used by another process» и вход, урезанный до заголовка.
        EnsureNotSameFile(inputPath, outputPath);

        await using var input = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await ProcessAsync(new EchoInput(input), new EchoOutput(outputPath), options, cancellationToken);
    }

    internal static async Task ProcessAsync(EchoInput input, EchoOutput output, AudioSeparationOptions options,
        CancellationToken cancellationToken)
    {
        EchoAnalysis.HeadInfo head;
        EchoAnalysis.EstimateResult estimate;
        // Continue from the parsed header, including any data already buffered by the reader.
        await using (var reader = input.OpenReader())
        {
            head = EchoAnalysis.ReadHeadInfo(await reader.GetHeaderAsync(cancellationToken).ConfigureAwait(false));
            if (head.FrameCount == 0) throw new InvalidOperationException("Recording is too short to analyze");

            if (options.Processing == EchoProcessingMode.Aggressive)
            {
                await AggressiveMode.ExecuteAsync(reader, output, options, head, cancellationToken);
                return;
            }
            if (LinearMode.UseInMemory(options.Processing, head.TotalFrames))
            {
                await LinearMode.WriteInMemoryAsync(reader, output, head, options.DominanceThresholdDb, cancellationToken);
                return;
            }

            estimate = await EchoAnalysis.EstimateLeakageStreamingAsync(reader, head, options.DominanceThresholdDb, cancellationToken);
        }

        await LinearMode.WriteStreamingAsync(input, output, options.Processing, head.SampleRate, estimate, cancellationToken);
    }

    /// <summary>
    /// Вход и выход обязаны быть разными файлами: потоковые режимы открывают выход на запись
    /// (<see cref="FileMode.Create"/>) ещё до того, как дочитан вход, поэтому «выход поверх входа»
    /// уничтожает запись, а не разделяет её. Сравнение учитывает регистр только там, где его
    /// учитывает файловая система: на Linux <c>A.wav</c> и <c>a.wav</c> — разные файлы.
    /// </summary>
    private static void EnsureNotSameFile(string inputPath, string outputPath)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!string.Equals(inputPath, outputPath, comparison))
            return;

        throw new ArgumentException(
            $"{nameof(AudioSeparationOptions)}.{nameof(AudioSeparationOptions.OutputPath)} must point at a " +
            $"different file: input and output are both '{inputPath}'. The streaming modes create the " +
            "output before the input is fully read, so the recording would be truncated mid-pass.");
    }
}
