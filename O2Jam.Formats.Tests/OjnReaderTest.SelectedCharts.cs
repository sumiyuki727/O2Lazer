using System;
using System.Buffers.Binary;
using System.Linq;
using NUnit.Framework;
using O2Jam.Formats.Ojn;

namespace osu.Game.Rulesets.O2Lazer.Tests.Normal.Clean;

public partial class OjnReaderTest
{
    [TestCase(false)]
    [TestCase(true)]
    public void SelectedChartsShareDecodeWithoutMaterialisingImages(bool encrypted)
    {
        var charts = createBudgetCharts();
        byte[] bytes = [.. charts, 11, 12, 13, 21, 22];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(268), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(100), 2);
        if (encrypted)
            bytes = encrypt(bytes);
        var unchanged = (byte[])bytes.Clone();
        var reader = new OjnReader();
        var full = reader.Read(bytes);
        var selected = reader.ReadCharts(bytes, [OjnDifficulty.HX, OjnDifficulty.EX, OjnDifficulty.NX]);

        Assert.Multiple(() =>
        {
            Assert.That(full.Metadata.Cover, Is.EqualTo(new byte[] { 11, 12, 13 }));
            Assert.That(full.Metadata.Thumbnail, Is.EqualTo(new byte[] { 21, 22 }));
            Assert.That(selected.Metadata.Cover, Is.Empty);
            Assert.That(selected.Metadata.Thumbnail, Is.Empty);
            Assert.That(selected.Metadata.Title, Is.EqualTo(full.Metadata.Title));
            Assert.That(selected.Metadata.InitialBpm, Is.EqualTo(full.Metadata.InitialBpm));
            Assert.That(selected.Charts.Select(chart => chart.Difficulty), Is.EqualTo(new[] { OjnDifficulty.HX, OjnDifficulty.EX, OjnDifficulty.NX }));
            Assert.That(bytes, Is.EqualTo(unchanged));
        });
        foreach (var chart in selected.Charts)
        {
            var expected = full.Charts[(int)chart.Difficulty];
            Assert.Multiple(() =>
            {
                Assert.That(chart.Level, Is.EqualTo(expected.Level));
                Assert.That(chart.Notes, Is.EqualTo(expected.Notes));
                Assert.That(chart.BpmEvents, Is.EqualTo(expected.BpmEvents));
                Assert.That(chart.MeasureFractions, Is.EqualTo(expected.MeasureFractions));
                Assert.That(chart.MeasureCount, Is.EqualTo(expected.MeasureCount));
            });
        }
    }

    [Test, Combinatorial]
    public void SelectedChartsKeepSourceAndSharedEventBudgets([Values(false, true)] bool encrypted, [Values(1, 2, 3)] int count)
    {
        var bytes = createBudgetCharts();
        if (encrypted)
            bytes = encrypt(bytes);
        var difficulties = Enum.GetValues<OjnDifficulty>().Take(count).ToArray();
        var exact = new OjnReader(OjnMetadataEncoding.Automatic, null, new OjnReadLimits(bytes.Length, 4 * count));
        Assert.That(exact.ReadCharts(bytes, difficulties).Charts, Has.Count.EqualTo(count));

        var eventLimited = new OjnReader(OjnMetadataEncoding.Automatic, null, new OjnReadLimits(bytes.Length, 4 * count - 1));
        Assert.That(Assert.Throws<System.IO.InvalidDataException>(() => eventLimited.ReadCharts(bytes, difficulties))!.Message,
            Does.Contain("materialised event budget"));
        var byteLimited = new OjnReader(OjnMetadataEncoding.Automatic, null, new OjnReadLimits(bytes.Length - 1, 4 * count));
        Assert.That(Assert.Throws<System.IO.InvalidDataException>(() => byteLimited.ReadCharts(bytes, difficulties))!.Message,
            Does.Contain("source byte budget"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void SelectedChartsDoNotDecodeAnUnrequestedChart(bool encrypted)
    {
        var bytes = createBudgetCharts();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(68), uint.MaxValue);
        if (encrypted)
            bytes = encrypt(bytes);
        var reader = new OjnReader();
        Assert.That(reader.ReadCharts(bytes, [OjnDifficulty.EX, OjnDifficulty.HX]).Charts, Has.Count.EqualTo(2));
        Assert.Throws<System.IO.InvalidDataException>(() => reader.ReadCharts(bytes, [OjnDifficulty.NX]));
    }

    [Test]
    public void SelectedChartsRejectAmbiguousOrInvalidSelections()
    {
        var reader = new OjnReader();
        var bytes = createBudgetCharts();
        Assert.Throws<ArgumentException>(() => reader.ReadCharts(bytes, []));
        Assert.Throws<ArgumentException>(() => reader.ReadCharts(bytes, [OjnDifficulty.EX, OjnDifficulty.EX]));
        Assert.Throws<ArgumentException>(() => reader.ReadCharts(bytes, [(OjnDifficulty)(-1)]));
        Assert.Throws<ArgumentException>(() => reader.ReadCharts(bytes, [(OjnDifficulty)3]));
        Assert.Throws<ArgumentNullException>(() => reader.ReadCharts(bytes, null!));
        Assert.Throws<ArgumentNullException>(() => reader.ReadCharts(null!, [OjnDifficulty.EX]));
    }
}
