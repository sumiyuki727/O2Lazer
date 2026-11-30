using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using NUnit.Framework;
using osu.Framework.Extensions;
using osu.Framework.Platform;
using osu.Game.Database;
using osu.Game.Extensions;
using osu.Game.Models;
using osu.Game.IO;
using osu.Game.Rulesets.O2Lazer.Import;

namespace osu.Game.Rulesets.O2Lazer.Tests.Normal.Clean;

public partial class O2JamLegacyLibraryMigrationTest
{
    [TestCase(false)]
    [TestCase(true)]
    [Platform("Win")]
    public void HealthyBatchVerifiesSharedFilesOnceOutsideTheWriteTransaction(bool wrapped) => runProjectionTest((realm, storage) =>
    {
        var saved = seedRecoveryLibrary(realm, storage);
        var path = storage.GetFullPath("shared-cover.ojn");
        var bytes = recoverySource(200);
        bytes[^1] = saved.Plan.Background[^1];
        File.WriteAllBytes(path, bytes);
        var plan = new O2JamImportPlanner().Create(path);
        Assert.That(plan.Background, Is.EqualTo(saved.Plan.Background));
        new O2JamLibraryWriter(realm, storage).Write(plan);
        var reads = new List<(string Path, bool Writing)>();
        var probe = new FilePreparationProbe(storage, file => reads.Add((file, realm.Run(database => database.IsInTransaction))));
        var writer = new O2JamLibraryWriter(realm, wrapped ? new WrappedStorage(probe) : probe);
        var results = writer.WriteBatch([new O2JamLibraryWriteRequest(saved.Plan), new O2JamLibraryWriteRequest(plan)]);
        Assert.That(results, Is.All.EqualTo(O2JamLibraryWriteResult.AlreadyPresent));
        Assert.That(reads, Has.Count.EqualTo(3), "Two sources share one cover; each unique stored file is verified once.");
        Assert.That(reads.All(read => !read.Writing), Is.True);
        Assert.That(reads.Select(read => read.Path).Distinct().Count(), Is.EqualTo(3));
        assertSavedLibrary(realm, storage, saved, expectedSets: 2);
    });

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    [Platform("Win")]
    public void PreparedGuardsProtectReservationsThroughCommitAndReleaseOnCancellation(bool cancel, bool wrapped) => runProjectionTest((realm, storage) =>
    {
        var saved = seedRecoveryLibrary(realm, storage);
        var path = storage.GetFullPath("prepared.ojn");
        File.WriteAllBytes(path, recoverySource(200));
        var plan = new O2JamImportPlanner().Create(path);
        var requests = new[] { new O2JamLibraryWriteRequest(plan) };
        var hashes = recoveryHashes(requests);
        var files = new RealmFileStore(realm, storage);
        realm.Write(database =>
        {
            using var source = new MemoryStream(plan.SourceData, writable: false);
            using var image = new MemoryStream(plan.Background, writable: false);
            files.Add(source, database);
            files.Add(image, database);
        });
        using var cancellation = new CancellationTokenSource();
        var prepared = false;
        var writer = new O2JamLibraryWriter(realm, wrapped ? new WrappedStorage(storage) : storage, (stage, _) =>
        {
            if (stage != O2JamLibraryWriteStage.FilesPrepared || prepared)
                return;
            prepared = true;
            foreach (var hash in hashes)
            {
                var filePath = files.Storage.GetFullPath(new RealmFile { Hash = hash }.GetStoragePath());
                Assert.Throws<IOException>(() =>
                {
                    using var edit = new FileStream(filePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                });
                Assert.Throws<IOException>(() => File.Delete(filePath));
            }
            files.Cleanup();
            Assert.That(realm.Run(database => hashes.All(hash => database.Find<RealmFile>(hash) != null)), Is.True);
            if (cancel)
                cancellation.Cancel();
        });
        if (cancel)
            Assert.Throws<OperationCanceledException>(() => writer.WriteBatch(requests, cancellation.Token));
        else
            Assert.That(writer.WriteBatch(requests), Is.All.EqualTo(O2JamLibraryWriteResult.Imported));
        Assert.That(prepared, Is.True);
        assertSavedLibrary(realm, storage, saved, expectedSets: cancel ? 1 : 2);
        foreach (var hash in hashes)
        {
            using var edit = new FileStream(files.Storage.GetFullPath(new RealmFile { Hash = hash }.GetStoragePath()), FileMode.Open, FileAccess.Write, FileShare.None);
        }
        if (cancel)
        {
            files.Cleanup();
            Assert.That(hashes.Any(hash => storedFileExists(storage, hash)), Is.False);
            Assert.That(writer.WriteBatch(requests), Is.All.EqualTo(O2JamLibraryWriteResult.Imported));
            assertSavedLibrary(realm, storage, saved, expectedSets: 2);
        }
    });

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void StreamsWithoutNativeFileGuardsRetainNativeCommitChecks(bool background, bool wrapped) => runProjectionTest((realm, storage) =>
    {
        var saved = seedRecoveryLibrary(realm, storage);
        var hash = saved.FileHashes[background ? 1 : 0];
        var path = storage.GetStorageForDirectory("files").GetFullPath(new RealmFile { Hash = hash }.GetStoragePath());
        var probe = new FilePreparationProbe(storage, _ => { }, memory: true);
        var writer = new O2JamLibraryWriter(realm, wrapped ? new WrappedStorage(probe) : probe, (stage, _) =>
        {
            if (stage != O2JamLibraryWriteStage.FilesPrepared)
                return;
            var bytes = File.ReadAllBytes(path);
            bytes[0] ^= 1;
            File.WriteAllBytes(path, bytes);
        });
        Assert.That(writer.Write(saved.Plan), Is.EqualTo(O2JamLibraryWriteResult.Updated));
        Assert.That(File.ReadAllBytes(path), Is.EqualTo(background ? saved.Plan.Background : saved.Plan.SourceData));
        assertSavedLibrary(realm, storage, saved);
    });

    [TestCase(false)]
    [TestCase(true)]
    [Platform("Win")]
    public void PreparationFailureReleasesEarlierGuardsAndKeepsUserRecords(bool wrapped) => runProjectionTest((realm, storage) =>
    {
        var saved = seedRecoveryLibrary(realm, storage);
        var backgroundPath = new RealmFile { Hash = saved.FileHashes[1] }.GetStoragePath();
        var probe = new FilePreparationProbe(storage, path =>
        {
            if (path.EndsWith(backgroundPath, StringComparison.Ordinal))
                throw new IOException("Injected preparation read failure.");
        });
        var writer = new O2JamLibraryWriter(realm, wrapped ? new WrappedStorage(probe) : probe);
        Assert.Throws<IOException>(() => writer.Write(saved.Plan));
        using (new FileStream(storage.GetStorageForDirectory("files").GetFullPath(
            new RealmFile { Hash = saved.FileHashes[0] }.GetStoragePath()), FileMode.Open, FileAccess.Write, FileShare.None)) { }
        assertSavedLibrary(realm, storage, saved);
    });

    [Test]
    [Platform("Win")]
    public void WrappedStorageWithLooseReadSharingStillGetsAStrictGuard() => runProjectionTest((realm, storage) =>
    {
        var saved = seedRecoveryLibrary(realm, storage);
        var probe = new FilePreparationProbe(storage, _ => { }, looseSharing: true);
        var writer = new O2JamLibraryWriter(realm, new WrappedStorage(probe), (stage, _) =>
        {
            if (stage != O2JamLibraryWriteStage.FilesPrepared)
                return;
            foreach (var hash in saved.FileHashes)
            {
                var path = storage.GetStorageForDirectory("files").GetFullPath(new RealmFile { Hash = hash }.GetStoragePath());
                Assert.Throws<IOException>(() =>
                {
                    using var edit = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                });
            }
        });
        Assert.That(writer.Write(saved.Plan), Is.EqualTo(O2JamLibraryWriteResult.AlreadyPresent));
        assertSavedLibrary(realm, storage, saved);
    });

    [Test]
    [Platform("Win")]
    public void RetargetedWrapperDoesNotReuseThePreviousStorageGuards() => runProjectionTest((realm, storage) =>
    {
        var saved = seedRecoveryLibrary(realm, storage);
        var relocated = storage.GetStorageForDirectory("relocated");
        var wrapper = new RetargetableImportStorage(storage);
        var writer = new O2JamLibraryWriter(realm, wrapper, (stage, _) =>
        {
            if (stage == O2JamLibraryWriteStage.FilesPrepared)
                wrapper.Retarget(relocated);
        });
        Assert.That(writer.Write(saved.Plan), Is.EqualTo(O2JamLibraryWriteResult.Updated));
        var files = new RealmFileStore(realm, relocated);
        foreach (var hash in saved.FileHashes)
        {
            using var stream = files.Storage.GetStream(new RealmFile { Hash = hash }.GetStoragePath());
            Assert.That(stream.ComputeSHA2Hash(), Is.EqualTo(hash));
        }
        assertSavedLibrary(realm, storage, saved);
    });

    private sealed class RetargetableImportStorage(Storage storage) : WrappedStorage(storage)
    {
        internal void Retarget(Storage target) => ChangeTargetStorage(target);
    }

    private sealed class FilePreparationProbe(Storage root, Action<string> read, bool memory = false, bool looseSharing = false) : NativeStorage(root.GetFullPath(string.Empty), null)
    {
        public override Storage GetStorageForDirectory(string path) => new FilePreparationProbe(root.GetStorageForDirectory(path), read, memory, looseSharing);

        public override Stream GetStream(string path, FileAccess access = FileAccess.Read, FileMode mode = FileMode.OpenOrCreate)
        {
            if (access == FileAccess.Read)
                read(path);
            var stream = base.GetStream(path, access, mode);
            if (looseSharing && access == FileAccess.Read && stream is FileStream file)
            {
                using (stream)
                    return new FileStream(file.Name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            }
            if (!memory || access != FileAccess.Read || stream == null)
                return stream!;
            using (stream)
            {
                var copy = new MemoryStream();
                stream.CopyTo(copy);
                copy.Position = 0;
                return copy;
            }
        }
    }
}
