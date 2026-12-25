namespace Sa.Media.FFmpeg;

/// <summary>
/// The command failed or produced unusable output.
/// </summary>
public class ProcessExecutionException(int exitCode, string message, Exception? inner = null)
    : Exception(message, inner)
{
    /// <summary>
    /// Process exit code. Zero means the command completed but the result failed validation.
    /// </summary>
    public int ExitCode { get; } = exitCode;
}

/// <summary>
/// Процесс завершился с ненулевым кодом возврата, и вызывающая сторона попросила бросить
/// исключение (<c>throwOnError: true</c>). Несёт stderr — он и объясняет, что пошло не так.
/// </summary>
public sealed class ProcessExecutionResultException(ProcessExecutionResult result, string? commandLine = null)
    : ProcessExecutionException(result.ExitCode, $"Process failed (exit={result.ExitCode})"
                + (string.IsNullOrEmpty(commandLine) ? "" : $": {commandLine}")
                + $"{Environment.NewLine}{result.StandardError}")
{
    /// <summary>Результат выполнения процесса, из которого извлечён код возврата и stderr.</summary>
    public ProcessExecutionResult Result { get; } = result;

    /// <summary>Команда, которая завершилась с ошибкой. Для диагностики и логирования.</summary>
    public string? CommandLine { get; } = commandLine;
}

/// <summary>Не удалось запустить процесс (например, исполняемого файла нет).</summary>
public sealed class ProcessStartException : IOException
{
    /// <summary>Creates a process startup failure with the supplied message.</summary>
    public ProcessStartException(string message) : base(message) { }

    internal ProcessStartException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Процесс не уложился в <c>timeout</c>. Никогда не бросается для отмены вызывающей стороной:
/// для неё тип исключения — <see cref="OperationCanceledException"/>. Различать их важно,
/// потому что отмена пользователя и истечение таймаута требуют разной реакции.
/// </summary>
public sealed class ProcessTimeoutException(string message, Exception? inner = null)
    : TimeoutException(message, inner)
{
}

/// <summary>All process slots and waiting places were occupied. No process was started.</summary>
public sealed class ProcessQueueFullException(string message) : InvalidOperationException(message);

/// <summary>The command timed out before acquiring a process slot.</summary>
public sealed class ProcessQueueTimeoutException(string message) : TimeoutException(message);

/// <summary>A successful process produced unusable output. ExitCode is zero.</summary>
public sealed class OutputValidationException(string message, Exception? inner = null)
    : ProcessExecutionException(0, message, inner);
