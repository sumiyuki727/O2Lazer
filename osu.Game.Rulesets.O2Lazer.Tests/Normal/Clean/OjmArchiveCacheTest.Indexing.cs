using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using O2Jam.Formats.Ojm;
using osu.Game.Rulesets.O2Lazer.Integration.Formats.Ojm;

namespace osu.Game.Rulesets.O2Lazer.Tests.Normal.Clean;

public partial class OjmArchiveCacheTest
{
    [Test]
    public async Task DifferentSourcesCannotStartMoreThanTwoConcurrentIndexes()
    {
        var directory = createDirectory();
        using var release = new ManualResetEventSlim();
        using var firstTwo = new CountdownEvent(2);
        var third = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        Task<OjmArchive>[] tasks = [];
        try
        {
            var paths = Enumerable.Range(0, 4).Select(i => createFile(directory, $"{i}.ojn", [1])).ToArray();
            var archive = createFile(directory, "audio.ojm", [1]);
            var cache = new OjmArchiveCache(12, 1024, (_, _) =>
            {
                var count = Interlocked.Increment(ref started);
                if (count <= 2) firstTwo.Signal();
                else third.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Fixture index not released.");
                return new OjmArchive(new Dictionary<int, OjmSample>());
            });
            tasks = paths.Select(path => Task.Factory.StartNew(() => cache.GetAll(path, archive),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
            Assert.That(firstTwo.Wait(TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(await Task.WhenAny(third.Task, Task.Delay(150)), Is.Not.SameAs(third.Task),
                "Different source indexes need a bound independent of sample preload concurrency.");
            release.Set();
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.Set();
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
            System.IO.Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task CancellingOneWaiterKeepsTheOtherDifficultyAndCompletedCacheAlive()
    {
        var directory = createDirectory();
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        using var cancelled = new CancellationTokenSource();
        var loads = 0;
        var indexToken = CancellationToken.None;
        try
        {
            var source = createFile(directory, "chart.ojn", [1]);
            var path = createFile(directory, "audio.ojm", [1]);
            var cache = new OjmArchiveCache(3, 1024, (_, _, token) =>
            {
                Interlocked.Increment(ref loads);
                indexToken = token;
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                token.ThrowIfCancellationRequested();
                return createArchive([1]);
            });
            var first = cache.GetAllAsync(source, path, cancelled.Token);
            Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
            var second = cache.GetAllAsync(source, path);
            cancelled.Cancel();
            Assert.CatchAsync<OperationCanceledException>(async () => await first);
            Assert.That(indexToken.IsCancellationRequested, Is.False);
            release.Set();
            var result = await second.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(await cache.GetAllAsync(source, path), Is.SameAs(result));
            Assert.That(cache.IsCurrentArchive(source, result), Is.True);
            Assert.That(loads, Is.EqualTo(1));
        }
        finally { release.Set(); System.IO.Directory.Delete(directory, true); }
    }

    [Test]
    public async Task CancellingQueuedSourceRemovesItsWorkBeforeAnyLoaderStarts()
    {
        var directory = createDirectory();
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        using var cancelled = new CancellationTokenSource();
        var loads = 0;
        Task<OjmArchive>? first = null;
        try
        {
            var source = createFile(directory, "first.ojn", [1]);
            var queued = createFile(directory, "queued.ojn", [1]);
            var next = createFile(directory, "next.ojn", [1]);
            var path = createFile(directory, "audio.ojm", [1]);
            var cache = new OjmArchiveCache(3, 1024, (_, _, token) =>
            {
                Interlocked.Increment(ref loads);
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                token.ThrowIfCancellationRequested();
                return createArchive([1]);
            }, indexConcurrency: 1);
            first = cache.GetAllAsync(source, path);
            Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
            var abandoned = cache.GetAllAsync(queued, path, cancelled.Token);
            cancelled.Cancel();
            Assert.CatchAsync<OperationCanceledException>(async () => await abandoned);
            var current = cache.GetAllAsync(next, path);
            release.Set();
            await Task.WhenAll(first, current).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(loads, Is.EqualTo(2));
        }
        finally
        {
            release.Set();
            if (first != null) await first.WaitAsync(TimeSpan.FromSeconds(5));
            System.IO.Directory.Delete(directory, true);
        }
    }

    [Test]
    public async Task AbandonedRunningEntryCannotRemoveItsReplacementWhenItFailsLater()
    {
        var directory = createDirectory();
        using var release = new ManualResetEventSlim();
        using var entered = new ManualResetEventSlim();
        using var cancelled = new CancellationTokenSource();
        var loads = 0;
        try
        {
            var source = createFile(directory, "chart.ojn", [1]);
            var path = createFile(directory, "audio.ojm", [1]);
            var cache = new OjmArchiveCache(3, 1024, (_, _, _) =>
            {
                if (Interlocked.Increment(ref loads) == 1)
                {
                    entered.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                    throw new System.IO.IOException("abandoned generation");
                }
                return createArchive([2]);
            }, indexConcurrency: 1);
            var old = cache.GetAllAsync(source, path, cancelled.Token);
            Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
            cancelled.Cancel();
            Assert.CatchAsync<OperationCanceledException>(async () => await old);
            var replacement = cache.GetAllAsync(source, path);
            release.Set();
            var result = await replacement.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(cache.IsCurrentArchive(source, result), Is.True);
            Assert.That(await cache.GetAllAsync(source, path), Is.SameAs(result));
            Assert.That(loads, Is.EqualTo(2));
        }
        finally { release.Set(); System.IO.Directory.Delete(directory, true); }
    }

    [Test]
    public async Task FinalWaiterCancellationReachesRunningLoaderAndReleasesTheSlot()
    {
        var directory = createDirectory();
        using var entered = new ManualResetEventSlim();
        using var exited = new ManualResetEventSlim();
        using var cancelled = new CancellationTokenSource();
        var loads = 0;
        try
        {
            var source = createFile(directory, "chart.ojn", [1]);
            var path = createFile(directory, "audio.ojm", [1]);
            var cache = new OjmArchiveCache(3, 1024, (_, _, token) =>
            {
                if (Interlocked.Increment(ref loads) == 1)
                {
                    entered.Set();
                    try
                    {
                        if (!token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                        token.ThrowIfCancellationRequested();
                    }
                    finally { exited.Set(); }
                }
                return createArchive([1]);
            }, indexConcurrency: 1);
            var first = cache.GetAllAsync(source, path, cancelled.Token);
            Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
            cancelled.Cancel();
            Assert.CatchAsync<OperationCanceledException>(async () => await first);
            Assert.That(exited.Wait(TimeSpan.FromSeconds(5)), Is.True);
            Assert.That((await cache.GetAllAsync(source, path).WaitAsync(TimeSpan.FromSeconds(5))).Samples.ContainsKey(1), Is.True);
            Assert.That(loads, Is.EqualTo(2));
        }
        finally { cancelled.Cancel(); System.IO.Directory.Delete(directory, true); }
    }
}
