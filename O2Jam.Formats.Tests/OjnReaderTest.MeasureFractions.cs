using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using O2Jam.Formats.Ojn;

namespace osu.Game.Rulesets.O2Lazer.Tests.Normal.Clean;

public partial class OjnReaderTest
{
    [Test, Combinatorial]
    public void MultipleFractionsPreserveEventAndHoldBoundaries([Values(false, true)] bool reverseBlocks,
                                                              [Values(false, true)] bool encrypted,
                                                              [Values("Array", "Stream", "SelectedSeek", "SelectedNonSeek")] string entry)
    {
        var bytes = createMeasureFractionChart(reverseBlocks);
        if (encrypted)
            bytes = encrypt(bytes);
        using var stream = new BudgetCountingStream(bytes, entry != "SelectedNonSeek");
        var reader = new OjnReader();
        var chart = (entry switch
        {
            "Array" => reader.Read(bytes),
            "Stream" => reader.Read(stream),
            _ => reader.ReadChart(stream, OjnDifficulty.EX),
        }).Charts[0];
        var hold = chart.Notes.Single(note => note.Type == OjnNoteType.Hold);
        OjnMeasureFraction[] expectedFractions = [new(1, 0.5), new(3, 1.5), new(5, 0.75)];
        OjnBpmEvent[] expectedBpm =
        [
            new(0, 120), new(0.5, 180), new(1, 200), new(3, 240), new(3.5, 300), new(4.75, 90), new(5.75, 120),
        ];
        (int, double)[] expectedNotes =
        [
            (0, 0), (1, 0.25), (2, 0.5), (3, 0.75), (4, 0.5), (5, 1),
            (6, 1.5), (7, 1.75), (8, 2), (9, 2.25), (11, 3.5), (12, 4), (13, 4.75), (14, 5.25), (15, 5.75),
        ];
        int[] expectedTies = reverseBlocks ? [4, 2] : [2, 4];

        Assert.Multiple(() =>
        {
            Assert.That(chart.MeasureFractions, Is.EqualTo(expectedFractions));
            Assert.That(chart.MeasureCount, Is.EqualTo(7));
            Assert.That(chart.BpmEvents, Is.EqualTo(expectedBpm));
            Assert.That(chart.Notes.Select(note => (note.SampleId, note.Position)), Is.EquivalentTo(expectedNotes));
            Assert.That(chart.Notes.Select(note => note.Position), Is.Ordered);
            Assert.That(chart.Notes.Where(note => note.Position == 0.5).Select(note => note.SampleId), Is.EqualTo(expectedTies));
            Assert.That(hold.Position, Is.EqualTo(1));
            Assert.That(hold.EndPosition, Is.EqualTo(3));
            Assert.That(hold.RawPosition, Is.EqualTo(new OjnRawPosition(1, 96)));
            Assert.That(hold.RawEndPosition, Is.EqualTo(new OjnRawPosition(3, 0)));
            Assert.That(hold.TailSampleId, Is.EqualTo(10));
            Assert.That(chart.Notes.All(note => note.Volume == 50 && note.Pan == 0 && note.SampleKind == OjnSampleKind.KeySound), Is.True);
        });
    }

    [Test]
    public void LastFractionBlockForSameMeasureWins()
    {
        var bytes = createMeasureFractionChart(false);
        var extraBlock = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(extraBlock, 0);
        BinaryPrimitives.WriteUInt16LittleEndian(extraBlock.AsSpan(6), 1);
        BinaryPrimitives.WriteSingleLittleEndian(extraBlock.AsSpan(8), 0.75f);
        var blockCount = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(64));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(64), blockCount + 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(296), (uint)(bytes.Length + extraBlock.Length));

        var chart = new OjnReader().Read([.. bytes, .. extraBlock]).Charts[0];
        Assert.Multiple(() =>
        {
            Assert.That(chart.MeasureFractions[0], Is.EqualTo(new OjnMeasureFraction(1, 0.75)));
            Assert.That(chart.BpmEvents.Single(evt => evt.Bpm == 180).Position, Is.EqualTo(0.75));
            Assert.That(chart.Notes.Single(note => note.Type == OjnNoteType.Hold).EndPosition, Is.EqualTo(3.25));
        });
    }

    [Test]
    public void FractionOffsetsIncludeExactBoundaryAndSkipUnchangedMeasures()
    {
        var offsets = OjnReader.CreateMeasureOffsets([new(1, 0.5), new(3, 1.5), new(1_999_999, 0.75)]);
        Assert.Multiple(() =>
        {
            Assert.That(OjnReader.NormalisedPosition(Math.BitDecrement(1), offsets), Is.EqualTo(Math.BitDecrement(1)));
            Assert.That(OjnReader.NormalisedPosition(1, offsets), Is.EqualTo(0.5));
            Assert.That(OjnReader.NormalisedPosition(Math.BitIncrement(1), offsets), Is.EqualTo(Math.BitIncrement(1) - 0.5));
            Assert.That(OjnReader.NormalisedPosition(2.75, offsets), Is.EqualTo(2.25));
            Assert.That(OjnReader.NormalisedPosition(3, offsets), Is.EqualTo(3));
            Assert.That(OjnReader.NormalisedPosition(1_999_998.5, offsets), Is.EqualTo(1_999_998.5));
            Assert.That(OjnReader.NormalisedPosition(1_999_999, offsets), Is.EqualTo(1_999_998.75));
            Assert.That(offsets, Has.Length.EqualTo(3), "Sparse changes must not allocate one entry per measure.");
        });
    }

    [TestCase(0, 256)]
    [TestCase(1, 256)]
    [TestCase(31, 256)]
    [TestCase(1024, 256)]
    [TestCase(31, 512)]
    [TestCase(1024, 512)]
    public void FractionNormalisationUsesLinearBuildAndLogarithmicQueries(int fractionCount, int eventCount)
    {
        var fractions = new CountingFractionList<OjnMeasureFraction>(Enumerable.Range(1, fractionCount)
            .Select(index => new OjnMeasureFraction(index * 2, 0.5)).ToArray());
        var offsets = new CountingFractionList<(int Measure, double Reduction)>(OjnReader.CreateMeasureOffsets(fractions));
        Assert.That(fractions.Reads, Is.EqualTo(fractionCount));

        for (var index = 0; index < eventCount; index++)
        {
            var position = (index % 4) switch
            {
                0 => 0.75,
                1 => fractionCount + 0.5,
                2 => fractionCount * 2 + 0.25,
                _ => fractionCount * 2 + 20.5,
            };
            var precedingChanges = Math.Min(fractionCount, (int)Math.Floor(position / 2));
            Assert.That(OjnReader.NormalisedPosition(position, offsets), Is.EqualTo(position - precedingChanges * 0.5));
        }

        var readsPerEvent = (int)Math.Ceiling(Math.Log2(fractionCount + 1)) + (fractionCount == 0 ? 0 : 1);
        Assert.That(offsets.Reads, Is.LessThanOrEqualTo(eventCount * readsPerEvent));
        TestContext.Progress.WriteLine($"Fractions: {fractionCount}; events: {eventCount}; build reads: {fractions.Reads}; query reads: {offsets.Reads}; bound: {eventCount * readsPerEvent}.");
    }

    [Test]
    public void NonBinaryFractionsMatchPreviousPositionSemanticsWithinRoundingPrecision()
    {
        var fractions = Enumerable.Range(1, 31).Select(index => new OjnMeasureFraction(index * 3, (index % 4) switch
        {
            0 => 0.1f,
            1 => 0.3f,
            2 => 1.2f,
            _ => 1.7f,
        })).ToArray();
        var offsets = OjnReader.CreateMeasureOffsets(fractions);
        for (var index = 0; index < 256; index++)
        {
            var raw = index / 2.5;
            var expected = raw;
            foreach (var fraction in fractions.Where(fraction => fraction.Measure <= Math.Floor(raw)))
                expected -= 1 - fraction.Fraction;
            Assert.That(OjnReader.NormalisedPosition(raw, offsets), Is.EqualTo(expected).Within(1e-12));
        }
    }

    private static byte[] createMeasureFractionChart(bool reverseBlocks)
    {
        var blocks = new List<byte[]>();
        addFloatBlock(0, 0, 0.25f, 0.5f);
        addFloatBlock(2, 0, 1.5f);
        addFloatBlock(4, 0, 0.125f, 0.75f);
        addFloatBlock(0, 1, 120);
        addFloatBlock(1, 1, 180, 200);
        addFloatBlock(3, 1, 240, 300);
        addFloatBlock(5, 1, 90);
        addFloatBlock(6, 1, 120);
        addNoteBlock(0, 2, (1, 0), (2, 0), (3, 0), (4, 0));
        addNoteBlock(1, 3, (5, 0), (6, 2));
        addNoteBlock(2, 2, (7, 0), (8, 0), (9, 0), (10, 0));
        addNoteBlock(3, 3, (11, 3), (12, 0));
        addNoteBlock(4, 2, (13, 0));
        addNoteBlock(5, 2, (14, 0), (15, 0));
        addNoteBlock(6, 2, (16, 0));
        if (reverseBlocks)
            blocks.Reverse();
        var header = OjnTestData.CreateChart()[..300];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(64), (uint)blocks.Count);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(288), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(292), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(296), (uint)(300 + blocks.Sum(block => block.Length)));
        return [.. header, .. blocks.SelectMany(block => block)];

        void addFloatBlock(uint measure, ushort channel, params float[] values)
        {
            var bytes = createBlock(measure, channel, values.Length);
            for (var index = 0; index < values.Length; index++)
                BinaryPrimitives.WriteSingleLittleEndian(bytes.AsSpan(8 + index * 4), values[index]);
            blocks.Add(bytes);
        }

        void addNoteBlock(uint measure, ushort channel, params (ushort Id, byte Type)[] values)
        {
            var bytes = createBlock(measure, channel, values.Length);
            for (var index = 0; index < values.Length; index++)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(8 + index * 4), values[index].Id);
                bytes[8 + index * 4 + 2] = 0x88;
                bytes[8 + index * 4 + 3] = values[index].Type;
            }
            blocks.Add(bytes);
        }
    }

    private static byte[] createBlock(uint measure, ushort channel, int count)
    {
        var bytes = new byte[8 + count * 4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, measure);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4), channel);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(6), checked((ushort)count));
        return bytes;
    }

    private sealed class CountingFractionList<T>(IReadOnlyList<T> values) : IReadOnlyList<T>
    {
        public int Reads { get; private set; }
        public int Count => values.Count;
        public T this[int index]
        {
            get
            {
                Reads++;
                return values[index];
            }
        }
        public IEnumerator<T> GetEnumerator()
        {
            for (var index = 0; index < Count; index++)
                yield return this[index];
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
