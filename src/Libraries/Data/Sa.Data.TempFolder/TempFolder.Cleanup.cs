using Sa.Classes;
using Sa.Data.TempFolder.Cleanup;
using System.Security;

namespace Sa.Data.TempFolder;

internal sealed partial class TempFolder
{
    /// <inheritdoc />
    public async ValueTask<int> CleanupExpiredAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();

        if (_options.ReadOnly)
        {
            Log.CleanupSkippedReadOnly(_logger, Name);
            return 0;
        }

        await ScanVolumeBeforeCleanupAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        ThrowIfDisposed();

        // Deliberately *after* the scan: the measurement only reports and deletes nothing, so a
        // disabled cleanup must not switch volume tracking off (with the default
        // VolumeScanInterval = 0 the pre-cleanup scan is its only trigger).
        if (!_options.CleanupEnabled)
        {
            Log.CleanupDisabled(_logger, Name);
            return 0;
        }

        // Deletion yields to activity: the pass does not start while a read or write is in
        // flight (TryEnterCleanup → null → this pass is cancelled, the next interval retries),
        // and an arriving operation cancels pass.Token — the deletion then ends by cancellation
        // at its next checkpoint instead of racing the operation.
        using var pass = _cleanupGate.TryEnterCleanup(cancellationToken);

        if (pass is null)
        {
            Log.CleanupPassCancelled(_logger, Name);
            return 0;
        }

        return await DeleteCandidatesAsync(pass, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs the pre-cleanup volume measurement when tracking is on. Reporting only: a busy
    /// instance skips the walk, and a failed measurement never loses the cleanup pass.
    /// </summary>
    private async ValueTask ScanVolumeBeforeCleanupAsync(CancellationToken cancellationToken)
    {
        if (!ShouldTrackVolume())
        {
            return;
        }

        // Cheap pre-check: when activity is in flight the pass below cannot start anyway, so
        // a full tree walk would be pure waste. A measurement is reporting only, so it does
        // not depend on the pass.
        if (_cleanupGate.IsBusy)
        {
            Log.VolumeScanSkippedBusy(_logger, Name);
            return;
        }

        try
        {
            await _volumeScanner.ScanAsync(_options, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            // Age-based cleanup does not depend on the measurement — never lose the pass to it.
            Log.VolumeScanBeforeCleanupFailed(_logger, ex, Name);
        }
    }

    /// <summary>
    /// Deletes one pass's candidates under <paramref name="pass"/>, honouring the per-pass budget
    /// and reporting the outcome. An arriving activity ends the pass by cancellation and returns
    /// the partial count.
    /// </summary>
    private async ValueTask<int> DeleteCandidatesAsync(
        CleanupGate.CleanupLease pass, CancellationToken cancellationToken)
    {
        var deleted = 0;
        var skipped = 0;

        try
        {
            var selected = TrySelectCandidates(out var candidates);
            cancellationToken.ThrowIfCancellationRequested();
            if (!selected)
            {
                return 0;
            }

            // The instance — not the strategy — owns the per-pass budget: a custom strategy that
            // returns more candidates is truncated here, so one pass can never run unbounded.
            var budget = Math.Max(_options.MaxFoldersPerPass, 0);

            foreach (var path in candidates.Take(budget))
            {
                var outcome = await DeleteCandidateAsync(path, pass.Token).ConfigureAwait(false);

                if (outcome == CandidateOutcome.Deleted)
                {
                    deleted++;
                }
                else if (outcome == CandidateOutcome.Skipped)
                {
                    skipped++;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            LogCleanupResult(deleted, skipped, candidates.Count);
            return deleted;
        }
        catch (OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Activity or disposal interrupted this pass. Report completed deletions.
            Log.CleanupInterrupted(_logger, Name, deleted, skipped);
            return deleted;
        }
    }

    /// <summary>
    /// Asks the strategy for this pass's candidates. A failing strategy is logged and reported as
    /// <see langword="false"/> (the pass is skipped); cancellation is the caller's and propagates.
    /// </summary>
    private bool TrySelectCandidates(out IReadOnlyList<string> candidates)
    {
        try
        {
            candidates = _cleanupStrategy.SelectForDeletion(new CleanupContext
            {
                RootPath = RootPath,
                Options = _options,
                TimeProvider = _timeProvider,
            });

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.CleanupStrategyFailed(_logger, ex, Name);
            candidates = [];
            return false;
        }
    }

    /// <summary>
    /// Applies the per-candidate guards — root containment, a not-yet-landed activity marker — and
    /// deletes the folder, reporting what the pass should count.
    /// </summary>
    private async ValueTask<CandidateOutcome> DeleteCandidateAsync(
        string path, CancellationToken passToken)
    {
        // Caller cancellation and an arriving write both land here: the pass stops
        // before its next deletion rather than racing the operation.
        passToken.ThrowIfCancellationRequested();

        if (!Path.IsPathFullyQualified(path) || !PathGuard.IsInside(RootPath, path) ||
            Path.GetRelativePath(RootPath, path) == ".")
        {
            Log.CleanupPathOutsideRoot(_logger, Name, path);
            return CandidateOutcome.Ignored;
        }

        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (_debouncer.HasPendingWithin(path))
        {
            // The subtree was just written to and its debounced activity markers have
            // not landed yet — deleting now would take the fresh file with it. The next
            // pass sees the refreshed markers (or retries once they land).
            return CandidateOutcome.Skipped;
        }

        if (!await TryDeleteAsync(path, passToken).ConfigureAwait(false))
        {
            return CandidateOutcome.Ignored;
        }

        // A nested candidate's deletion leaves the top-level folder's stamp (the cache
        // key) untouched — invalidate so the next scan reports the real total.
        _volumeScanner.Invalidate(path);
        return CandidateOutcome.Deleted;
    }

    private void LogCleanupResult(int deleted, int skipped, int candidates)
    {
        if (skipped > 0)
        {
            Log.CleanupDeletedSome(_logger, Name, deleted, candidates, RootPath, skipped);
        }
        else if (deleted > 0)
        {
            Log.CleanupDeleted(_logger, Name, deleted, candidates, RootPath);
        }
        else
        {
            Log.CleanupNothing(_logger, Name, candidates, RootPath);
        }
    }

    private async ValueTask<bool> TryDeleteAsync(string path, CancellationToken cancellationToken)
    {
        var found = false;

        try
        {
            await Retry.Linear(
                (string target, CancellationToken token) =>
                {
                    // Re-check per attempt: a concurrent cleaner may have removed it already,
                    // which is success, not a retryable failure.
                    if (Directory.Exists(target))
                    {
                        // It was there, so the removal is ours to report. Marked before the call:
                        // an attempt that throws mid-delete and a retry that then finds it gone
                        // must still count (the folder has effectively been removed).
                        PathGuard.AssertNoSymlinkComponents(RootPath, target);
                        token.ThrowIfCancellationRequested();
                        found = true;
                        Directory.Delete(target, recursive: true);
                    }

                    return ValueTask.FromResult(true);
                },
                path,
                retryCount: 3,
                initialDelay: 100,
                shouldRetry: static (ex, _) => ex is IOException or UnauthorizedAccessException,
                cancellationToken: cancellationToken).ConfigureAwait(false);

            // A folder that vanished between selection and deletion (or was removed by an
            // out-of-band process) is not a deletion this pass performed — no phantom count.
            return found;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SecurityException)
        {
            Log.CleanupPathOutsideRoot(_logger, Name, path);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.DeleteFailed(_logger, ex, Name, path);
            return false;
        }
    }

    /// <summary>How one cleanup pass treated a strategy candidate.</summary>
    private enum CandidateOutcome
    {
        /// <summary>Not counted as deleted, nor as a just-written skip (outside the root, or failed/vanished).</summary>
        Ignored,

        /// <summary>Deferred: the folder's debounced activity markers have not landed yet.</summary>
        Skipped,

        /// <summary>Deleted by this pass.</summary>
        Deleted,
    }
}
