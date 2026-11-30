using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading;
using NUnit.Framework;
using osu.Game.IO;
using osu.Game.Rulesets.O2Lazer.Difficulty;
using osu.Game.Rulesets.O2Lazer.Import;

namespace osu.Game.Rulesets.O2Lazer.Tests.Normal.Clean;

public partial class O2JamLegacyLibraryMigrationTest
{
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void NativeReadAheadPreservesSavedLibraryAndAtomicCacheWrites(bool wrapped, bool failCommit) => runProjectionTest((realm, storage) =>
    {
        var saved = seedRecoveryLibrary(realm, storage);
        uint[] ids = [200, 300];
        foreach (var id in ids)
        {
            var path = storage.GetFullPath($"{id}.ojn");
            File.WriteAllBytes(path, recoverySource(id));
            new O2JamLibraryWriter(realm, storage).Write(new O2JamImportPlanner().Create(path));
        }
        var reads = new ConcurrentQueue<(string Path, int Thread)>();
        var probe = new FilePreparationProbe(storage, path => reads.Enqueue((path, Environment.CurrentManagedThreadId)));
        var writer = new O2JamLibraryWriter(realm, wrapped ? new WrappedStorage(probe) : probe, (stage, index) =>
        {
            if (failCommit && stage == O2JamLibraryWriteStage.DifficultySourceWritten && index == 1)
                throw new IOException("Injected cache transaction failure after the second source.");
        });
        var processorThread = Environment.CurrentManagedThreadId;
        Assert.That(new O2JamLibraryDifficultyProcessor(writer, readAhead: true)
            .Process(storage.GetFullPath(string.Empty), null, CancellationToken.None), Is.EqualTo(failCommit ? 3 : 0));
        Assert.Multiple(() =>
        {
            Assert.That(reads, Has.Count.EqualTo(3));
            Assert.That(reads.Select(read => read.Path).Distinct().Count(), Is.EqualTo(3));
            Assert.That(reads.Any(read => read.Thread != processorThread), Is.True);
            Assert.That(((IO2JamLibraryDifficultyStore)writer).GetPendingDifficultySources(storage.GetFullPath(string.Empty), CancellationToken.None),
                Has.Count.EqualTo(failCommit ? 3 : 0));
        });
        assertSavedLibrary(realm, storage, saved, expectedSets: 3);
    });
}
