using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using O2Jam.Core;
using O2Jam.Formats.Ojm;
using osu.Game.Beatmaps;
using osu.Game.Rulesets.O2Lazer.Audio;
using osu.Game.Rulesets.O2Lazer.Beatmaps;
using osu.Game.Rulesets.O2Lazer.Integration.Formats.Ojm;

namespace osu.Game.Rulesets.O2Lazer.Tests.Normal.Clean;

[TestFixture]
[NonParallelizable]
public class O2JamArchiveIndexLifetimeTest
{
    [Test]
    public void DisposingUnselectedResourcesDoesNotStartAnyIndex()
    {
        using var resources = new O2JamExternalChartResources(Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".ojn"), O2JamDifficulty.EX);
        resources.Dispose();
        resources.Dispose();
        Assert.CatchAsync<OperationCanceledException>(async () => await resources.Archive);
        Assert.That(resources.CanReuse, Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ResourceCancellationWaitsForTheFinalNativePlaybackLease(bool playback)
    {
        var directory = Path.Combine(Path.GetTempPath(), "o2lazer-index-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "chart.ojn");
        using var entered = new ManualResetEventSlim();
        using var exited = new ManualResetEventSlim();
        IDisposable? lease = null;
        try
        {
            File.WriteAllBytes(path, OjnTestData.CreateChart());
            File.WriteAllBytes(Path.Combine(directory, "o2ma100.ojm"), [1]);
            var cache = new OjmArchiveCache(3, 1024, (_, _, token) =>
            {
                entered.Set();
                try
                {
                    if (!token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5))) throw new TimeoutException();
                    token.ThrowIfCancellationRequested();
                    throw new AssertionException("The abandoned index must cancel.");
                }
                finally { exited.Set(); }
            });
            using var resources = new O2JamExternalChartResources(path, O2JamDifficulty.EX, cache);
            var task = resources.Archive;
            Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
            using var skin = new O2JamBeatmapSkin(task, null!, resources);
            if (playback) lease = ((IO2JamPlaybackLeaseSource)skin).AcquirePlaybackLease();
            skin.Dispose();
            if (playback)
            {
                Assert.That(resources.CanReuse, Is.True);
                Assert.That(task.IsCompleted, Is.False);
                lease!.Dispose();
                lease = null;
            }
            Assert.CatchAsync<OperationCanceledException>(async () => await task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.That(exited.Wait(TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(resources.CanReuse, Is.False);
        }
        finally
        {
            lease?.Dispose();
            Directory.Delete(directory, true);
        }
    }

    [Test]
    public void WrapperEvictionReleasesResourcesEvenBeforeASkinWasCreated()
    {
        var cache = new O2JamWorkingBeatmapCache(new WorkingBeatmapCache(null!, null!, null!, null!), null!);
        O2JamWorkingBeatmap? first = null;
        for (var i = 0; i < 7; i++)
        {
            var info = new BeatmapInfo(new O2LazerRuleset().RulesetInfo) { ID = Guid.NewGuid(), DifficultyName = "EX" };
            var wrapper = cache.Wrap(new FlatWorkingBeatmap(new Beatmap { BeatmapInfo = info }),
                Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".ojn"));
            first ??= wrapper;
        }
        Assert.That(first!.CanReuse, Is.False);
    }
}
