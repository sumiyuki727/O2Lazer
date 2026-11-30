using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Game.Rulesets.O2Lazer.Import;

namespace osu.Game.Rulesets.O2Lazer.Tests.Normal.Clean;

public partial class O2JamLibraryWorkGateTest
{
    [TestCase((int)O2JamLibraryUiState.SongSelectReady)]
    [TestCase((int)O2JamLibraryUiState.SongSelectBusy)]
    public async Task SongSelectWaitsForTwoReadySchedulerTurnsAndResetsAfterNewFiltering(int initial)
    {
        var ui = new UiScheduler { State = (O2JamLibraryUiState)initial };
        using var cancellation = new CancellationTokenSource();
        using var gate = new O2JamLibraryWorkGate(dispatch: ui.Post, readUiState: ui.Read, dispatchNext: ui.Post);
        gate.ProbeUi();
        Assert.That(ui.Reads, Is.Zero);
        await ui.RunNext();
        var task = Task.Run(() => gate.Wait(cancellation.Token));
        try
        {
            ui.State = O2JamLibraryUiState.SongSelectBusy;
            await ui.RunNext();
            Assert.That(task.IsCompleted, Is.False);
            ui.State = O2JamLibraryUiState.SongSelectReady;
            await ui.RunNext();
            Assert.That(task.IsCompleted, Is.False);
            ui.State = O2JamLibraryUiState.SongSelectBusy;
            await ui.RunNext();
            ui.State = O2JamLibraryUiState.SongSelectReady;
            await ui.RunNext();
            Assert.That(task.IsCompleted, Is.False);
            await ui.RunNext();
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(ui.ReadOutsideCallback, Is.False);
            Assert.That(ui.Callbacks, Is.Empty);
        }
        finally { await stopWorker(cancellation, task); }
    }

    [Test]
    public void OutsideSongSelectDoesNotRequireFrameAcknowledgements()
    {
        var ui = new UiScheduler();
        using var gate = new O2JamLibraryWorkGate(dispatch: ui.Post, readUiState: ui.Read, dispatchNext: ui.Post);
        gate.Wait(CancellationToken.None);
        Assert.That(ui.Callbacks, Is.Empty);
        Assert.That(ui.Reads, Is.Zero);
        gate.ProbeUi();
        ui.RunQueued();
        gate.Wait(CancellationToken.None);
        Assert.That(ui.Reads, Is.EqualTo(1));
        Assert.That(ui.Callbacks, Is.Empty);
        Assert.That(ui.ReadOutsideCallback, Is.False);
    }

    [TestCase((int)O2JamLibraryUiState.OutsideSongSelect)]
    [TestCase((int)O2JamLibraryUiState.SongSelectBusy)]
    public async Task GameplayResumeRequestsFreshUiStateEvenWithoutAnyNewWrites(int resumed)
    {
        var paused = 1;
        using var entered = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var ui = new UiScheduler { State = (O2JamLibraryUiState)resumed };
        using var gate = new O2JamLibraryWorkGate(() =>
        {
            var isPaused = Volatile.Read(ref paused) != 0;
            entered.Set();
            return isPaused;
        }, ui.Post, ui.Read, ui.Post);
        var task = Task.Run(() => gate.Wait(cancellation.Token));
        try
        {
            Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(ui.Reads, Is.Zero);
            Volatile.Write(ref paused, 0);
            await ui.RunNext();
            Assert.That(task.IsCompleted, Is.False);
            if ((O2JamLibraryUiState)resumed == O2JamLibraryUiState.SongSelectBusy)
            {
                await ui.RunNext();
                Assert.That(task.IsCompleted, Is.False);
                ui.State = O2JamLibraryUiState.SongSelectReady;
                await ui.RunNext();
                Assert.That(task.IsCompleted, Is.False);
            }
            await ui.RunNext();
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(ui.ReadOutsideCallback, Is.False);
            Assert.That(ui.Callbacks, Is.Empty);
        }
        finally { await stopWorker(cancellation, task); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task UiWaitCanCancelOrDisposeWithoutWaitingForASchedulerCallback(bool dispose)
    {
        var ui = new UiScheduler { State = O2JamLibraryUiState.SongSelectBusy };
        using var cancellation = new CancellationTokenSource();
        using var gate = new O2JamLibraryWorkGate(dispatch: ui.Post, readUiState: ui.Read, dispatchNext: ui.Post);
        gate.ProbeUi();
        await ui.RunNext();
        var task = Task.Run(() => gate.Wait(cancellation.Token));
        try
        {
            await ui.WaitForCallback();
            Assert.That(task.IsCompleted, Is.False);
            if (dispose)
            {
                gate.Dispose();
                await task.WaitAsync(TimeSpan.FromSeconds(5));
            }
            else
            {
                cancellation.Cancel();
                Assert.ThrowsAsync<OperationCanceledException>(async () => await task.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            ui.RunQueued();
            Assert.That(ui.Callbacks, Is.Empty, "No polling loop may survive the final waiting worker.");
        }
        finally { await stopWorker(cancellation, task); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task UiSamplerOrFollowUpDispatchFailureReleasesWorkers(bool failDispatch)
    {
        var ui = new UiScheduler { State = O2JamLibraryUiState.SongSelectBusy };
        using var cancellation = new CancellationTokenSource();
        using var gate = new O2JamLibraryWorkGate(dispatch: ui.Post, readUiState: ui.Read,
            dispatchNext: failDispatch ? _ => throw new InvalidOperationException("test scheduling failure") : ui.Post);
        gate.ProbeUi();
        await ui.RunNext();
        var task = Task.Run(() => gate.Wait(cancellation.Token));
        try
        {
            await ui.WaitForCallback();
            ui.FailRead = !failDispatch;
            await ui.RunNext();
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(ui.Callbacks, Is.Empty);
        }
        finally { await stopWorker(cancellation, task); }
    }

    [Test]
    public async Task ConcurrentUpdatesShareOneCallbackWhileSongSelectIsBusy()
    {
        var ui = new UiScheduler { State = O2JamLibraryUiState.SongSelectBusy };
        using var cancellation = new CancellationTokenSource();
        using var gate = new O2JamLibraryWorkGate(dispatch: ui.Post, readUiState: ui.Read, dispatchNext: ui.Post);
        gate.ProbeUi();
        await ui.RunNext();
        var task = Task.Run(() => gate.Wait(cancellation.Token));
        try
        {
            await ui.WaitForCallback();
            Parallel.For(0, 1000, _ => gate.ProbeUi());
            Assert.That(ui.Callbacks, Has.Count.EqualTo(1));
            await ui.RunNext();
            Assert.That(ui.Callbacks, Has.Count.EqualTo(1));
            ui.State = O2JamLibraryUiState.OutsideSongSelect;
            await ui.RunNext();
            await task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(ui.Callbacks, Is.Empty);
        }
        finally { await stopWorker(cancellation, task); }
    }

    [Test]
    public async Task NewGameplayDuringUiRecoveryPreservesThePauseAndRequestsAnotherFreshSample()
    {
        var paused = 0;
        var ui = new UiScheduler { State = O2JamLibraryUiState.SongSelectBusy };
        using var cancellation = new CancellationTokenSource();
        using var gate = new O2JamLibraryWorkGate(() => Volatile.Read(ref paused) != 0, ui.Post, ui.Read, ui.Post);
        gate.ProbeUi();
        await ui.RunNext();
        var task = Task.Run(() => gate.Wait(cancellation.Token));
        try
        {
            await ui.WaitForCallback();
            Volatile.Write(ref paused, 1);
            await ui.RunNext();
            Assert.That(ui.Callbacks, Is.Empty);
            Assert.That(await Task.WhenAny(task, Task.Delay(100)), Is.Not.SameAs(task));
            ui.State = O2JamLibraryUiState.SongSelectReady;
            Volatile.Write(ref paused, 0);
            await ui.RunNext();
            Assert.That(task.IsCompleted, Is.False);
            await ui.RunNext();
            await task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally { await stopWorker(cancellation, task); }
    }

    [Test]
    public async Task ACancelledBusySnapshotCanBeRecheckedByTheNextOperation()
    {
        var ui = new UiScheduler { State = O2JamLibraryUiState.SongSelectBusy };
        using var gate = new O2JamLibraryWorkGate(dispatch: ui.Post, readUiState: ui.Read, dispatchNext: ui.Post);
        using var firstCancellation = new CancellationTokenSource();
        gate.ProbeUi();
        await ui.RunNext();
        var first = Task.Run(() => gate.Wait(firstCancellation.Token));
        try
        {
            await ui.WaitForCallback();
            firstCancellation.Cancel();
            Assert.ThrowsAsync<OperationCanceledException>(async () => await first.WaitAsync(TimeSpan.FromSeconds(5)));
            await ui.RunNext();
            Assert.That(ui.Callbacks, Is.Empty);
        }
        finally { await stopWorker(firstCancellation, first); }

        using var secondCancellation = new CancellationTokenSource();
        ui.State = O2JamLibraryUiState.OutsideSongSelect;
        var second = Task.Run(() => gate.Wait(secondCancellation.Token));
        try
        {
            await ui.RunNext();
            await second.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(ui.Callbacks, Is.Empty);
        }
        finally { await stopWorker(secondCancellation, second); }
    }

    private static async Task stopWorker(CancellationTokenSource cancellation, Task task)
    {
        cancellation.Cancel();
        try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
        catch (OperationCanceledException) { }
    }

    private sealed class UiScheduler
    {
        internal readonly ConcurrentQueue<Action> Callbacks = new();
        internal O2JamLibraryUiState State;
        internal int Reads;
        internal bool ReadOutsideCallback;
        internal bool FailRead;
        private bool inCallback;

        internal void Post(Action callback) => Callbacks.Enqueue(callback);

        internal O2JamLibraryUiState Read()
        {
            Reads++;
            ReadOutsideCallback |= !inCallback;
            if (FailRead) throw new InvalidOperationException("test UI sampling failure");
            return State;
        }

        internal async Task WaitForCallback()
        {
            for (var i = 0; i < 500 && Callbacks.IsEmpty; i++)
                await Task.Delay(10);
            Assert.That(Callbacks, Is.Not.Empty, "A waiting worker must arrange a native UI sample.");
        }

        internal async Task RunNext()
        {
            await WaitForCallback();
            RunQueued();
        }

        internal void RunQueued()
        {
            Assert.That(Callbacks.TryDequeue(out var callback), Is.True);
            inCallback = true;
            try { callback!(); }
            finally { inCallback = false; }
        }
    }
}
