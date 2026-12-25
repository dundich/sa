using System.ComponentModel.DataAnnotations;

namespace Sa.Media.FFmpeg;

/// <summary>
/// Настройки библиотеки. Привязываются из конфигурации через <c>AddSaFFmpeg(b => b.FromConfiguration("Section"))</c>
/// и валидируются при старте хоста.
/// </summary>
/// <remarks>
/// Единственный тип конфигурации, обслуживаемый стандартным конвейером
/// <c>Microsoft.Extensions.Options</c>: <c>Configure</c> → <c>PostConfigure</c> (нормализация)
/// → валидация. Фабрика исполнителей принимает ровно этот тип, отдельной «настроечной» копии нет.
/// </remarks>
public sealed record FFmpegOptions
{
    /// <summary>
    /// Полный путь к исполняемому файлу ffmpeg. Если <c>null</c>, проверяются каталог приложения, бандл
    /// <c>sa/native</c> рядом с приложением, затем поиск в PATH.
    /// По умолчанию ffprobe ищется рядом с ffmpeg.
    /// </summary>
    public string? ExecutablePath { get; set; }

    /// <summary>Optional explicit path to ffprobe. Otherwise use the sibling of ffmpeg.</summary>
    public string? ProbeExecutablePath { get; set; }

    /// <summary>Maximum running FFmpeg commands per client, including raw commands.</summary>
    public int MaxConcurrentConversions { get; set; } = 4;

    /// <summary>Maximum running FFprobe commands per client.</summary>
    public int MaxConcurrentProbes { get; set; } = 8;

    /// <summary>Maximum waiting commands in each queue. Zero rejects contention immediately.</summary>
    public int MaxQueuedProcesses { get; set; } = 64;

    /// <summary>Maximum wait for a process slot. Zero means no wait. InfiniteTimeSpan disables the queue timer.</summary>
    public TimeSpan QueueTimeout { get; set; } = TimeSpan.FromSeconds(30);

    internal void Normalize()
    {
        ExecutablePath = NormalizePath(ExecutablePath);
        ProbeExecutablePath = NormalizePath(ProbeExecutablePath);
        WritableDirectory = NormalizePath(WritableDirectory);
    }

    private static string? NormalizePath(string? path)
        => string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path.Trim());

    private static void ValidateBinary(string? path, string name)
    {
        if (!string.IsNullOrWhiteSpace(path) && !File.Exists(path.Trim()))
            throw new ValidationException($"FFmpegOptions:{name} must point to an existing file: '{path}'.");
    }

    /// <summary>
    /// Каталог для временных и выходных файлов по умолчанию. Нужен там, где текущий рабочий
    /// каталог процесса недоступен на запись — в Windows-службах, в контейнерах с read-only rootfs,
    /// в системах, где CWD не задан. Создаётся, если отсутствует.
    /// <c>null</c> — использовать каталог по умолчанию вызывающего кода.
    /// </summary>
    public string? WritableDirectory { get; set; }

    /// <summary>
    /// Таймаут выполнения команд в секундах, от 0 до 4 294 967. <c>null</c> или <c>0</c> — использовать
    /// <see cref="Services.Constants.DefaultTimeout"/> (5 минут).
    /// </summary>
    public int? TimeoutSeconds { get; set; }

    /// <summary>
    /// Вычисленный таймаут на основе <see cref="TimeoutSeconds"/>, либо <c>null</c> — «по умолчанию».
    /// </summary>
    public TimeSpan? Timeout => TimeoutSeconds is > 0 ? TimeSpan.FromSeconds(TimeoutSeconds.Value) : null;

    /// <summary>
    /// Создаёт <see cref="WritableDirectory"/>, если он задан и ещё не существует.
    /// </summary>
    internal void EnsureWritableDirectory()
    {
        if (!string.IsNullOrWhiteSpace(WritableDirectory))
            Directory.CreateDirectory(WritableDirectory);
    }

    /// <summary>
    /// Проверяет настройки и выбрасывает <see cref="ValidationException"/> с описанием первой
    /// некорректной опции.
    /// </summary>
    /// <exception cref="ValidationException">Выбрасывается, если настройки некорректны.</exception>
    /// <remarks>
    /// Вызывается <see cref="FFmpegOptionsValidator"/> уже после нормализации, поэтому проверяются
    /// именно итоговые значения. Явные проверки вместо <c>ValidateDataAnnotations()</c>: тот помечен
    /// <c>RequiresUnreferencedCode</c> (IL2026) и ломает Native AOT.
    /// </remarks>
    public void Validate()
    {
        if (TimeoutSeconds is < 0 or > Services.ProcessDeadline.MaxSeconds)
        {
            throw new ValidationException($"FFmpegOptions:TimeoutSeconds must be between 0 and {Services.ProcessDeadline.MaxSeconds} or left unset.");
        }

        if (MaxConcurrentConversions <= 0)
            throw new ValidationException("FFmpegOptions:MaxConcurrentConversions must be positive.");
        if (MaxConcurrentProbes <= 0)
            throw new ValidationException("FFmpegOptions:MaxConcurrentProbes must be positive.");
        if (MaxQueuedProcesses < 0)
            throw new ValidationException("FFmpegOptions:MaxQueuedProcesses cannot be negative.");
        if (QueueTimeout != System.Threading.Timeout.InfiniteTimeSpan &&
            (QueueTimeout < TimeSpan.Zero || QueueTimeout > TimeSpan.FromMilliseconds(int.MaxValue)))
        {
            throw new ValidationException("FFmpegOptions:QueueTimeout must be infinite or between 0 and 2147483647 ms.");
        }

        ValidateBinary(ExecutablePath, nameof(ExecutablePath));
        ValidateBinary(ProbeExecutablePath, nameof(ProbeExecutablePath));

        // Каталог создаёт фабрика (EnsureWritableDirectory), так что его отсутствие — не ошибка
        // настройки; настоящая ошибка — путь, указывающий на *файл*, в этом случае CreateDirectory
        // роняет непонятное IOException при первом resolve.
        if (WritableDirectory is not null && File.Exists(WritableDirectory))
        {
            throw new ValidationException(
                "FFmpegOptions:WritableDirectory points to a file, not a directory. " +
                "Leave the option unset to use the default, or point it at a directory (it is created if missing).");
        }
    }
}
