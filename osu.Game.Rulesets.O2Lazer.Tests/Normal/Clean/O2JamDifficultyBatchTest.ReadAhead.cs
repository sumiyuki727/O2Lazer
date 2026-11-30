using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Game.Rulesets.O2Lazer.Difficulty;
using osu.Game.Rulesets.O2Lazer.Import;

namespace osu.Game.Rulesets.O2Lazer.Tests.Normal.Clean;

public partial class O2JamDifficultyBatchTest
{
    [TestCase(false)]
    [TestCase(true)]
    public void ReadAheadPreservesResultsAndOneReadPerSource(bool enabled)
    {
        using var inner = new BatchStore(17);
        var store = new ReadAheadStore(inner);
        var processorThread = Environment.CurrentManagedThreadId;
        Assert.That(new O2JamLibraryDifficultyProcessor(store, readAhead: enabled)
            .Process(inner.DirectoryPath, null, CancellationToken.None), Is.Zero);
        var reads = store.Reads.ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(reads.Select(read => read.Id), Is.EqualTo(inner.Sources.Select(source => source.Source.SetId)));
            Assert.That(inner.ReadBatches, Is.EqualTo(new[] { 16, 1 }));
            Assert.That(inner.WriteBatches, Is.EqualTo(new[] { 16, 1 }));
            Assert.That(inner.Complete, Has.Count.EqualTo(17));
            Assert.That(store.MaximumActiveReads, Is.EqualTo(1));
            Assert.That(store.ActiveReads, Is.Zero);
            Assert.That(reads[1].Thread == processorThread, Is.EqualTo(!enabled));
        });
        foreach (var caches in inner.Complete.Values)
            Assert.That(caches.Select(cache => (cache.StarRating, cache.MaxCombo)),
                Is.EqualTo(inner.Complete.Values.First().Select(cache => (cache.StarRating, cache.MaxCombo))));
    }

    [Test]
    public void ImportCalculationKeepsSerialReadsEvenWhenReadAheadIsRequested()
    {
        using var inner = new BatchStore(3);
        var store = new ReadAheadStore(inner);
        var processorThread = Environment.CurrentManagedThreadId;
        var processor = new O2JamLibraryDifficultyProcessor(store, "concurrent", readAhead: true);
        Assert.That(processor.ProcessBatch(inner.Sources, CancellationToken.None).All(result => result.Failure == null), Is.True);
        Assert.That(store.Reads.All(read => read.Thread == processorThread), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void PrefetchedSourceFailureDoesNotLoseItsNeighboursOrRetryReads(bool ioFailure)
    {
        using var inner = new BatchStore(4);
        inner.Corrupt = inner.Sources[1].Source.SetId;
        var store = new ReadAheadStore(inner)
        {
            BeforeRead = source =>
            {
                if (ioFailure && source.Source.SetId == inner.Corrupt)
                    throw new System.IO.IOException("Injected read failure.");
            },
        };
        Assert.That(new O2JamLibraryDifficultyProcessor(store, readAhead: true)
            .Process(inner.DirectoryPath, null, CancellationToken.None), Is.EqualTo(1));
        Assert.Multiple(() =>
        {
            Assert.That(inner.Complete.Keys, Is.EquivalentTo(inner.Sources.Where(source => source.Source.SetId != inner.Corrupt).Select(source => source.Source.SetId)));
            Assert.That(store.Reads.Select(read => read.Id), Is.EqualTo(inner.Sources.Select(source => source.Source.SetId)));
            Assert.That(inner.WriteBatches, Is.EqualTo(new[] { 3 }));
            Assert.That(store.ActiveReads, Is.Zero);
        });
    }

    [Test]
    public void ReadAheadSkipsRecheckedCachesAndRejectedIdentities()
    {
        using var inner = new BatchStore(4);
        inner.Rejected = inner.Sources[1].Source.SetId;
        var completed = inner.Sources[2];
        inner.Complete.Add(completed.Source.SetId, completed.Source.DifficultyIdentities!.Select(identity =>
            new O2JamImportDifficultyCache(identity.Difficulty, 7.5, 42, O2JamManiaStarRating.CacheVersion)).ToArray());
        var store = new ReadAheadStore(inner);
        Assert.That(new O2JamLibraryDifficultyProcessor(store, readAhead: true)
            .Process(inner.DirectoryPath, null, CancellationToken.None), Is.EqualTo(1));
        Assert.That(store.Reads.Select(read => read.Id), Is.EqualTo(new[] { inner.Sources[0].Source.SetId, inner.Sources[3].Source.SetId }));
        Assert.That(inner.Complete[completed.Source.SetId][0].StarRating, Is.EqualTo(7.5));
    }

    [Test]
    public void InvalidDifficultySnapshotRemainsAnIsolatedSourceFailure()
    {
        using var inner = new BatchStore(3);
        var invalid = inner.Sources[1];
        inner.Sources[1] = invalid with { Source = invalid.Source with { DifficultyIdentities = null } };
        var store = new ReadAheadStore(inner);
        Assert.That(new O2JamLibraryDifficultyProcessor(store, readAhead: true)
            .Process(inner.DirectoryPath, null, CancellationToken.None), Is.EqualTo(1));
        Assert.That(inner.Complete.Keys, Is.EquivalentTo(new[] { inner.Sources[0].Source.SetId, inner.Sources[2].Source.SetId }));
        Assert.That(store.Reads.Select(read => read.Id), Does.Not.Contain(invalid.Source.SetId));
    }

    [Test]
    public async Task CancelledTailWaitsForPendingReadAndPublishesNoBatch()
    {
        using var inner = new BatchStore(3);
        using var cancellation = new CancellationTokenSource();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var store = new ReadAheadStore(inner)
        {
            BeforeRead = source =>
            {
                if (source.Source.SetId != inner.Sources[1].Source.SetId) return;
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            },
        };
        var task = Task.Run(() => new O2JamLibraryDifficultyProcessor(store, readAhead: true)
            .Process(inner.DirectoryPath, null, cancellation.Token));
        try
        {
            Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
            cancellation.Cancel();
            Assert.That(await Task.WhenAny(task, Task.Delay(100)), Is.Not.SameAs(task), "The blocked read still owns the storage session.");
        }
        finally { release.Set(); }
        Assert.ThrowsAsync<OperationCanceledException>(async () => await task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Multiple(() =>
        {
            Assert.That(store.ActiveReads, Is.Zero);
            Assert.That(inner.Complete, Is.Empty);
            Assert.That(inner.WriteBatches, Is.Empty);
            Assert.That(store.Reads.Select(read => read.Id), Does.Not.Contain(inner.Sources[2].Source.SetId));
        });
    }

    [Test]
    public void ConsumedSourceArraysAreReleasedBeforeTheNextPairAndBeforeCommit()
    {
        using var inner = new BatchStore(3);
        var references = new List<WeakReference<byte[]>>();
        var store = new ReadAheadStore(inner)
        {
            AfterRead = (source, bytes) =>
            {
                if (source.Source.SetId == inner.Sources[2].Source.SetId)
                {
                    GC.Collect();
                    Assert.That(references[0].TryGetTarget(out _), Is.False, "Only the current and next source may remain resident.");
                }
                references.Add(new WeakReference<byte[]>(bytes));
            },
            BeforeWrite = () =>
            {
                GC.Collect();
                Assert.That(references.All(reference => !reference.TryGetTarget(out _)), Is.True,
                    "The numeric cache transaction must not retain source arrays through completed Tasks.");
            },
        };
        Assert.That(new O2JamLibraryDifficultyProcessor(store, readAhead: true)
            .Process(inner.DirectoryPath, null, CancellationToken.None), Is.Zero);
        Assert.That(references, Has.Count.EqualTo(3));
    }

    private sealed class ReadAheadStore(BatchStore inner) : IO2JamLibraryDifficultyBatchStore
    {
        public ConcurrentQueue<(Guid Id, int Thread)> Reads { get; } = new();
        public Action<O2JamLibraryDifficultySource>? BeforeRead;
        public Action<O2JamLibraryDifficultySource, byte[]>? AfterRead;
        public Action? BeforeWrite;
        public int ActiveReads, MaximumActiveReads;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public byte[] ReadDifficultySource(O2JamLibraryDifficultySource source)
        {
            var active = Interlocked.Increment(ref ActiveReads);
            MaximumActiveReads = Math.Max(MaximumActiveReads, active);
            try
            {
                Reads.Enqueue((source.Source.SetId, Environment.CurrentManagedThreadId));
                BeforeRead?.Invoke(source);
                var bytes = (byte[])inner.ReadDifficultySource(source).Clone();
                AfterRead?.Invoke(source, bytes);
                return bytes;
            }
            finally { Interlocked.Decrement(ref ActiveReads); }
        }

        public IReadOnlyList<O2JamLibraryDifficultySource> GetPendingDifficultySources(string path, CancellationToken token) => inner.GetPendingDifficultySources(path, token);
        public IReadOnlyList<O2JamLibraryDifficultySourceCheck> RefreshDifficultySources(IReadOnlyList<O2JamLibraryDifficultySource> sources, CancellationToken token) => inner.RefreshDifficultySources(sources, token);
        public IReadOnlyList<O2JamLibraryDifficultyOutcome> WriteDifficultyBatch(IReadOnlyList<O2JamLibraryDifficultyCacheWrite> writes, CancellationToken token)
        {
            Assert.That(ActiveReads, Is.Zero, "Pending reads must finish before cache writes.");
            BeforeWrite?.Invoke();
            return inner.WriteDifficultyBatch(writes, token);
        }
        public O2JamLibraryDifficultySource RefreshDifficultySource(O2JamLibraryDifficultySource source, CancellationToken token) => inner.RefreshDifficultySource(source, token);
        public void WriteDifficulties(O2JamLibraryDifficultySource source, IReadOnlyList<O2JamImportDifficultyCache> difficulties, CancellationToken token) => inner.WriteDifficulties(source, difficulties, token);
    }
}
