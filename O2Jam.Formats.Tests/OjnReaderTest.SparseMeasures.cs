using System.IO;
using NUnit.Framework;
using O2Jam.Formats.Ojn;

namespace osu.Game.Rulesets.O2Lazer.Tests.Normal.Clean;

public partial class OjnReaderTest
{
    [TestCase(false, 0)]
    [TestCase(false, 2)]
    [TestCase(false, 3)]
    [TestCase(true, 0)]
    public void SparseMeasureIndicesRemainAFormatConcern(bool emptyBlock, byte noteType)
    {
        var bytes = OjnTestData.CreateSparseChart(1_999_999, emptyBlock, noteType);
        var reader = new OjnReader();
        var full = reader.Read(bytes).Charts[0];
        using var stream = new MemoryStream(bytes, writable: false);
        var selected = reader.ReadChart(stream, OjnDifficulty.EX).Charts[0];
        Assert.Multiple(() =>
        {
            Assert.That(bytes.Length, Is.EqualTo(emptyBlock ? 308 : 312));
            Assert.That(full.MeasureCount, Is.EqualTo(2_000_000));
            Assert.That(selected.MeasureCount, Is.EqualTo(full.MeasureCount));
            Assert.That(selected.Notes, Is.EqualTo(full.Notes));
            Assert.That(full.Notes.Count, Is.EqualTo(emptyBlock || noteType == 3 ? 0 : 1));
        });
    }

    [Test]
    public void OutOfFormatMeasureIndexIsStillRejected()
    {
        var bytes = OjnTestData.CreateSparseChart(2_000_000);
        Assert.That(Assert.Throws<InvalidDataException>(() => new OjnReader().Read(bytes))!.Message, Does.Contain("measure index"));
    }
}
