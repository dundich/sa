using System.Diagnostics;
using System.Runtime.ExceptionServices;

namespace Sa.Classes;

/// <summary>
/// Фоновое продление блокировки по таймеру.
/// <para>
/// Если <c>extendLocked</c> бросает исключение, продление <b>прекращается навсегда</b>, а
/// блокировка истекает — то есть её начинает ждать кто-то другой, пока текущий владелец
/// считает, что работает под замком. Поэтому ошибка не глотается: она копится и
/// выбрасывается из <see cref="LockRenewerHandle.DisposeAsync"/>. Раньше здесь стоял
/// <c>Debug.WriteLine</c>, который в Release вырезается целиком: цикл тихо умирал после
/// первого же сбоя, и про это не узнавал никто.
/// </para>
/// </summary>
internal static class LockRenewer
{
    public static LockRenewerHandle KeepLocked(
        TimeSpan lockExpiration,
        Func<CancellationToken, Task> extendLocked,
        bool blockImmediately = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lockExpiration, TimeSpan.Zero, nameof(lockExpiration));

        return new LockRenewerHandle(lockExpiration, extendLocked, blockImmediately, cancellationToken);
    }

    /// <summary>
    /// Polls <paramref name="predicate"/> until it returns <see langword="true"/>,
    /// <paramref name="timeout"/> elapses, or <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> only if the predicate was satisfied. A timeout and a cancellation
    /// both report <see langword="false"/> — cancellation is not an error here.
    /// </returns>
    /// <remarks>
    /// The wait between polls is bounded by the time left, and the deadline is checked before each
    /// poll. The loop used to sleep a full <paramref name="pollInterval"/> and only then re-check
    /// <c>sw.Elapsed &lt; timeout</c>, so a 1 s poll with a 100 ms timeout still took a second and
    /// ran the predicate past the deadline. It also built a <see cref="PeriodicTimer"/> for what
    /// is a single sleep, which rejected a non-positive interval with an
    /// <see cref="ArgumentOutOfRangeException"/> of its own instead of the documented one.
    /// </remarks>
    public static Task<bool> WaitForConditionAsync(
        Func<CancellationToken, Task<bool>> predicate,
        TimeSpan timeout,
        TimeSpan? pollInterval = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(predicate);

        TimeSpan interval = pollInterval ?? DefaultPollInterval;
        if (interval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(pollInterval), interval, "Poll interval must be > 0.");
        if (timeout < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout), timeout, "Timeout must be ≥ 0.");

        return WaitForConditionCoreAsync(predicate, timeout, interval, cancellationToken);
    }

    /// <summary>
    /// The polling loop of <see cref="WaitForConditionAsync"/>, entered with the arguments already
    /// validated and <paramref name="interval"/> resolved.
    /// </summary>
    private static async Task<bool> WaitForConditionCoreAsync(
        Func<CancellationToken, Task<bool>> predicate,
        TimeSpan timeout,
        TimeSpan interval,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();

        try
        {
            while (true)
            {
                if (sw.Elapsed >= timeout)
                    return false;

                if (!cancellationToken.IsCancellationRequested
                    && await predicate(cancellationToken).ConfigureAwait(false))
                {
                    return true;
                }

                // Не хватает времени ещё на один полный цикл опроса. Не стоит ни делать ещё один
                // вызов предиката, ни ждать остаток в теле цикла: Task.Delay(remaining) с крошечным
                // remaining мог бы сработать раньше, чем sw пересеёт timeout, и цикл разогнал бы
                // tight-loop (уже было 4885 вызовов за один прогон). Поэтому остаток дожидается
                // отдельным циклом: он не делает новых вызовов предиката, а выходит, как только
                // sw переступает boundary. Task.Delay ждёт не меньше заданного, так что
                // несколько коротких ожиданий здесь сходятся за пару итераций, а не в бесконечность.
                TimeSpan remaining = timeout - sw.Elapsed;
                if (remaining <= TimeSpan.Zero)
                    return false;

                if (remaining < interval)
                {
                    await WaitOutRemainingAsync(sw, timeout, cancellationToken).ConfigureAwait(false);
                    return false;
                }

                await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            /* ignore */
        }

        return false;
    }

    /// <summary>
    /// Sleeps out what is left before <paramref name="timeout"/> without polling the predicate
    /// again, so a remainder shorter than a poll interval cannot turn into a poll loop.
    /// </summary>
    private static async Task WaitOutRemainingAsync(Stopwatch sw, TimeSpan timeout, CancellationToken cancellationToken)
    {
        while (sw.Elapsed < timeout)
        {
            await Task.Delay(timeout - sw.Elapsed, cancellationToken).ConfigureAwait(false);
        }
    }

    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(10);
}

/// <summary>
/// Живой держатель блокировки. Освобождает таймер и, если продление упало, сообщает об этом
/// при освобождении.
/// </summary>
internal sealed class LockRenewerHandle : IDisposable, IAsyncDisposable
{
    private readonly PeriodicTimer _timer;

    /// <summary>
    /// Гасит цикл продления. Свой, а не токен вызывающего: освобождение держателя обязано
    /// останавливать фоновое продление само по себе, иначе вызывающий, который отменил
    /// токен где-то ещё, держал бы блокировку живой.
    /// </summary>
    private readonly CancellationTokenSource _stopping = new();

    /// <summary>
    /// Живёт столько же, сколько цикл: освобождать раньше нельзя, на отменённом
    /// <see cref="CancellationTokenSource"/> токен продолжает «отменён», но регистрация
    /// новых обработчиков бросает <see cref="ObjectDisposedException"/>.
    /// </summary>
    private readonly CancellationTokenSource _linkedCts;

    private readonly Task _task;

    /// <summary>
    /// Признак того, что очистка уже запущена. Оба вида освобождения приводят к одному
    /// асинхронному сценарию: он гасит цикл, дожидается его завершения и только после этого
    /// освобождает источники отмены. Синхронный <see cref="Dispose"/> запускает его, но не
    /// ждёт, а <see cref="DisposeAsync"/> ждёт общего результата, поэтому повторный или
    /// параллельный вызов не возвращается раньше фактической очистки.
    /// </summary>
    private int _cleanupStarted;

    private readonly TaskCompletionSource _cleanupCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Ошибка шага очистки, если она возникла (например, из обработчика отмены). Хранится
    /// здесь, чтобы синхронный путь не оставил её необработанной в отброшенной задаче.
    /// </summary>
    private Exception? _cleanupError;

    /// <summary>
    /// Первая ошибка продления, если оно упало. <c>null</c>, пока блокировка продлевается
    /// или отменена штатно.
    /// </summary>
    public Exception? RenewalError { get; private set; }

    public LockRenewerHandle(
        TimeSpan lockExpiration,
        Func<CancellationToken, Task> extendLocked,
        bool blockImmediately,
        CancellationToken cancellationToken)
    {
        _timer = new PeriodicTimer(lockExpiration);
        _linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);

        // CancellationToken.None, а не cancellationToken: с уже отменённым токеном Task.Run
        // создал бы Canceled-задачу, и extendLocked при blockImmediately не выполнился бы
        // ни разу — тихий пропуск первого продления.
        _task = Task.Run(() => RenewLoopAsync(extendLocked, blockImmediately, _linkedCts.Token), CancellationToken.None);
    }

    private async Task RenewLoopAsync(
        Func<CancellationToken, Task> extendLocked,
        bool blockImmediately,
        CancellationToken cancellationToken)
    {
        try
        {
            if (blockImmediately)
            {
                await extendLocked(cancellationToken).ConfigureAwait(false);
            }

            while (await _timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await extendLocked(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Штатная отмена — не ошибка.
        }
        catch (OperationCanceledException oce)
        {
            // Токен не отменён, а extendLocked вернул OCE: отмена на стороне команды (Npgsql
            // бросает его из Command.Cancel, например при снятии блокировки строки), а не
            // наш таймаут. Продление всё равно не состоялось, то есть блокировка потеряна, —
            // но по другой причине, и в логе это должно читаться иначе.
            RenewalError = new LockRenewalException(
                "Lock renewal was cancelled by the extension call itself rather than by shutdown.",
                oce);
            Debug.WriteLine(RenewalError);
        }
        catch (Exception e)
        {
            RenewalError = e;
            Debug.WriteLine(e);
        }
    }

    public void Dispose()
    {
        // Запускаем общую очистку, но не ждём: Dispose не должен блокироваться на
        // продолжениях внутри extendLocked. Источники отмены освободит сама очистка,
        // когда цикл действительно завершится.
        _ = StartCleanup();
    }

    public async ValueTask DisposeAsync()
    {
        await StartCleanup().ConfigureAwait(false);

        if (_cleanupError is not null)
        {
            ExceptionDispatchInfo.Capture(_cleanupError).Throw();
        }

        // Повторное освобождение тоже сообщает об ошибке: вызывающий мог не обработать её
        // в первый раз, и молчаливое «уже освобождено» сделало бы потерю блокировки незаметной.
        if (RenewalError != null)
        {
            // Не двойная обёртка: ветка отмены на стороне команды уже сформулировала
            // LockRenewalException с точным объяснением, заворачивать его в ещё один
            // значило бы спрятать эту формулировку за общим текстом.
            throw RenewalError as LockRenewalException
                ?? new LockRenewalException(
                    "Lock renewal has failed and the lock was no longer being extended.", RenewalError);
        }
    }

    /// <summary>
    /// Запускает очистку ровно один раз и возвращает общий сигнал её завершения. Все
    /// вызывающие освобождения ждут один и тот же результат: иначе один из них вернулся бы,
    /// пока цикл ещё работает или источники отмены ещё не освобождены.
    /// </summary>
    private Task StartCleanup()
    {
        if (Interlocked.CompareExchange(ref _cleanupStarted, 1, 0) == 0)
        {
            _ = CleanupAsync();
        }

        return _cleanupCompleted.Task;
    }

    private async Task CleanupAsync()
    {
        Exception? cleanupError = null;

        Task cancelTask;
        try
        {
            // CancelAsync, а не Cancel, чтобы синхронный Dispose не блокировался на
            // продолжениях внутри extendLocked. DisposeAsync ждёт тот же результат ниже.
            cancelTask = _stopping.CancelAsync();
        }
        catch (Exception ex)
        {
            cleanupError = ex;
            cancelTask = Task.CompletedTask;
        }
        finally
        {
            _timer.Dispose();
        }

        try
        {
            await cancelTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            cleanupError ??= ex;
        }

        try
        {
            await _task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            cleanupError ??= ex;
        }

        try
        {
            // Цикл гарантированно завершён, значит токен больше никем не используется, а
            // связанный CTS держит регистрацию на токене вызывающего — её надо снять.
            try
            {
                _linkedCts.Dispose();
            }
            catch (Exception ex)
            {
                cleanupError ??= ex;
            }

            try
            {
                _stopping.Dispose();
            }
            catch (Exception ex)
            {
                cleanupError ??= ex;
            }
        }
        finally
        {
            _cleanupError = cleanupError;
            _cleanupCompleted.TrySetResult();
        }
    }
}

/// <summary>
/// Продление блокировки оборвалось ошибкой: блокировка истекла, её может забрать другой владелец.
/// </summary>
/// <param name="message">Описание потери блокировки.</param>
/// <param name="inner">
/// Причина, если продление упало с исключением. <see langword="null"/>, когда провайдер просто
/// вернул «ничего не продлено» — это не сбой вызова, а факт: аренда уже не наша.
/// </param>
internal sealed class LockRenewalException(string message, Exception? inner = null) : Exception(message, inner);
