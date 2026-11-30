using System;
using System.IO;
using System.Linq;
using System.Threading;
using NUnit.Framework;
using osu.Game.Beatmaps;
using osu.Game.Collections;
using osu.Game.Database;
using osu.Game.Extensions;
using osu.Game.Models;
using osu.Game.Rulesets;
using osu.Game.Rulesets.O2Lazer.Import;
using osu.Game.Scoring;

namespace osu.Game.Rulesets.O2Lazer.Tests.Normal.Clean;

public partial class O2JamLegacyLibraryMigrationTest
{
    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void ClearReimportRestoresScoreLinksAndReplayAttachments(bool restart, bool refresh) => runProjectionTest((realm, storage) =>
    {
        var saved = seedRecoveryLibrary(realm, storage);
        Assert.That(new O2JamLibraryWriter(realm, storage).DeleteAll(), Is.EqualTo(1));
        RealmAccess? reopened = null;
        try
        {
            if (restart)
            {
                realm.Dispose();
                reopened = new RealmAccess(storage, "client.realm");
            }
            var current = reopened ?? realm;
            if (refresh)
            {
                using var backend = new O2JamRealmLibraryBackend(current, storage, null, null);
                var summary = backend.Refresh(storage.GetFullPath(""), null, CancellationToken.None);
                Assert.That(summary.Imported, Is.EqualTo(1));
                Assert.That(summary.Failed + summary.PendingNotifications, Is.Zero);
            }
            else
                Assert.That(new O2JamLibraryWriter(current, storage).Write(saved.Plan), Is.EqualTo(O2JamLibraryWriteResult.Imported));
            current.Run(database =>
            {
                var active = database.All<BeatmapInfo>().AsEnumerable().Single(beatmap => !beatmap.BeatmapSet!.DeletePending);
                var score = database.Find<ScoreInfo>(saved.ScoreId)!;
                Assert.Multiple(() =>
                {
                    Assert.That(active.ID, Is.Not.EqualTo(saved.BeatmapId));
                    Assert.That(score.BeatmapInfo?.ID, Is.EqualTo(active.ID));
                    Assert.That(score.BeatmapHash, Is.EqualTo(saved.BeatmapHash));
                    Assert.That(score.TotalScore, Is.EqualTo(12345));
                    Assert.That(score.MaxCombo, Is.EqualTo(123));
                    Assert.That(score.DeletePending, Is.False);
                    Assert.That(score.Files.Single().File.Hash, Is.EqualTo(saved.ReplayHash));
                    Assert.That(active.Scores.Single().ID, Is.EqualTo(saved.ScoreId));
                    Assert.That(database.All<BeatmapCollection>().Single().BeatmapMD5Hashes, Does.Contain(saved.Md5));
                });
            });
            using var replay = new RealmFileStore(current, storage).Store.GetStream(new RealmFile { Hash = saved.ReplayHash }.GetStoragePath());
            using var bytes = new MemoryStream();
            replay.CopyTo(bytes);
            Assert.That(bytes.ToArray(), Is.EqualTo(recovery_replay));
        }
        finally { reopened?.Dispose(); }
    });

    [TestCase(false)]
    [TestCase(true)]
    public void UnchangedRefreshRestoresEarlierMissedScoreLinks(bool detached) => runProjectionTest((realm, storage) =>
    {
        var saved = seedRecoveryLibrary(realm, storage);
        var writer = new O2JamLibraryWriter(realm, storage);
        writer.DeleteAll();
        writer.Write(saved.Plan);
        realm.Write(database => database.Find<ScoreInfo>(saved.ScoreId)!.BeatmapInfo = detached ? null : database.Find<BeatmapInfo>(saved.BeatmapId));
        using var backend = new O2JamRealmLibraryBackend(realm, storage, null, null);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var summary = backend.Refresh(storage.GetFullPath(""), null, CancellationToken.None);
            Assert.That(summary.AlreadyPresent, Is.EqualTo(1));
            Assert.That(summary.Imported + summary.Updated + summary.Failed + summary.PendingNotifications, Is.Zero);
            Assert.That(realm.Run(database => database.Find<ScoreInfo>(saved.ScoreId)!.BeatmapInfo!.BeatmapSet!.DeletePending), Is.False);
        }
    });

    [Test]
    public void ReimportRestoresEachDifficultyWithoutGuessingAnUnlinkedLegacyHash() => runProjectionTest((realm, storage) =>
    {
        var path = storage.GetFullPath("three-slots.ojn");
        File.WriteAllBytes(path, createThreeSlotSource());
        var plan = new O2JamImportPlanner().Create(path);
        var writer = new O2JamLibraryWriter(realm, storage);
        writer.Write(plan);
        var saved = realm.Write(database => database.All<BeatmapInfo>().AsEnumerable().Select(beatmap =>
        {
            var score = database.Add(new ScoreInfo(beatmap, beatmap.Ruleset) { TotalScore = 12345 });
            return (score.ID, beatmap.Hash, beatmap.MD5Hash);
        }).ToArray());
        var legacyId = realm.Write(database => database.Add(new ScoreInfo
        {
            Ruleset = database.Find<RulesetInfo>(O2LazerIdentity.ShortName)!,
            BeatmapInfo = null,
            BeatmapHash = plan.SourceHash,
        }).ID);
        writer.DeleteAll();
        writer.Write(plan);
        Assert.That(O2JamLocalScoreLinks.Restore(realm, storage.GetFullPath(""), CancellationToken.None), Is.Zero);
        realm.Run(database =>
        {
            foreach (var score in saved)
            {
                var restored = database.Find<ScoreInfo>(score.ID)!;
                Assert.That(restored.BeatmapInfo!.BeatmapSet!.DeletePending, Is.False);
                Assert.That(restored.BeatmapInfo.Hash, Is.EqualTo(score.Hash));
                Assert.That(restored.BeatmapInfo.MD5Hash, Is.EqualTo(score.MD5Hash));
                Assert.That(restored.TotalScore, Is.EqualTo(12345));
            }
            Assert.That(database.Find<ScoreInfo>(legacyId)!.BeatmapInfo, Is.Null);
        });
    });

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(4)]
    [TestCase(5)]
    [TestCase(6)]
    [TestCase(7)]
    public void ScoreLinkRepairRefusesAmbiguousOrUnprovenTargets(int conflict) => runProjectionTest((realm, storage) =>
    {
        var saved = seedRecoveryLibrary(realm, storage);
        var writer = new O2JamLibraryWriter(realm, storage);
        writer.DeleteAll();
        writer.Write(saved.Plan);
        realm.Write(database =>
        {
            var score = database.Find<ScoreInfo>(saved.ScoreId)!;
            score.BeatmapInfo = null;
            var active = database.All<BeatmapInfo>().AsEnumerable().Single(beatmap => !beatmap.BeatmapSet!.DeletePending);
            if (conflict is 0 or 1 or 7)
            {
                var duplicate = new BeatmapSetInfo { Hash = "ambiguous-score-target" };
                var ruleset = conflict == 1 ? database.Add(new RulesetInfo("foreign", "Foreign", "test", -1)) : active.Ruleset;
                duplicate.Beatmaps.Add(new BeatmapInfo(ruleset) { BeatmapSet = duplicate, Hash = conflict == 7 ? saved.BeatmapHash.ToUpperInvariant() : saved.BeatmapHash });
                database.Add(duplicate);
            }
            if (conflict == 2)
                database.Add(new ScoreInfo { Ruleset = database.Add(new RulesetInfo("foreign", "Foreign", "test", -1)), BeatmapHash = saved.BeatmapHash, BeatmapInfo = null });
            if (conflict == 3)
                active.Metadata.Tags = active.Metadata.Tags.Replace("projection:1:", "projection:2:");
            if (conflict == 4)
                active.Hash = score.BeatmapHash = saved.Plan.SourceHash;
            if (conflict == 5)
                active.BeatmapSet!.Files.Clear();
            if (conflict == 6)
                database.Add(new ScoreInfo(active, active.Ruleset) { BeatmapHash = "unrelated-hash" });
        });
        Assert.That(O2JamLocalScoreLinks.Restore(realm, storage.GetFullPath(""), CancellationToken.None), Is.Zero);
        Assert.That(realm.Run(database => database.Find<ScoreInfo>(saved.ScoreId)!.BeatmapInfo), Is.Null);
        if (conflict == 2)
            Assert.That(realm.Run(database => database.All<ScoreInfo>().AsEnumerable().All(score => score.BeatmapInfo == null)), Is.True);
        if (conflict == 6)
            Assert.That(realm.Run(database => database.All<ScoreInfo>().AsEnumerable().Single(score => score.ID != saved.ScoreId).BeatmapInfo), Is.Not.Null);
    });

    [Test]
    public void ScoreRepairStaysWithinTheRefreshedDirectory() => runProjectionTest((realm, storage) =>
    {
        var saved = seedRecoveryLibrary(realm, storage);
        var writer = new O2JamLibraryWriter(realm, storage);
        writer.DeleteAll();
        var sourceDirectory = storage.GetFullPath("library-other");
        Directory.CreateDirectory(sourceDirectory);
        var moved = Path.Combine(sourceDirectory, "original.ojn");
        File.Move(saved.Plan.SourcePath, moved);
        writer.Write(new O2JamImportPlanner().Create(moved));
        realm.Write(database => database.Find<ScoreInfo>(saved.ScoreId)!.BeatmapInfo = null);
        Assert.That(O2JamLocalScoreLinks.Restore(realm, storage.GetFullPath("library"), CancellationToken.None), Is.Zero);
        Assert.That(realm.Run(database => database.Find<ScoreInfo>(saved.ScoreId)!.BeatmapInfo), Is.Null);
        Assert.That(O2JamLocalScoreLinks.Restore(realm, sourceDirectory, CancellationToken.None), Is.EqualTo(1));
        Assert.That(O2JamLocalScoreLinks.Restore(realm, sourceDirectory, CancellationToken.None), Is.Zero);
    });

    [TestCase(false)]
    [TestCase(true)]
    public void ImportScoreReassociationRollsBackWithTheModelTransaction(bool cancel) => runProjectionTest((realm, storage) =>
    {
        var saved = seedRecoveryLibrary(realm, storage);
        new O2JamLibraryWriter(realm, storage).DeleteAll();
        using var cancellation = new CancellationTokenSource();
        var sawNewLink = false;
        var writer = new O2JamLibraryWriter(realm, storage, (stage, _) =>
        {
            if (stage != O2JamLibraryWriteStage.BeforeCommit)
                return;
            sawNewLink = realm.Run(database => database.Find<ScoreInfo>(saved.ScoreId)!.BeatmapInfo?.ID != saved.BeatmapId);
            if (cancel)
                cancellation.Cancel();
            else
                throw new IOException("Injected failure after native score reassociation.");
        });
        if (cancel)
            Assert.Throws<OperationCanceledException>(() => writer.WriteBatch([new O2JamLibraryWriteRequest(saved.Plan)], cancellation.Token));
        else
            Assert.Throws<IOException>(() => writer.Write(saved.Plan));
        Assert.That(sawNewLink, Is.True);
        realm.Run(database =>
        {
            var score = database.Find<ScoreInfo>(saved.ScoreId)!;
            Assert.That(score.BeatmapInfo?.ID, Is.EqualTo(saved.BeatmapId));
            Assert.That(score.BeatmapHash, Is.EqualTo(saved.BeatmapHash));
            Assert.That(score.Files.Single().File.Hash, Is.EqualTo(saved.ReplayHash));
            Assert.That(database.All<BeatmapSetInfo>().Count(), Is.EqualTo(1));
        });
    });

    [Test]
    public void CancelledHistoricalScoreRepairKeepsTheExistingLink() => runProjectionTest((realm, storage) =>
    {
        var saved = seedRecoveryLibrary(realm, storage);
        var writer = new O2JamLibraryWriter(realm, storage);
        writer.DeleteAll();
        writer.Write(saved.Plan);
        realm.Write(database => database.Find<ScoreInfo>(saved.ScoreId)!.BeatmapInfo = database.Find<BeatmapInfo>(saved.BeatmapId));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => O2JamLocalScoreLinks.Restore(realm, storage.GetFullPath(""), cancellation.Token));
        Assert.That(realm.Run(database => database.Find<ScoreInfo>(saved.ScoreId)!.BeatmapInfo!.ID), Is.EqualTo(saved.BeatmapId));
    });

    [Test]
    public void FailedRefreshDoesNotRepairUnverifiedHistoricalScoreLinks() => runProjectionTest((realm, storage) =>
    {
        var saved = seedRecoveryLibrary(realm, storage);
        var writer = new O2JamLibraryWriter(realm, storage);
        writer.DeleteAll();
        writer.Write(saved.Plan);
        realm.Write(database => database.Find<ScoreInfo>(saved.ScoreId)!.BeatmapInfo = null);
        var broken = storage.GetFullPath("broken.ojn");
        File.WriteAllBytes(broken, [1, 2, 3]);
        using var backend = new O2JamRealmLibraryBackend(realm, storage, null, null);
        Assert.That(backend.Refresh(storage.GetFullPath(""), null, CancellationToken.None).Failed, Is.EqualTo(1));
        Assert.That(realm.Run(database => database.Find<ScoreInfo>(saved.ScoreId)!.BeatmapInfo), Is.Null);
        File.Delete(broken);
        Assert.That(backend.Refresh(storage.GetFullPath(""), null, CancellationToken.None).Failed, Is.Zero);
        Assert.That(realm.Run(database => database.Find<ScoreInfo>(saved.ScoreId)!.BeatmapInfo!.BeatmapSet!.DeletePending), Is.False);
    });
}
