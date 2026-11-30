using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using NUnit.Framework;
using O2Jam.Formats.Ojn;
using osu.Game.Beatmaps;
using osu.Game.Models;
using osu.Game.Rulesets.O2Lazer.Difficulty;
using osu.Game.Rulesets.O2Lazer.Import;
using osu.Game.Rulesets.O2Lazer.Integration.Formats.Ojn;

namespace osu.Game.Rulesets.O2Lazer.Tests.Normal.Clean;

public partial class O2JamLegacyLibraryMigrationTest
{
    [TestCase(false)]
    [TestCase(true)]
    public void ByteBoundedRollbackAndRetryPreserveScoresReplayAndCollections(bool cancel) => runProjectionTest((realm, storage) =>
    {
        var saved = seedRecoveryLibrary(realm, storage);
        var paths = new[] { saved.Plan.SourcePath, storage.GetFullPath("byte-a.ojn"), storage.GetFullPath("byte-b.ojn") };
        File.WriteAllBytes(paths[1], recoverySource(200));
        File.WriteAllBytes(paths[2], recoverySource(201));
        using var cancellation = new CancellationTokenSource();
        var reservations = 0;
        var fail = true;
        var writer = new O2JamLibraryWriter(realm, storage, (stage, _) =>
        {
            if (stage != O2JamLibraryWriteStage.FilesReserved || ++reservations != 3 || !fail)
                return;
            if (cancel)
                cancellation.Cancel();
            else
                throw new IOException("Injected byte-bounded transaction failure.");
        });
        var imported = writer.GetImportedSources().ToDictionary(pair => pair.Key,
            pair => pair.Value with { HasCurrentMetadata = false });
        var service = new O2JamImportService(new O2JamImportPlanner(), writer, _ => { },
            preparationBatchBytes: 2 * saved.Plan.SourceData.LongLength);
        var summary = cancel
            ? Assert.Throws<O2JamImportCancelledException>(() => service.Refresh(paths, imported, cancellationToken: cancellation.Token))!.Summary
            : service.Refresh(paths, imported);
        Assert.That(reservations, Is.EqualTo(3));
        Assert.That(summary.Imported, Is.EqualTo(1));
        Assert.That(summary.AlreadyPresent, Is.EqualTo(1));
        Assert.That(summary.Failed, Is.EqualTo(cancel ? 0 : 1));
        assertSavedLibrary(realm, storage, saved, expectedSets: 2);
        fail = false;
        var retry = service.Refresh(paths, writer.GetImportedSources());
        Assert.That(retry.Imported, Is.EqualTo(1));
        Assert.That(retry.Failed, Is.Zero);
        Assert.That(writer.GetImportedSources(), Has.Count.EqualTo(3));
        assertSavedLibrary(realm, storage, saved, expectedSets: 3);
        foreach (var path in paths)
        {
            using var guard = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
        }
    });

    [TestCase(false)]
    [TestCase(true)]
    public void SparseMeasureProjectionAndRefreshKeepScoresReplayAndCollections(bool reprepare) => runProjectionTest((realm, storage) =>
    {
        var saved = seedRecoveryLibrary(realm, storage, OjnTestData.CreateSparseChart(1_999_999));
        var document = new OjnReader().Read(saved.Plan.SourceData);
        Assert.That(new OjnBeatmapFactory().Create(document, OjnDifficulty.EX).HitObjects, Has.Count.EqualTo(1));
        assertSavedLibrary(realm, storage, saved);
        var errors = new List<Exception>();
        var writer = new O2JamLibraryWriter(realm, storage);
        var imported = writer.GetImportedSources().ToDictionary(pair => pair.Key,
            pair => reprepare ? pair.Value with { HasCurrentMetadata = false } : pair.Value);
        var summary = new O2JamImportService(new O2JamImportPlanner(), writer)
            .Refresh([saved.Plan.SourcePath], imported, failure: (failure, _) => errors.Add(failure));
        Assert.Multiple(() =>
        {
            Assert.That(summary.Failed, Is.Zero);
            Assert.That(summary.Imported + summary.Updated, Is.Zero);
            Assert.That(summary.AlreadyPresent, Is.EqualTo(1));
            Assert.That(errors, Is.Empty);
        });
        assertSavedLibrary(realm, storage, saved);
    });

    [TestCase(false)]
    [TestCase(true)]
    public void OverBudgetPlansReserveNothingAndKeepExistingUserRecords(bool background) => runProjectionTest((realm, storage) =>
    {
        var saved = seedRecoveryLibrary(realm, storage);
        var requests = replacementRequests(storage, saved.Plan.SourcePath);
        var original = requests[0].Plan;
        var limits = new OjnReadLimits(original.SourceData.Length, 4);
        requests[0] = requests[0] with { Plan = background
            ? original with { Background = new byte[limits.SourceBytes + 1] }
            : original with { SourceData = new byte[limits.SourceBytes + 1] } };
        var filesBefore = realm.Run(database => database.All<RealmFile>().AsEnumerable().Select(file => file.Hash).ToArray());
        var stages = 0;
        var notices = 0;
        var writer = new O2JamLibraryWriter(realm, storage, (_, _) => stages++, sourceLimits: limits);
        writer.BeatmapUpdated += _ => notices++;
        Assert.That(Assert.Throws<InvalidDataException>(() => writer.WriteBatch(requests))!.Message, Does.Contain("source byte budget"));
        Assert.That(stages, Is.Zero);
        Assert.That(notices, Is.Zero);
        Assert.That(realm.Run(database => database.All<RealmFile>().AsEnumerable().Select(file => file.Hash).ToArray()), Is.EquivalentTo(filesBefore));
        assertSavedLibrary(realm, storage, saved);
    });

    [Test]
    public void FailedSourceScanPreservesScoresReplayAndCollections() => runProjectionTest((realm, storage) =>
    {
        var saved = seedRecoveryLibrary(realm, storage);
        var bytes = File.ReadAllBytes(saved.Plan.SourcePath);
        using (var source = new FileStream(saved.Plan.SourcePath, FileMode.Append)) source.WriteByte(0);
        var limits = new OjnReadLimits(bytes.Length, 4);
        var writer = new O2JamLibraryWriter(realm, storage);
        var summary = new O2JamImportService(new O2JamImportPlanner(limits), writer, _ => { },
            path => O2JamSourceSnapshot.ReadHash(path, limits)).Refresh([saved.Plan.SourcePath], writer.GetImportedSources());
        Assert.That(summary.Failed, Is.EqualTo(1));
        Assert.That(summary.Imported + summary.Updated, Is.Zero);
        assertSavedLibrary(realm, storage, saved);
    });

    [Test]
    public void DifficultySourceReadRejectsExcessBeforeReturningPayload() => runProjectionTest((realm, storage) =>
    {
        var saved = seedRecoveryLibrary(realm, storage);
        var writer = new O2JamLibraryWriter(realm, storage, null,
            sourceLimits: new OjnReadLimits(saved.Plan.SourceData.Length - 1, 4));
        var imported = writer.GetImportedSources().Single();
        var source = new O2JamLibraryDifficultySource(imported.Key, imported.Value);
        Assert.That(Assert.Throws<InvalidDataException>(() => ((IO2JamLibraryDifficultyStore)writer).ReadDifficultySource(source))!.Message,
            Does.Contain("source byte budget"));
        assertSavedLibrary(realm, storage, saved);
    });
}
