
using System.Threading.Channels;

namespace Sa.Utils.WorkQueue;
/// <summary>
/// The consuming half of the queue: the reader pool, how it is resized, and how
/// callers observe it becoming idle.
/// </summary>
/// <remarks>
/// A reader is a plain loop — read an item, run it, repeat — and everything that
/// makes it interesting happens around it: it is registered before it starts, it
/// can be told to stop from three directions, and it is only released from its
/// own <c>finally</c>. Each of those is a single method below.
/// </remarks>
public sealed partial class SaWorkChannel<TInput>
{
    /// <summary>
    /// How many readers still hold a slot of the concurrency limit, i.e. how many
    /// were never told to stop. Cancelled-but-unreaped readers do not count:
    /// they are on their way out and must not trigger a replacement.
    /// </summary>
    private int LiveReaderCount
    {
        get
        {
            var live = 0;
            foreach (var reader in _readers)
            {
                if (reader.IsLive) live++;
            }

            return live;
        }
    }

    /// <summary>
    /// The loop tasks of every tracked reader, for anything that has to wait for
    /// the pool to wind down.
    /// </summary>
    /// <remarks>
    /// Must be called under <c>_readersSync</c>, so the registry cannot change
    /// mid-copy. The lock is no longer what makes every task usable — a reader
    /// publishes <see cref="Reader.Completion"/> before it is registered — but it is
    /// still what makes the set consistent.
    /// </remarks>
    private Task[] SnapshotReaderTasks()
        => [.. _readers.Select(static r => r.Task)];

    /// <summary>
    /// Adds <paramref name="count"/> readers to the pool and starts their loops,
    /// with the two halves deliberately on opposite sides of the lock.
    /// </summary>
    /// <remarks>
    /// Registration is under <c>_readersSync</c> so the pool's accounting sees the
    /// new readers immediately, and launch is after it so that nothing able to reach
    /// a caller-supplied callback runs with the lock held. A reader that finds work
    /// waiting executes it synchronously on this thread and reports it through the
    /// status callback, so starting loops under the lock meant running user code
    /// under <c>_readersSync</c>: a handler that waits on anything touching the pool
    /// deadlocked against the very thread that resized it.
    /// <para>
    /// The registration step is deliberately shared with <c>SetConcurrencyLimit</c>
    /// rather than repeated there: the slots must be taken in the same critical section
    /// that decided to take them, or two concurrent callers each see the slots the other
    /// has not taken yet and both act on them.
    /// </para>
    /// </remarks>
    private void StartReaders(int count)
    {
        if (count <= 0) return;

        Reader[]? registered = null;
        var added = 0;

        try
        {
            lock (_readersSync)
            {
                registered = RegisterReadersUnderLock(count, out added);
            }
        }
        finally
        {
            // Whatever got registered is launched, for two reasons. A reader cancelled in the
            // window above still has to run: it counts as live until it unwinds, and its loop
            // checks the token before reading anything. And a reader that is registered but
            // never launched never completes its published task, so anything waiting for the
            // pool to wind down would wait out the whole shutdown timeout on it.
            if (registered is not null)
            {
                LaunchRegistered(registered, added);
            }
        }
    }

    /// <summary>
    /// Creates <paramref name="count"/> readers and registers them, without starting their
    /// loops. Must be called under <c>_readersSync</c>.
    /// </summary>
    /// <param name="count">How many readers to register.</param>
    /// <param name="added">
    /// How many were actually registered. Lower than <paramref name="count"/> only when
    /// registration threw partway, in which case the caller launches what exists.
    /// </param>
    /// <remarks>
    /// One lock hold for the whole batch, so the slots it takes are visible to the next
    /// caller before that caller computes its own delta. The per-reader reasoning — why a
    /// reader must be registered before its loop is launched, and what
    /// <see cref="Reader.Completion"/> publishes in the meantime — lives on
    /// <see cref="RegisterReaderUnderLock"/>.
    /// </remarks>
    private Reader[] RegisterReadersUnderLock(int count, out int added)
    {
        var registered = new Reader[count];
        added = 0;

        for (; added < count; added++)
        {
            registered[added] = RegisterReaderUnderLock();
        }

        return registered;
    }

    /// <summary>
    /// Starts the loops of already-registered readers. Never called under
    /// <c>_readersSync</c>; see <see cref="StartReaders"/> for why.
    /// </summary>
    private void LaunchRegistered(Reader[] registered, int count)
    {
        for (var i = 0; i < count; i++)
        {
            LaunchReader(registered[i]);
        }
    }

    /// <summary>
    /// Creates a reader and registers it, without starting its loop. Must be called
    /// under <c>_readersSync</c>.
    /// </summary>
    /// <remarks>
    /// Register before launching, and that is the whole reason for the two methods.
    /// A loop that runs to completion on this very thread — the buffer already holds
    /// an item and the processor neither yields nor awaits — calls
    /// <see cref="RemoveReader"/> before <see cref="LaunchReader"/> has returned. So
    /// the registry is written first, and the reader that removes itself a
    /// microsecond later is the ordinary case, not a special one.
    /// <para>
    /// A reader registered only after it finished is one the accounting never saw, yet
    /// the caller would then have a permanently disposed token in the registry: it
    /// reports as not cancelled, so it counted as live forever, which made
    /// <c>WaitForIdleAsync</c> wait for an idle that could not arrive and threw
    /// <see cref="ObjectDisposedException"/> out of the <see cref="ConcurrencyLimit"/>
    /// setter.
    /// </para>
    /// <para>
    /// The loop's task is not published here, because there is no loop yet. What is
    /// published is <see cref="Reader.Completion"/>, which the launch completes when
    /// the loop ends — so <see cref="SnapshotReaderTasks"/> and
    /// <see cref="Reader.IsFinished"/> have something meaningful to read for a reader
    /// that is registered but has not started, from any thread.
    /// </para>
    /// </remarks>
    private Reader RegisterReaderUnderLock()
    {
        // The loop source is linked to the shutdown token, so shutdown stays a hard
        // stop in every mode. Hard mode needs no work source: the item in flight
        // already runs under the loop token, so a second source would be created,
        // linked to shutdown, and never read.
        var reader = new Reader(
            CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token),
            _cancelMode == SaReaderCancelMode.Soft
                ? CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token)
                : null);

        _readers.Add(reader);
        return reader;
    }

    /// <summary>
    /// Starts an already-registered reader's loop. Never called under
    /// <c>_readersSync</c>.
    /// </summary>
    /// <remarks>
    /// The loop publishes its own <see cref="Reader.Completion"/> from its
    /// <c>finally</c>, so there is no task-to-task continuation to allocate here.
    /// It also handles processor and cancellation failures itself, which is why the
    /// returned task is safe to drop: the registry observes completion through
    /// <see cref="Reader.Completion"/>, not through this task's outcome.
    /// </remarks>
    private void LaunchReader(Reader reader) => _ = ReaderLoopAsync(reader);

    /// <summary>
    /// Selects <paramref name="toCancel"/> live readers to stop, in the configured
    /// order, and records their stop reason. Must be called under <c>_readersSync</c>.
    /// The returned readers are cancelled by the caller after the lock is released,
    /// because <see cref="CancellationTokenSource.Cancel()"/> invokes callbacks that can
    /// block on other threads needing <c>_readersSync</c>.
    /// </summary>
    private Reader[] MarkReadersToCancelUnderLock(int toCancel)
    {
        var live = new List<Reader>();
        foreach (var reader in _readers)
        {
            if (reader.IsLive) live.Add(reader);
        }

        if (live.Count == 0) return [];

        toCancel = Math.Min(toCancel, live.Count);
        var indices = SelectRemovalIndices(live.Count, toCancel);
        var selected = new Reader[toCancel];

        for (var i = 0; i < indices.Length; i++)
        {
            var reader = live[indices[i]];

            // Recording the decision and releasing the slot happen together under
            // the hold that read the limit: LiveReaderCount stops counting this
            // reader immediately, and its teardown must not release the slot again.
            reader.Stop = ReaderStop.LimitDecrease;
            selected[i] = reader;
        }

        return selected;
    }

    /// <summary>Cancels readers selected by a limit decrease, outside the pool lock.</summary>
    private void CancelSelectedReaders(Reader[] readers)
    {
        foreach (var reader in readers)
        {
            _ = TryCancelTokenSource(reader.Loop);
        }
    }

    /// <summary>
    /// Cancels <paramref name="source"/> without letting a concurrent teardown or a
    /// throwing cancellation callback abort the caller's loop over other readers.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the source was not already disposed, so cancellation
    /// actually ran; <see langword="false"/> when it had already been reaped.
    /// </returns>
    private bool TryCancelTokenSource(CancellationTokenSource source)
    {
        try
        {
            source.Cancel();
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false; // reaped by RemoveReader between selection and cancellation
        }
        catch (Exception ex)
        {
            // A consumer callback registered on the token threw. The source is still
            // cancelled; log it and let the remaining readers be cancelled too.
            SaWorkQueueLogMessages.LogReaderCancellationCallbackFailed(_logger, ex);
            return true;
        }
    }

    /// <summary>
    /// Which of <paramref name="total"/> readers to stop, as indices into the
    /// list of live readers.
    /// </summary>
    private int[] SelectRemovalIndices(int total, int toCancel)
        => _cancellationOrder switch
        {
            SaReaderCancellationOrder.Lifo => [.. Enumerable.Range(total - toCancel, toCancel)],
            SaReaderCancellationOrder.Fifo => [.. Enumerable.Range(0, toCancel)],
            SaReaderCancellationOrder.RoundRobin => RoundRobinIndices(total, toCancel),
            SaReaderCancellationOrder.Random => RandomIndices(total, toCancel),
            _ => [.. Enumerable.Range(total - toCancel, toCancel)]
        };

    private int[] RoundRobinIndices(int totalCount, int toCancel)
    {
        var start = (_lastRemovedIndex + 1) % totalCount;
        var indices = new int[toCancel];
        for (var i = 0; i < toCancel; i++)
        {
            indices[i] = (start + i) % totalCount;
        }

        _lastRemovedIndex = (start + toCancel - 1) % totalCount;
        return indices;
    }

    private static int[] RandomIndices(int totalCount, int toCancel)
    {
        // Partial Fisher-Yates: the swap source must be able to address any of
        // the `totalCount` live readers, so the buffer is full-sized and only the
        // first `toCancel` positions are returned. O(totalCount) time and space,
        // with a guaranteed-distinct, uniform result. Rejection sampling (draw
        // until distinct) would degrade toward O(n^2) when toCancel approaches
        // totalCount.
        var buffer = new int[totalCount];
        for (var i = 0; i < totalCount; i++)
        {
            buffer[i] = i;
        }

        var rng = Random.Shared;
        for (var i = 0; i < toCancel; i++)
        {
            var j = i + rng.Next(totalCount - i);
            (buffer[i], buffer[j]) = (buffer[j], buffer[i]);
        }

        return buffer[..toCancel];
    }

    /// <summary>
    /// The reader loop: take an item, run it, repeat until cancelled. Every exit
    /// — clean, cancelled, or faulted — goes through <see cref="RemoveReader"/>.
    /// </summary>
    /// <remarks>
    /// This half is the three exits and the teardown; the loop itself is
    /// <see cref="PumpItemsAsync"/>. The split costs one state machine per reader,
    /// not one per item, because neither half is entered per message.
    /// </remarks>
    private async Task ReaderLoopAsync(Reader reader)
    {
        try
        {
            await PumpItemsAsync(reader).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // A token source this loop depends on was released while the loop was still
            // running. Kept as a safety net: the one path that used to reach it — Dispose
            // releasing the queue's shutdown source under a reader that outlived the wait —
            // no longer happens, because that source is no longer disposed. Treated as an
            // expected late exit either way: no extra shutdown, no alarming log, and
            // RemoveReader in the finally still cleans up.
        }
        catch (Exception ex)
        {
            SaWorkQueueLogMessages.LogReaderError(_logger, ex);
            _ = ShutdownAsync().ConfigureAwait(false);
        }
        finally
        {
            // Completion is published even if the bookkeeping throws: a shutdown
            // waiting on the reader must not be left to time out because teardown
            // failed after the loop had already stopped.
            try
            {
                RemoveReader(reader);
            }
            finally
            {
                // Completing after RemoveReader keeps the published task in step
                // with the registry: an observer that awaits it never sees a
                // finished reader still counted as tracked. Doing it here also
                // removes the extra Task and continuation LaunchReader used to
                // allocate per reader.
                reader.Completion.TrySetResult();
            }
        }
    }

    /// <summary>
    /// The item pump: read one item, run it, report one terminal status, repeat —
    /// until the loop token is cancelled, the channel closes, or an item's failure
    /// takes the reader out.
    /// </summary>
    /// <remarks>
    /// The read and the processor await stay in this method on purpose: they reuse its
    /// state machine, and a per-item async helper would leave a second boxed state
    /// machine behind on every asynchronous item. The per-item work that is synchronous
    /// — the abandoned check and the token source — is in its own method below.
    /// </remarks>
    private async Task PumpItemsAsync(Reader reader)
    {
        var keepGoing = true;

        while (keepGoing && !reader.Loop.IsCancellationRequested)
        {
            WorkItem item;
            try
            {
                item = await _queue.Reader.ReadAsync(reader.Loop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ChannelClosedException)
            {
                break;
            }

            // The producer already gave up on this item before a reader reached
            // it, so nothing can run it. Reporting it here avoids building the
            // per-item linked source below for work that is already over.
            if (ReportIfAbandoned(item))
            {
                continue;
            }

            using var ctsExec = CreateItemSource(reader, item, out var ct);

            // The item runs here rather than in an async helper on purpose: a
            // helper that suspends leaves a second boxed state machine behind on
            // every asynchronous item. The loop already owns one; these two
            // `await`s reuse it, and the reporting below is synchronous.
            try
            {
                ct.ThrowIfCancellationRequested();
                OnStatusChanged(item.Input, SaWorkStatus.Running);
                await _processor.ExecuteAsync(item.Input, ct).ConfigureAwait(false);
                OnStatusChanged(item.Input, SaWorkStatus.Completed);
            }
            catch (OperationCanceledException ex) when (item.CancellationToken.IsCancellationRequested)
            {
                ReportItemAborted(item, ex);
            }
            catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
            {
                keepGoing = ReportItemCancelled(item, ex);
            }
            catch (Exception ex)
            {
                keepGoing = ReportItemFaulted(item, ex);
            }
            finally
            {
                MarkInactive();
            }
        }
    }

    /// <summary>
    /// Reports an item its producer abandoned before a reader reached it, and takes
    /// back the pending count raised when it was accepted.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the item was abandoned and the loop must skip it.
    /// </returns>
    /// <remarks>
    /// The report and the exception are built only when someone can observe them: a
    /// queue without a status callback and without a logger pays nothing on this path.
    /// </remarks>
    private bool ReportIfAbandoned(WorkItem item)
    {
        if (!item.CancellationToken.IsCancellationRequested)
        {
            return false;
        }

        if (_statusChanged is not null || _logger is not null)
        {
            var cancelled = ThrowHelper.CallerCancelledException();
            OnStatusChanged(item.Input, SaWorkStatus.Aborted, cancelled);

            if (_logger is not null)
            {
                SaWorkQueueLogMessages.LogItemAborted(
                    _logger, _getItemDisplayName(item.Input), cancelled);
            }
        }

        MarkInactive();
        return true;
    }

    /// <summary>
    /// The token an item runs under, plus the source that has to be released with it.
    /// </summary>
    /// <param name="reader">The reader that took the item.</param>
    /// <param name="item">The item about to run.</param>
    /// <param name="token">The token to hand to the processor.</param>
    /// <returns>
    /// The linked source to dispose, or <see langword="null"/> when none was needed.
    /// </returns>
    /// <remarks>
    /// In Soft mode the item runs under the work token rather than the loop token, so a
    /// planned removal or a pause does not interrupt work in flight. The queue itself is
    /// still a hard stop in every mode, because the work token is linked to the shutdown
    /// token too. Hard mode has no work source at all; the loop token owns the item. A
    /// linked source is only needed when the producer's token can actually fire; a
    /// default token cannot be cancelled, so that common path skips the allocation.
    /// </remarks>
    private static CancellationTokenSource? CreateItemSource(
        Reader reader,
        WorkItem item,
        out CancellationToken token)
    {
        var workParent = reader.Work?.Token ?? reader.Loop.Token;

        var source = item.CancellationToken.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(workParent, item.CancellationToken)
            : null;

        token = source?.Token ?? workParent;
        return source;
    }

    /// <summary>
    /// Reports an item the producer abandoned. The reader is fine, only the work is
    /// over, so it stays in the pool — hence no return value.
    /// </summary>
    private void ReportItemAborted(WorkItem item, OperationCanceledException ex)
    {
        // The exception travels with the status — a callback has no logger of its
        // own, so this is the only place it can learn why the item stopped.
        OnStatusChanged(item.Input, SaWorkStatus.Aborted, ex);

        // The display name formats the item, so it is only worth building when a
        // logger is actually going to write it.
        if (_logger is not null)
        {
            SaWorkQueueLogMessages.LogItemAborted(_logger, _getItemDisplayName(item.Input), ex);
        }
    }

    /// <summary>
    /// Reports an item the queue cancelled. The reader is going down with it, so the
    /// return value is <see langword="false"/>.
    /// </summary>
    private bool ReportItemCancelled(WorkItem item, OperationCanceledException ex)
    {
        OnStatusChanged(item.Input, SaWorkStatus.Cancelled, ex);

        if (_logger is not null)
        {
            SaWorkQueueLogMessages.LogItemCancelled(_logger, _getItemDisplayName(item.Input), ex);
        }

        return false;
    }

    /// <summary>
    /// Reports a faulted item and asks the configured handler what happens to the
    /// reader next.
    /// </summary>
    private bool ReportItemFaulted(WorkItem item, Exception ex)
    {
        SaExecutionErrorStrategy errorStrategy = SaExecutionErrorStrategy.ShutdownQueue;
        try
        {
            OnStatusChanged(item.Input, SaWorkStatus.Faulted, ex);

            if (_logger is not null)
            {
                SaWorkQueueLogMessages.LogItemExecutionFailed(_logger, _getItemDisplayName(item.Input), ex);
            }

            errorStrategy = _handleItemFaulted(item.Input, ex);
        }
        catch (Exception callbackEx)
        {
            // A throwing error handler must not decide the reader's fate; the
            // conservative default (stop the queue) stays in place.
            if (_logger is not null)
            {
                SaWorkQueueLogMessages.LogItemHandlerFailed(_logger, _getItemDisplayName(item.Input), callbackEx);
            }
        }

        return errorStrategy switch
        {
            SaExecutionErrorStrategy.Continue => true,
            SaExecutionErrorStrategy.StopReader => false,
            SaExecutionErrorStrategy.ShutdownQueue => HandleShutdownOnError(ex),
            _ => true
        };
    }

    /// <summary>
    /// Takes a reader out of the registry and releases its token sources. Runs from
    /// the reader loop's <c>finally</c>, on the reader's own thread — which can be
    /// the thread that launched it, but never with <c>_readersSync</c> already held.
    /// </summary>
    private void RemoveReader(Reader reader)
    {
        bool lostSlot;
        bool lostLastReader;

        lock (_readersSync)
        {
            _readers.Remove(reader);

            // The one place a reader leaves the registry. A force-cancel that snapshotted
            // this reader earlier checks the flag instead of scanning the list.
            reader.Removed = true;

            // An unplanned death — a processor fault under StopReader, or a crash
            // in the loop — really does cost the pool a slot, so the limit drops
            // and recovery is to set ConcurrencyLimit again. A planned death
            // (ReaderStop already set) gave its slot back at the moment the
            // decision was taken; releasing it here as well is what used to let
            // readers on their way out eat a limit the caller had set meanwhile.
            //
            // A stopped queue is not a lost slot either. Its readers did not die,
            // they were dismissed: the shutdown cancelled every loop token, so each
            // one unwinds through here with Stop still None. Counting those as lost
            // slots ended every shutdown with ConcurrencyLimit reading 0, while the
            // contract — and the reason the setter is a no-op once stopped — is that
            // the getter keeps reporting the limit the queue was stopped at.
            lostSlot = reader.IsLive && IsEnabled;
            if (lostSlot && _concurrency > 0)
            {
                _concurrency--;
            }

            // The pool now has nobody to take the buffered items, and the limit says so
            // too. A waiter parked in WaitForIdleAsync has to learn about it: see
            // WakeStalledIdleWaiter.
            lostLastReader = lostSlot && LiveReaderCount == 0;
        }

        reader.Release();

        if (lostSlot && IsEnabled)
        {
            SaWorkQueueLogMessages.LogReaderLost(_logger, _concurrency);
        }

        if (lostLastReader)
        {
            WakeStalledIdleWaiter();
        }
    }

    /// <summary>
    /// Cancels every live reader and records why, so the slots they hold are
    /// released now rather than when their loops finally unwind. Returns the loop
    /// tasks of the tracked readers. Shared by <see cref="ForceCancelReaders"/>
    /// and <see cref="ForceCancelReadersAsync"/>; only callable while the queue
    /// is enabled.
    /// </summary>
    /// <param name="cancelled">
    /// How many readers this call actually stopped. Zero means the pool had nothing
    /// live to stop — it is paused, or every reader was already on its way out — and
    /// the callers use that to leave the buffer alone: nothing was cancelled, so
    /// nothing is discarded on its behalf.
    /// </param>
    private Task[] CancelAndTrackReaders(out int cancelled)
    {
        Task[] tasks;
        Reader[] readers;

        cancelled = 0;

        lock (_readersSync)
        {
            readers = [.. _readers];
            tasks = SnapshotReaderTasks();
        }

        foreach (var reader in readers)
        {
            if (!TryStopReader(reader))
            {
                continue;
            }

            cancelled++;
            CancelReaderTokens(reader);
        }

        // Every live reader the pool had is now on its way out, so nothing can take the
        // buffered items. A waiter already parked in WaitForIdleAsync would otherwise stay
        // there until the count reached zero, which no finishing item can do. Signalling is
        // harmless when a concurrent limit raise re-arms the pool meanwhile: the waiter
        // re-reads PoolState, sees Active, and parks again on a fresh signal.
        if (cancelled > 0)
        {
            WakeStalledIdleWaiter();
        }

        return tasks;
    }

    /// <summary>
    /// Decides a single force-cancel: records the stop reason and releases the slot, both
    /// under one hold of <c>_readersSync</c>.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when this call is the one that stopped the reader, so the
    /// caller counts it and cancels its tokens. <see langword="false"/> when the reader must
    /// be left alone.
    /// </returns>
    /// <remarks>
    /// Deciding and recording in one critical section is what makes a force-cancel
    /// idempotent. A reader already stopped by a limit change, or by a concurrent call, is
    /// skipped rather than released twice.
    /// </remarks>
    private bool TryStopReader(Reader reader)
    {
        lock (_readersSync)
        {
            // Gone from the registry means it died on its own — a StopReader fault,
            // typically — and RemoveReader already gave its slot back. Releasing it
            // again here would decrement a limit the caller may have re-armed since
            // the snapshot was taken, which is exactly what the slot accounting is
            // built to prevent. The flag is what RemoveReader sets under this same
            // lock, so the answer is a field read rather than a scan of the registry.
            if (reader.Removed)
            {
                return false;
            }

            if (!reader.IsLive)
            {
                return false;
            }

            if (reader.Loop.IsCancellationRequested)
            {
                return false; // shutdown got here first
            }

            reader.Stop = ReaderStop.ForceCancel;

            if (_concurrency > 0)
            {
                _concurrency--;
            }

            return true;
        }
    }

    /// <summary>
    /// Cancels the loop token of a reader <see cref="TryStopReader"/> just stopped,
    /// and escalates to its work token.
    /// </summary>
    private void CancelReaderTokens(Reader reader)
    {
        if (!TryCancelTokenSource(reader.Loop))
        {
            return; // reaped by RemoveReader between the snapshot and here
        }

        // A force-cancel is always hard, even in Soft mode: cancelling the work
        // token interrupts the item in flight instead of letting it finish.
        // Hard mode has no work token — the loop token it just cancelled
        // already owns the item in flight.
        if (reader.Work is { } work)
        {
            _ = TryCancelTokenSource(work);
        }
    }

    /// <summary>
    /// Waits until no accepted item is still being worked on.
    /// </summary>
    /// <remarks>
    /// Only a <em>disposed</em> queue is rejected here. A stopped one is a normal
    /// thing to wait on: shutdown drains what is left, and that drain is exactly
    /// what the caller is waiting for. That holds even if the limit was <c>0</c>
    /// when the queue stopped — a stopped queue reports
    /// <see cref="SaWorkPoolState.Stopped"/>, and the drain it is waiting on needs
    /// no reader, so the wait parks for it rather than returning.
    /// <para>
    /// Both early-return branches are the same idea — the queue cannot reach idle
    /// on its own, and hanging would be a lie. <c>failIfNoProgress</c> picks
    /// whether that is a silent return or an error, for callers that must not
    /// proceed on a queue that will never drain. The branch is chosen from
    /// <see cref="PoolState"/>, so the reason reported to the caller, the reason
    /// written to the log, and the state a caller polls are one answer.
    /// </para>
    /// <para>
    /// The check is not made only at entry. A wait that is already parked is released when
    /// the pool stops being able to make progress — a pause, a force-cancel, the last live
    /// reader dying (<c>WakeStalledIdleWaiter</c>) — so the same answer is given to a caller
    /// that arrived late and to one that was already waiting when the pool went away.
    /// Without that signal nothing would ever wake it: the pending count only falls when an
    /// item finishes, and no item is going to finish.
    /// </para>
    /// <para>
    /// A return that is not "already idle" is a genuine surprise, so it is logged as a
    /// warning. Without that line the two idle APIs contradict each other: this one
    /// returns having done nothing, while <see cref="IsIdle"/> answers
    /// <see langword="false"/> — correctly, because there really is work left that
    /// nothing is going to pick up. The log line is what makes "returned" and "not
    /// idle" two answers to the same question instead of a contradiction.
    /// </para>
    /// </remarks>
    public async Task WaitForIdleAsync(bool failIfNoProgress = false, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _state) == (int)QueueState.Disposed, this);

        while (true)
        {
            TaskCompletionSource idle;
            int pending;
            lock (_pendingSync)
            {
                if (_taskCount == 0) return;
                pending = _taskCount;
                idle = _idleTcs;
            }

            // The reason comes from PoolState rather than from checks repeated here,
            // and that is the point: the warning this method logs and the state a
            // caller polls for the same question are now one value, produced once,
            // instead of two conditions that could disagree. It is also a real
            // snapshot — reading _paused and then counting readers separately could
            // straddle a re-arm and report an empty pool that had just been refilled.
            var state = PoolState;

            if (state is SaWorkPoolState.Paused or SaWorkPoolState.NoReaders)
            {
                GiveUpIdleWait(pending, state, failIfNoProgress);
                return;
            }

            // Active, or stopped with a drain still to come. A stopped queue is a
            // normal thing to wait on — the shutdown draining the buffer is exactly
            // what is being waited for, and it releases the signal when it is done.
            // Parking is right here even when the limit was 0: a pause is a reason
            // work cannot start, but the drain does not need a reader, and telling
            // the caller "paused, no progress possible" while a drain is running
            // would be the same wrong answer in a worse place.
            await ParkUntilIdleSignalAsync(idle, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Answers a wait that cannot be satisfied, because the pool has no way to make
    /// progress: silently, or with the exception that matches
    /// <paramref name="state"/> when the caller asked to fail, and always with the
    /// warning that keeps this answer consistent with <see cref="IsIdle"/>.
    /// </summary>
    private void GiveUpIdleWait(int pending, SaWorkPoolState state, bool failIfNoProgress)
    {
        if (failIfNoProgress)
        {
            // The exception has to match the state, not just be thrown: they
            // name different causes and tell the caller different things to do.
            if (state == SaWorkPoolState.Paused) ThrowHelper.QueuePaused();
            ThrowHelper.QueueHasNoReaders();
        }

        SaWorkQueueLogMessages.LogIdleWaitGaveUp(_logger, pending, state);
    }

    /// <summary>
    /// Parks until the idle signal fires or the caller cancels.
    /// </summary>
    /// <remarks>
    /// Only the caller's token is a real cancellation here; anything else is the idle
    /// signal firing, so it returns and lets the caller loop and re-check.
    /// </remarks>
    private static async Task ParkUntilIdleSignalAsync(
        TaskCompletionSource idle,
        CancellationToken cancellationToken)
    {
        try
        {
            await idle.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException("Idle wait was cancelled by the user.", ex, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Zeroes the pending count and releases the idle signal, but only once no
    /// reader can still be holding an item. A reader that outlived a timeout is
    /// still working, and zeroing here would claim idle while work is in flight —
    /// its own <see cref="MarkInactive()"/> is a guarded no-op by then and could not
    /// restore the count.
    /// </summary>
    private void ResetPendingIfAllReadersDone()
    {
        bool allReadersDone;
        lock (_readersSync)
        {
            allReadersDone = _readers.All(static r => r.IsFinished);
        }

        if (!allReadersDone) return;

        TaskCompletionSource? idle = null;

        lock (_pendingSync)
        {
            if (_taskCount > 0)
            {
                _taskCount = 0;
                idle = _idleTcs;
            }
        }

        idle?.TrySetResult();
    }
}
