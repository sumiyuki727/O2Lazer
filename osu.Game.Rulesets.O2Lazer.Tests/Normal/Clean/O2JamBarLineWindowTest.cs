using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using NUnit.Framework;
using osu.Game.Beatmaps.ControlPoints;
using osu.Game.Rulesets.Mania.Beatmaps;
using osu.Game.Rulesets.Mania.Objects;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.O2Lazer.Integration.Beatmaps;
using osu.Game.Rulesets.O2Lazer.UI;
using osu.Game.Rulesets.Timing;
using osu.Game.Rulesets.UI;
using osu.Game.Rulesets.UI.Scrolling.Algorithms;

namespace osu.Game.Rulesets.O2Lazer.Tests.Normal.Clean;

[TestFixture]
public class O2JamBarLineWindowTest
{
    [TestCase(false)]
    [TestCase(true)]
    public void SeeksSpeedChangesAndPausesReuseNativeEntriesWithoutRetainingHistory(bool sequential)
    {
        using var playfield = new O2JamManiaPlayfield([new StageDefinition(7)]);
        var times = new IndexedTimes(2_000_001, index => index * 2000d);
        var window = new O2JamBarLineWindow(times, playfield.Add, playfield.RemoveBarLine, 32);
        MultiplierControlPoint[] points =
        [
            new(0), new(4000) { TimingPoint = new TimingControlPoint { BeatLength = 250 } },
        ];
        IScrollAlgorithm algorithm = sequential ? new SequentialScrollAlgorithm(points) : new ConstantScrollAlgorithm();
        double[] seeks = [0, 4000, 3_999_998_000, 1000, 2_000_000_000, 0];
        foreach (var time in seeks)
        {
            times.Reads = 0;
            window.Update(time, 4000, 800, algorithm);
            Assert.Multiple(() =>
            {
                Assert.That(window.Lines.Count, Is.InRange(1, 32));
                Assert.That(times.Reads, Is.LessThan(256), "A seek must not walk the skipped measures.");
                Assert.That(nativeEntryCount(playfield), Is.EqualTo(window.Lines.Count));
                Assert.That(playfield.Stages[0].HitObjectContainer.Entries.Count(), Is.EqualTo(window.Lines.Count));
                Assert.That(window.Lines.All(line => line.Major == ((int)(line.StartTime / 2000) % 4 == 0)), Is.True);
            });
            var paused = window.Lines.ToArray();
            window.Update(time, 4000, 800, algorithm);
            Assert.That(window.Lines, Is.EquivalentTo(paused));
            window.Update(time, 500, 800, algorithm);
            Assert.That(nativeEntryCount(playfield), Is.EqualTo(window.Lines.Count));
        }
        window.Clear();
        Assert.Multiple(() =>
        {
            Assert.That(window.Lines, Is.Empty);
            Assert.That(nativeEntryCount(playfield), Is.Zero);
            Assert.That(playfield.Stages[0].HitObjectContainer.Entries, Is.Empty);
        });
    }

    [TestCase(1)]
    [TestCase(8)]
    [TestCase(32)]
    public void DenseVisibleMeasuresCoalesceWithoutRejectingOrKeepingAllModels(int capacity)
    {
        var times = new IndexedTimes(2_000_001, index => index * 0.00001);
        var attached = new HashSet<BarLine>();
        var highWater = 0;
        var window = new O2JamBarLineWindow(times, line => { attached.Add(line); highWater = Math.Max(highWater, attached.Count); },
            line => Assert.That(attached.Remove(line), Is.True), capacity);
        window.Update(10, 1000, 800, new ConstantScrollAlgorithm());
        Assert.Multiple(() =>
        {
            Assert.That(window.Lines.Count, Is.InRange(1, capacity));
            Assert.That(highWater, Is.LessThanOrEqualTo(capacity));
            Assert.That(times.Reads, Is.LessThan(64 * (capacity + 2)));
            Assert.That(window.Lines.All(line => line.Major), Is.True);
        });
        window.Update(5000, 1000, 800, new ConstantScrollAlgorithm());
        Assert.That(window.Lines, Is.Empty);
        Assert.That(attached, Is.Empty);
    }

    [Test]
    public void PixelCoalescingKeepsIsolatedBoundariesAndCoincidentMajorPreference()
    {
        var times = new IndexedTimes(2_000_001, index => index < 2_000_000 ? 0 : 1000);
        var window = new O2JamBarLineWindow(times, _ => { }, _ => { }, 16);
        window.Update(0, 2000, 800, new ConstantScrollAlgorithm());
        double[] expected = [0, 1000];
        Assert.Multiple(() =>
        {
            Assert.That(window.Lines.Select(line => line.StartTime), Is.EquivalentTo(expected));
            Assert.That(window.Lines.All(line => line.Major), Is.True);
            Assert.That(times.Reads, Is.LessThan(1024));
        });
    }

    [Test]
    public void ViewportRemovalAndRepeatedLongSeeksKeepResidencyBounded()
    {
        var times = new IndexedTimes(2_000_001, index => index * 100d);
        var attached = new HashSet<BarLine>();
        var highWater = 0;
        var window = new O2JamBarLineWindow(times, line => { attached.Add(line); highWater = Math.Max(highWater, attached.Count); },
            line => Assert.That(attached.Remove(line), Is.True), 8);
        var algorithm = new ConstantScrollAlgorithm();
        for (var index = 0; index < 100; index++)
            window.Update(index % 2 == 0 ? 1000 : 199_999_000, index % 3 == 0 ? 10000 : 1000, 800, algorithm);
        Assert.That(highWater, Is.LessThanOrEqualTo(8));
        window.Update(0, 1000, 0, algorithm);
        Assert.That(attached, Is.Empty);
        window.Update(0, 1000, 800, algorithm);
        Assert.That(attached, Is.Not.Empty);
        window.Clear();
        Assert.That(attached, Is.Empty);
    }

    [Test]
    public void IndexedBoundarySearchHandlesInclusiveEdgesAndEqualTimes()
    {
        double[] times = [0, 1, 1, 1, 3];
        Assert.Multiple(() =>
        {
            Assert.That(O2JamMeasureMap.FindBoundary(times, 1), Is.EqualTo(1));
            Assert.That(O2JamMeasureMap.FindBoundary(times, 1, after: true), Is.EqualTo(4));
            Assert.That(O2JamMeasureMap.FindBoundary(times, -1), Is.Zero);
            Assert.That(O2JamMeasureMap.FindBoundary(times, 3, after: true), Is.EqualTo(5));
            Assert.That(O2JamMeasureMap.FindBoundary(times, 4), Is.EqualTo(5));
            var previous = times.ToList();
            double[] needles = [-1, 0, 1, 2, 3, 4];
            foreach (var needle in needles)
            {
                var index = previous.BinarySearch(needle);
                Assert.That(O2JamMeasureMap.FindMeasure(times, needle), Is.EqualTo(index < 0 ? Math.Max(0, ~index - 1) : index));
            }
        });
    }

    [Test]
    public void NativeSubtreeShutdownDropsReferencesWithoutOffThreadChildMutation()
    {
        var removals = 0;
        double[] times = [0, 2000, 4000];
        var window = new O2JamBarLineWindow(times, _ => { }, _ => removals++);
        window.Update(0, 4000, 800, new ConstantScrollAlgorithm());
        Assert.That(window.Lines, Is.Not.Empty);
        System.Threading.Tasks.Task.Run(() => window.Clear(detach: false)).GetAwaiter().GetResult();
        Assert.Multiple(() =>
        {
            Assert.That(window.Lines, Is.Empty);
            Assert.That(removals, Is.Zero, "Native disposal owns the removed playfield subtree.");
        });
    }

    private static int nativeEntryCount(O2JamManiaPlayfield playfield)
    {
        var manager = AccessTools.Field(typeof(Playfield), "entryManager").GetValue(playfield.Stages[0])!;
        return ((IEnumerable<HitObjectLifetimeEntry>)AccessTools.Property(manager.GetType(), "AllEntries").GetValue(manager)!).Count();
    }

    private sealed class IndexedTimes(int count, Func<int, double> at) : IReadOnlyList<double>
    {
        public int Reads;
        public int Count => count;
        public double this[int index] { get { Reads++; return at(index); } }
        public IEnumerator<double> GetEnumerator() => throw new InvalidOperationException("Streaming must use indexed queries.");
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
