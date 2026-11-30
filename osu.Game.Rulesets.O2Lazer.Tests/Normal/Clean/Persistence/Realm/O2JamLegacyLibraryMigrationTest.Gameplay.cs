using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Framework.Development;
using osu.Game.Beatmaps;
using osu.Game.Rulesets.O2Lazer.Import;

namespace osu.Game.Rulesets.O2Lazer.Tests.Normal.Clean;

public partial class O2JamLegacyLibraryMigrationTest
{
    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public void GameplayOrSongSelectWaitDoesNotHoldTheNativeRealmWriteLock(bool cancel, bool songSelect) => runProjectionTest((realm, storage) =>
    {
        var saved = seedRecoveryLibrary(realm, storage);
        var paused = 1;
        using var entered = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var callbacks = new ConcurrentQueue<Action>();
        using var work = new O2JamLibraryWorkGate(() =>
        {
            if (Volatile.Read(ref paused) == 0) return false;
            entered.Set();
            return !songSelect;
        }, songSelect ? callbacks.Enqueue : null,
            songSelect ? () => Volatile.Read(ref paused) != 0
                ? O2JamLibraryUiState.SongSelectBusy : O2JamLibraryUiState.OutsideSongSelect : null,
            callbacks.Enqueue);
        if (songSelect)
        {
            work.ProbeUi();
            Assert.That(callbacks.TryDequeue(out var sample), Is.True);
            sample!();
            entered.Reset();
        }
        using var backend = new O2JamRealmLibraryBackend(realm, storage, null, null, work);
        var refresh = Task.Run(() => backend.Refresh(storage.GetFullPath(string.Empty), null, cancellation.Token));
        try
        {
            Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
            var played = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Task.Run(() => realm.Write(database => database.Find<BeatmapInfo>(saved.BeatmapId)!.LastPlayed = played))
                .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            // This fixture occupies the update frame, so advance its native read view
            // explicitly after the independent thread's committed foreground write.
            realm.Realm.Refresh();
            Assert.That(refresh.IsCompleted, Is.False);
            if (cancel)
            {
                cancellation.Cancel();
                Assert.Throws<OperationCanceledException>(() => refresh.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult());
            }
            else
            {
                Volatile.Write(ref paused, 0);
                if (songSelect)
                {
                    Assert.That(SpinWait.SpinUntil(() => !callbacks.IsEmpty, TimeSpan.FromSeconds(5)), Is.True);
                    Assert.That(callbacks.TryDequeue(out var sample), Is.True);
                    sample!();
                }
                Assert.That(refresh.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult().AlreadyPresent, Is.EqualTo(1));
            }
            realm.Realm.Refresh();
            Assert.That(realm.Run(database => database.Find<BeatmapInfo>(saved.BeatmapId)!.LastPlayed), Is.EqualTo(played));
            assertSavedLibrary(realm, storage, saved);
        }
        finally
        {
            Volatile.Write(ref paused, 0);
            cancellation.Cancel();
            try { refresh.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
        }
    });

    [Test]
    public void GameplayWaitRefusesToBlockTheNativeUpdateThread() => runProjectionTest((_, _) =>
    {
        Assert.That(ThreadSafety.IsUpdateThread, Is.True);
        using var work = new O2JamLibraryWorkGate(() => true);
        Assert.Throws<InvalidOperationException>(() => work.Wait(CancellationToken.None));
    });
}
