using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Game.Rulesets.O2Lazer.Import;

namespace osu.Game.Rulesets.O2Lazer.Tests.Normal.Clean;

[TestFixture]
public partial class O2JamLibraryWorkGateTest
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task PausedWorkerCanResumeOrCancelWithoutAnUpdateThreadCallback(bool cancel)
    {
        var paused = 1;
        using var entered = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        using var gate = new O2JamLibraryWorkGate(() =>
        {
            if (Volatile.Read(ref paused) == 0) return false;
            entered.Set();
            return true;
        });
        var task = Task.Run(() => gate.Wait(cancellation.Token));
        try
        {
            Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(await Task.WhenAny(task, Task.Delay(100)), Is.Not.SameAs(task));
            if (cancel)
                cancellation.Cancel();
            else
                Volatile.Write(ref paused, 0);
            if (cancel)
                Assert.ThrowsAsync<OperationCanceledException>(async () => await task.WaitAsync(TimeSpan.FromSeconds(5)));
            else
                await task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            Volatile.Write(ref paused, 0);
            cancellation.Cancel();
            try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
        }
    }

    [Test]
    public void IdleWorkDoesNotPostOrWaitForTheUi()
    {
        using var gate = new O2JamLibraryWorkGate(() => false, _ => throw new AssertionException("Idle work must not wait for a frame."));
        gate.Wait(CancellationToken.None);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => gate.Wait(cancellation.Token));
    }

    [Test]
    public void UiDiagnosticsKeepOnlyOnePendingCallbackAndStopAfterDisposal()
    {
        var callbacks = new ConcurrentQueue<Action>();
        var gate = new O2JamLibraryWorkGate(dispatch: callbacks.Enqueue);
        Parallel.For(0, 1000, _ => gate.ProbeUi());
        Assert.That(callbacks, Has.Count.EqualTo(1));
        Assert.That(callbacks.TryDequeue(out var flush), Is.True);
        flush!();
        gate.ProbeUi();
        Assert.That(callbacks, Has.Count.EqualTo(1));
        gate.Dispose();
        gate.ProbeUi();
        Assert.That(callbacks, Has.Count.EqualTo(1));
        Assert.That(callbacks.TryDequeue(out flush), Is.True);
        Assert.DoesNotThrow(() => flush!());
        gate.ProbeUi();
        Assert.That(callbacks, Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task UiBacklogStopsBackgroundWorkUntilTheNativeSchedulerCatchesUpOrCancellation(bool cancel)
    {
        var callbacks = new ConcurrentQueue<Action>();
        using var cancellation = new CancellationTokenSource();
        using var gate = new O2JamLibraryWorkGate(dispatch: callbacks.Enqueue);
        gate.ProbeUi();
        await Task.Delay(300);
        var task = Task.Run(() => gate.Wait(cancellation.Token));
        try
        {
            Assert.That(await Task.WhenAny(task, Task.Delay(100)), Is.Not.SameAs(task));
            if (cancel)
            {
                cancellation.Cancel();
                Assert.ThrowsAsync<OperationCanceledException>(async () => await task.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            else
            {
                Assert.That(callbacks.TryDequeue(out var flush), Is.True);
                flush!();
                await task.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            cancellation.Cancel();
            while (callbacks.TryDequeue(out var callback)) callback();
            try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
        }
    }
}
