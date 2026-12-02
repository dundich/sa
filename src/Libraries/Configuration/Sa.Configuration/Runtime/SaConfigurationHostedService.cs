using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Sa.Configuration;

/// <summary>
/// Runs the optional start-up load and the optional periodic reload of the dynamic layers.
/// </summary>
/// <remarks>
/// The service is registered only when <see cref="SaConfigurationRuntimeOptions.InitialLoad"/> is not
/// <see cref="SaDynamicInitialLoad.Explicit"/> or
/// <see cref="SaConfigurationRuntimeOptions.DynamicReload"/> is on; a plain
/// <c>AddSaConfigurationRuntime</c> call registers no hosted service at all.
/// <para>
/// The start-up load runs in <see cref="StartingAsync"/>, i.e. before any
/// <see cref="IHostedService.StartAsync"/> — including the web host — so the database layer is in
/// place before the first request, and a failure fails the host start.
/// </para>
/// </remarks>
internal sealed partial class SaConfigurationHostedService(IServiceProvider services, SaConfigurationRuntimeOptions options)
    : IHostedLifecycleService, IDisposable
{
    private CancellationTokenSource? _polling;
    private Task? _pollingLoop;
    private CancellationTokenSource? _backgroundInit;
    private Task? _backgroundInitLoop;
    private ISaConfigurationReloader? _reloader;
    private ILogger? _logger;

    private ISaConfigurationReloader Reloader
        => _reloader ??= services.GetRequiredService<ISaConfigurationReloader>();

    private ILogger Logger
        => _logger ??= services.GetService<ILogger<SaConfigurationHostedService>>()
            ?? NullLogger<SaConfigurationHostedService>.Instance;

    public Task StartingAsync(CancellationToken cancellationToken) => options.InitialLoad switch
    {
        SaDynamicInitialLoad.Hosted => InitializeAsync(cancellationToken),
        SaDynamicInitialLoad.Background => StartBackgroundInitializationAsync(),
        _ => Task.CompletedTask
    };

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!options.DynamicReload || _pollingLoop is not null)
            return Task.CompletedTask;

        _polling = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _pollingLoop = PollAsync(_polling.Token);
        return Task.CompletedTask;
    }

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken)
        => StopBackgroundInitializationAsync(cancellationToken);

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await StopBackgroundInitializationAsync(cancellationToken).ConfigureAwait(false);

        if (_polling is null)
            return;

        await _polling.CancelAsync().ConfigureAwait(false);

        if (_pollingLoop is not null)
        {
            try
            {
                await _pollingLoop.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Shutdown: the loop observes the same cancellation.
            }
        }

        _polling.Dispose();
        _polling = null;
        _pollingLoop = null;
    }

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Reloader.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Log.InitialLoadFailed(Logger, exception);
            throw;
        }
    }

    private Task StartBackgroundInitializationAsync()
    {
        // Tracked and cancellable: an untracked Task.Run with CancellationToken.None could still be
        // querying the database after the host (and the container it resolves from) was disposed.
        var backgroundInit = new CancellationTokenSource();
        _backgroundInit = backgroundInit;
        _backgroundInitLoop = Task.Run(
            () => InitializeBackgroundAsync(backgroundInit.Token),
            CancellationToken.None);

        return Task.CompletedTask;
    }

    private async Task InitializeBackgroundAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Reloader.EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown: the host stopped before the background load finished.
        }
        catch (Exception exception)
        {
            Log.BackgroundInitialLoadFailed(Logger, exception);
        }
    }

    private async Task StopBackgroundInitializationAsync(CancellationToken cancellationToken)
    {
        if (_backgroundInit is null)
            return;

        await _backgroundInit.CancelAsync().ConfigureAwait(false);

        if (_backgroundInitLoop is not null)
        {
            try
            {
                // Bounded by the host's token: a data source that ignores cancellation must not
                // hold shutdown open forever.
                await _backgroundInitLoop.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The host deadline won; the task has already observed its own cancellation.
            }
        }

        _backgroundInit.Dispose();
        _backgroundInit = null;
        _backgroundInitLoop = null;
    }

    private async Task PollAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (options.DynamicReloadInitialDelay is { } delay)
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);

            using PeriodicTimer timer = new(options.DynamicReloadInterval);

            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    await Reloader.ReloadDynamicAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    // The provider keeps its previous snapshot; one failed poll must not kill the loop.
                    Log.PeriodicReloadFailed(Logger, exception);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
    }

    /// <summary>
    /// Releases the cancellation sources on container teardown. <see cref="StopAsync"/> normally
    /// already does this; the fallback keeps a host that only disposes the service from leaking them.
    /// </summary>
    public void Dispose()
    {
        // The normal path is StopAsync/StoppingAsync, which already cancels and nulls both. This
        // fallback still cancels before disposing so a host that only disposes the service does not
        // leave the background task waiting on an uncancelled token.
        _backgroundInit?.Cancel();
        _polling?.Cancel();

        _backgroundInit?.Dispose();
        _polling?.Dispose();
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 1001, Level = LogLevel.Error,
            Message = "The initial load of the dynamic configuration layers failed.")]
        public static partial void InitialLoadFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 1002, Level = LogLevel.Error,
            Message = "The background initial load of the dynamic configuration layers failed; the static configuration stays in effect.")]
        public static partial void BackgroundInitialLoadFailed(ILogger logger, Exception exception);

        [LoggerMessage(EventId = 1003, Level = LogLevel.Error,
            Message = "Periodic reload of the dynamic configuration layers failed; the previous snapshot stays in effect.")]
        public static partial void PeriodicReloadFailed(ILogger logger, Exception exception);
    }
}
