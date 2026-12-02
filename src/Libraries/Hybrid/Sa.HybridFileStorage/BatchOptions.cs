namespace Sa.HybridFileStorage;

/// <summary>
/// Опции для пакетных операций.
/// </summary>
public sealed class BatchOptions
{
    /// <summary>
    /// Максимальное количество параллельных операций. По умолчанию: 4.
    /// </summary>
    public int MaxDegreeOfParallelism { get; set; } = 4;

    /// <summary>
    /// Продолжать выполнение при ошибках в отдельных элементах. По умолчанию: true.
    /// </summary>
    public bool ContinueOnError { get; set; } = true;

    /// <summary>
    /// Таймаут на одну операцию (нулевое значение = без таймаута).
    /// </summary>
    public TimeSpan OperationTimeout { get; set; } = TimeSpan.Zero;

    /// <summary>
    /// Прогресс-коллбэк: сообщает о завершении каждой операции (успех/ошибка).
    /// </summary>
    public IProgress<BatchOperationProgress>? Progress { get; set; }

    /// <summary>
    /// Validates the values before they reach <see cref="ParallelOptions"/> and the timeout source.
    /// </summary>
    internal void Validate()
    {
        if (MaxDegreeOfParallelism == 0 || MaxDegreeOfParallelism < -1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(MaxDegreeOfParallelism),
                MaxDegreeOfParallelism,
                "MaxDegreeOfParallelism must be -1 (no limit) or greater than zero.");
        }

        if (OperationTimeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(OperationTimeout),
                OperationTimeout,
                "OperationTimeout must not be negative.");
        }
    }
}
