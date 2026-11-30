using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using NUnit.Framework;
using O2Jam.Core;
using O2Jam.Formats.Ojn;
using osu.Game.Beatmaps;
using osu.Game.Rulesets.Mania.Objects;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.O2Lazer.Beatmaps;
using osu.Game.Rulesets.O2Lazer.Import;
using osu.Game.Rulesets.O2Lazer.Integration.Beatmaps;
using osu.Game.Rulesets.O2Lazer.Integration.Beatmaps.Transforms;
using osu.Game.Rulesets.O2Lazer.Integration.Formats.Ojn;
using osu.Game.Rulesets.O2Lazer.Mods;
using osu.Game.Rulesets.O2Lazer.UI;

namespace osu.Game.Rulesets.O2Lazer.Tests.Normal.Clean;

[TestFixture]
public class OjnMeasureStreamingTest
{
    [TestCase(false, 0)]
    [TestCase(false, 3)]
    [TestCase(true, 0)]
    public void TinySparseSourceKeepsItsFullRangeWithoutEagerBarLines(bool emptyBlock, byte noteType)
    {
        var document = new OjnReader().Read(OjnTestData.CreateSparseChart(1_999_999, emptyBlock, noteType));
        var factory = new OjnBeatmapFactory();
        var beatmap = factory.Create(document, OjnDifficulty.EX);
        using var drawable = new O2JamDrawableRuleset(new O2LazerRuleset(), beatmap);
        Assert.Multiple(() =>
        {
            Assert.That(beatmap.MeasureLineTimes.Count, Is.EqualTo(2_000_001));
            Assert.That(beatmap.MeasureLineTimes[0], Is.Zero);
            Assert.That(beatmap.MeasureLineTimes[^1], Is.EqualTo(4_000_000_000d));
            Assert.That(beatmap.SourceMeasureTickLengths.Count, Is.EqualTo(2_000_000));
            Assert.That(beatmap.SourceMeasureTickLengths[^1], Is.EqualTo(192));
            Assert.That(drawable.BarLines, Is.Empty);
            Assert.That(factory.CreateDifficultyProjection(document, O2JamDifficulty.EX).HitObjects.Count,
                Is.EqualTo(emptyBlock || noteType == 3 ? 0 : 1));
        });
    }

    [TestCase(false, 0)]
    [TestCase(false, 3)]
    [TestCase(true, 0)]
    public void ImportAndSelectedDecodeAcceptSparseDifficultySlots(bool emptyBlock, byte noteType)
    {
        var original = OjnTestData.CreateChart();
        var sparse = OjnTestData.CreateSparseChart(1_999_999, emptyBlock, noteType);
        byte[] bytes = [.. original, .. sparse.AsSpan(300).ToArray()];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(68), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(288), (uint)original.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(292), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(296), (uint)bytes.Length);
        using var stream = new MemoryStream(bytes, writable: false);
        var selected = new OjnReader().ReadChart(stream, OjnDifficulty.NX);
        Assert.That(new OjnBeatmapFactory().Create(selected, OjnDifficulty.NX).MeasureLineTimes.Count, Is.EqualTo(2_000_001));
        var path = Path.Combine(Path.GetTempPath(), $"o2lazer-streaming-{Guid.NewGuid():N}.ojn");
        try
        {
            File.WriteAllBytes(path, bytes);
            var plan = new O2JamImportPlanner().Create(path);
            O2JamDifficulty[] expected = !emptyBlock && noteType == 0 ? [O2JamDifficulty.EX, O2JamDifficulty.NX] : [O2JamDifficulty.EX];
            Assert.That(plan.Charts.Select(chart => chart.Difficulty), Is.EqualTo(expected));
        }
        finally { File.Delete(path); }
    }

    [TestCase(0u, 120f)]
    [TestCase(63u, 120f)]
    [TestCase(63u, 1f)]
    public void IndexedBoundariesPreserveSparseTailAndLowBpmDuration(uint finalMeasure, float bpm)
    {
        var bytes = OjnTestData.CreateSparseChart(finalMeasure);
        BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(16), bpm);
        var beatmap = new OjnBeatmapFactory().Create(new OjnReader().Read(bytes), OjnDifficulty.EX);
        var duration = 240_000d / bpm;
        Assert.Multiple(() =>
        {
            Assert.That(beatmap.MeasureLineTimes.Count, Is.EqualTo(finalMeasure + 2));
            Assert.That(beatmap.HitObjects.Single().StartTime, Is.EqualTo(finalMeasure * duration));
            Assert.That(beatmap.MeasureLineTimes[^1], Is.EqualTo((finalMeasure + 1) * duration));
        });
    }

    [Test]
    public void ConversionSharesImmutableMeasureViewsInsteadOfExpandingThem()
    {
        var source = new OjnBeatmapFactory().Create(new OjnReader().Read(OjnTestData.CreateSparseChart(1_999_999)), OjnDifficulty.EX);
        var converted = (O2JamBeatmap)new O2JamBeatmapConverter(source, new O2LazerRuleset()).Convert();
        Assert.Multiple(() =>
        {
            Assert.That(converted.MeasureLineTimes, Is.SameAs(source.MeasureLineTimes));
            Assert.That(converted.SourceMeasureTickLengths, Is.SameAs(source.SourceMeasureTickLengths));
            Assert.That(converted.SourcePositions.Keys.Intersect(source.SourcePositions.Keys), Is.Empty);
            Assert.That(converted.MeasureLineTimes[^1], Is.EqualTo(4_000_000_000d));
        });
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = converted.MeasureLineTimes[-1]);
        Assert.Throws<ArgumentOutOfRangeException>(() => _ = converted.SourceMeasureTickLengths[2_000_000]);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void SparseFractionalHoldKeepsRandomAndManiaScoreSourceMeasures(bool maniaScore)
    {
        var bytes = OjnTestData.CreateChart();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(348), 8);
        var source = new OjnBeatmapFactory().Create(new OjnReader().Read(bytes), OjnDifficulty.EX);
        var ruleset = new O2LazerRuleset();
        source.BeatmapInfo.Ruleset = ruleset.RulesetInfo;
        Mod[] mods = [new O2JamModRandom { Algorithm = { Value = O2JamRandomAlgorithm.Panic }, Seed = { Value = 1 } }];
        if (maniaScore)
            mods = [new O2JamModManiaScore(), .. mods];
        var playable = (O2JamBeatmap)new FlatWorkingBeatmap(source).GetPlayableBeatmap(ruleset.RulesetInfo, mods, default);
        var hold = (HoldNote)playable.HitObjects.Single();
        var position = playable.SourcePositions[hold];
        int[] lengths = [96, 192, 192, 192, 192, 192, 192, 192, 192];
        var expectedColumn = O2JamColumnRandomizer.Panic([new(0, new(0, 0), new(8, 0))], lengths, 1).Single();
        Assert.Multiple(() =>
        {
            Assert.That(hold.EndTime, Is.EqualTo(8000));
            Assert.That(hold.Column, Is.EqualTo(expectedColumn));
            Assert.That(position.Head, Is.EqualTo(new O2JamSourcePosition(0, 0)));
            Assert.That(position.Tail, Is.EqualTo(new O2JamSourcePosition(8, 0)));
            Assert.That(playable.SourceMeasureTickLengths, Is.EqualTo(lengths));
            Assert.That(playable.MeasureLineTimes, Is.SameAs(source.MeasureLineTimes));
            Assert.That(playable.MeasureLineTimes[^1], Is.EqualTo(9000));
        });
    }
}
