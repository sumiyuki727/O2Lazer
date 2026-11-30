using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Game.Rulesets.O2Lazer.Difficulty;
using osu.Game.Rulesets.O2Lazer.Import;

namespace osu.Game.Rulesets.O2Lazer.Tests.Normal.Clean;

public partial class O2JamDifficultyBatchTest
{
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task GameplayStopsFurtherSourceReadsAndCacheWrites(bool readAhead, bool cancel)
    {
        using var inner = new BatchStore(3);
        var paused = 0;
        using var entered = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        using var work = new O2JamLibraryWorkGate(() =>
        {
            if (Volatile.Read(ref paused) == 0) return false;
            entered.Set();
            return true;
        });
        var store = new ReadAheadStore(inner)
        {
            AfterRead = (source, _) =>
            {
                if (source.Source.SetId == inner.Sources[0].Source.SetId)
                    Volatile.Write(ref paused, 1);
            },
        };
        var task = Task.Run(() => new O2JamLibraryDifficultyProcessor(store, readAhead: readAhead, work: work)
            .Process(inner.DirectoryPath, null, cancellation.Token));
        try
        {
            Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(await Task.WhenAny(task, Task.Delay(100)), Is.Not.SameAs(task));
            Assert.That(inner.SourceReads, Is.EqualTo(1));
            Assert.That(inner.WriteBatches, Is.Empty);
            if (cancel)
            {
                cancellation.Cancel();
                Assert.ThrowsAsync<OperationCanceledException>(async () => await task.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.That(inner.Complete, Is.Empty);
            }
            else
            {
                Volatile.Write(ref paused, 0);
                Assert.That(await task.WaitAsync(TimeSpan.FromSeconds(5)), Is.Zero);
                Assert.That(inner.Complete, Has.Count.EqualTo(3));
                Assert.That(inner.WriteBatches, Is.EqualTo(new[] { 3 }));
            }
            Assert.That(store.ActiveReads, Is.Zero);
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
    public async Task PausedConcurrentStarWorkerCanBeDisposedWithoutWaitingForGameplayToEnd()
    {
        using var inner = new BatchStore(1);
        using var entered = new ManualResetEventSlim();
        using var gate = new O2JamLibraryWorkGate(() => { entered.Set(); return true; });
        var pipeline = new O2JamLibraryDifficultyPipeline(inner, null, CancellationToken.None, gate);
        try
        {
            pipeline.Offer(inner.Sources[0]);
            Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
            await Task.Run(pipeline.Dispose).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.That(inner.SourceReads, Is.Zero);
            Assert.That(inner.Complete, Is.Empty);
        }
        finally { pipeline.Dispose(); }
    }
}
