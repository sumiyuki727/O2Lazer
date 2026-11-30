using System;
using System.Diagnostics;
using System.Threading;
using osu.Framework.Development;
using osu.Framework.Logging;

namespace osu.Game.Rulesets.O2Lazer.Import;

internal enum O2JamLibraryUiState
{
    OutsideSongSelect,
    SongSelectReady,
    SongSelectBusy,
}

// Native importers/background processors pause during gameplay. The OJN batch path
// needs the same policy at transaction-free boundaries without owning the host state.
internal sealed class O2JamLibraryWorkGate(Func<bool>? shouldPause = null, Action<Action>? dispatch = null,
                                         Func<O2JamLibraryUiState>? readUiState = null, Action<Action>? dispatchNext = null) : IDisposable
{
    private int pendingProbe;
    private int observedUpdates;
    private int disposed;
    private long probeStarted;
    private int waitingWorkers;
    private int uiWaiting;
    private int resumePending;

    internal void Wait(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Interlocked.Increment(ref waitingWorkers);
        try
        {
            if (!mustWait(out var reason))
                return;
            if (ThreadSafety.IsUpdateThread)
                throw new InvalidOperationException("Library work waits must run outside the update thread.");

            var elapsed = Stopwatch.StartNew();
            Logger.Log($"O2Jam library work paused; reason={reason}.");
            while (mustWait(out var currentReason))
            {
                if (currentReason != reason)
                {
                    reason = currentReason;
                    Logger.Log(FormattableString.Invariant($"O2Jam library work pause changed; reason={reason}, elapsed_ms={elapsed.Elapsed.TotalMilliseconds:F1}."));
                }
                token.WaitHandle.WaitOne(reason == "native-gameplay" ? 100 : 10);
                token.ThrowIfCancellationRequested();
            }
            token.ThrowIfCancellationRequested();
            Logger.Log(FormattableString.Invariant($"O2Jam library work resumed; paused_ms={elapsed.Elapsed.TotalMilliseconds:F1}."));
        }
        finally { Interlocked.Decrement(ref waitingWorkers); }
    }

    private bool mustWait(out string reason)
    {
        reason = "disposed";
        if (Volatile.Read(ref disposed) != 0)
            return false;
        reason = "native-gameplay";
        if (shouldPause?.Invoke() == true)
        {
            if (dispatch != null && readUiState != null)
                Interlocked.Exchange(ref resumePending, 1);
            return true;
        }
        if (Volatile.Read(ref resumePending) != 0 || Volatile.Read(ref uiWaiting) != 0)
        {
            reason = Volatile.Read(ref resumePending) != 0 ? "native-ui-resume" : "native-song-select";
            queueProbe();
            return Volatile.Read(ref resumePending) != 0 || Volatile.Read(ref uiWaiting) != 0;
        }
        reason = "update-thread-backlog";
        // A single native scheduler marker provides feedback without queueing per-map
        // acknowledgements or throttling an idle import whose frames remain responsive.
        return Volatile.Read(ref disposed) == 0 && Volatile.Read(ref pendingProbe) == 2
                                               && Stopwatch.GetElapsedTime(Volatile.Read(ref probeStarted)).TotalMilliseconds >= 250;
    }

    internal void ProbeUi()
    {
        if (dispatch == null || Volatile.Read(ref disposed) != 0)
            return;
        Interlocked.Increment(ref observedUpdates);
        queueProbe();
    }

    private void queueProbe()
    {
        if (dispatch == null || Volatile.Read(ref disposed) != 0)
            return;
        if (Interlocked.CompareExchange(ref pendingProbe, 1, 0) != 0)
            return;
        var started = Stopwatch.GetTimestamp();
        Volatile.Write(ref probeStarted, started);
        Volatile.Write(ref pendingProbe, 2);
        try
        {
            dispatch(() => sampleUi(started, 0, true));
        }
        catch (Exception exception)
        {
            // Diagnostics cannot make a committed library change fail or require retry.
            probeFailed(exception);
        }
    }

    private void sampleUi(long started, int readySamples, bool first)
    {
        try
        {
            if (Volatile.Read(ref disposed) != 0)
            {
                finishProbe();
                return;
            }
            if (first)
            {
                var updates = Interlocked.Exchange(ref observedUpdates, 0);
                var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (elapsed >= 250)
                    Logger.Log(FormattableString.Invariant($"O2Jam library update-thread dispatch delayed; elapsed_ms={elapsed:F1}, observed_updates={updates}."));
            }
            var gameplay = shouldPause?.Invoke() == true;
            if (readUiState == null || gameplay)
            {
                finishProbe(gameplay);
                return;
            }

            // Sample native screen state only on its owning thread. A second scheduler
            // turn lets Realm/store/carousel changes in the first frame become visible.
            var state = readUiState();
            if (state == O2JamLibraryUiState.OutsideSongSelect && Volatile.Read(ref resumePending) == 0)
            {
                finishProbe();
                return;
            }
            readySamples = state == O2JamLibraryUiState.SongSelectBusy ? 0 : readySamples + 1;
            if (readySamples >= 2)
            {
                finishProbe();
                return;
            }

            Volatile.Write(ref uiWaiting, 1);
            if (Volatile.Read(ref waitingWorkers) != 0)
            {
                (dispatchNext ?? dispatch)!(() => sampleUi(started, readySamples, false));
                return;
            }
            // A cancelled/finished operation must not leave an idle polling loop behind.
            // The next worker will request a fresh sample if this snapshot is still busy.
            Interlocked.Exchange(ref pendingProbe, 0);
            return;
        }
        catch (Exception exception) { probeFailed(exception); }
    }

    private void finishProbe(bool preserveResume = false)
    {
        Volatile.Write(ref uiWaiting, 0);
        if (!preserveResume)
            Volatile.Write(ref resumePending, 0);
        Interlocked.Exchange(ref pendingProbe, 0);
    }

    private void probeFailed(Exception exception)
    {
        Volatile.Write(ref uiWaiting, 0);
        Volatile.Write(ref resumePending, 0);
        Interlocked.Exchange(ref pendingProbe, 0);
        Logger.Error(exception, "O2Jam library update-thread probe could not be scheduled or sampled.");
    }

    public void Dispose() => Interlocked.Exchange(ref disposed, 1);
}
