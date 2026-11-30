using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using O2Jam.Core;
using O2Jam.Formats.Ojn;

namespace osu.Game.Rulesets.O2Lazer.Integration.Beatmaps;

/// <summary>
/// Immutable indexed views over authored boundaries, without allocating an entry per empty measure.
/// </summary>
internal sealed class O2JamMeasureMap : IReadOnlyList<double>
{
    private readonly O2JamTimingMap timing;
    private readonly OjnMeasureFraction[] fractions;
    private readonly (int Measure, double Reduction)[] offsets;

    public int Count { get; }
    internal IReadOnlyList<int> TickLengths { get; }

    internal O2JamMeasureMap(O2JamTimingMap timing, OjnChart chart)
    {
        this.timing = timing;
        Count = checked((int)chart.MeasureCount + 1);
        fractions = chart.MeasureFractions.OrderBy(fraction => fraction.Measure).ToArray();
        offsets = OjnReader.CreateMeasureOffsets(fractions);
        TickLengths = new TickLengthView(this);
    }

    public double this[int index]
    {
        get
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
            return timing.TimeAt(OjnReader.NormalisedPosition(index, offsets));
        }
    }

    public IEnumerator<double> GetEnumerator()
    {
        for (var index = 0; index < Count; index++)
            yield return this[index];
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    // Scalar views have no native IReadOnlyList search helper. Keep lookups logarithmic even
    // when a seek skips millions of empty measures, including coincident boundary times.
    internal static int FindBoundary(IReadOnlyList<double> times, double time, bool after = false)
    {
        var lower = 0;
        var upper = times.Count;
        while (lower < upper)
        {
            var middle = lower + (upper - lower) / 2;
            var candidate = times[middle];
            if (candidate < time || after && candidate == time)
                lower = middle + 1;
            else
                upper = middle;
        }
        return lower;
    }

    internal static int FindMeasure(IReadOnlyList<double> times, double time)
    {
        var lower = 0;
        var upper = times.Count - 1;
        while (lower <= upper)
        {
            var middle = lower + (upper - lower) / 2;
            var comparison = times[middle].CompareTo(time);
            if (comparison == 0)
                return middle;
            if (comparison < 0)
                lower = middle + 1;
            else
                upper = middle - 1;
        }
        // Preserve List.BinarySearch's exact-match choice for generated Random objects too.
        return Math.Max(0, lower - 1);
    }

    private sealed class TickLengthView(O2JamMeasureMap map) : IReadOnlyList<int>
    {
        public int Count => map.Count - 1;
        public int this[int index]
        {
            get
            {
                ArgumentOutOfRangeException.ThrowIfNegative(index);
                ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
                var lower = 0;
                var upper = map.fractions.Length - 1;
                while (lower <= upper)
                {
                    var middle = lower + (upper - lower) / 2;
                    var fraction = map.fractions[middle];
                    if (fraction.Measure == index + 1)
                        return (int)Math.Clamp(Math.Floor(fraction.Fraction * 192 + 0.5), 0, ushort.MaxValue);
                    if (fraction.Measure < index + 1)
                        lower = middle + 1;
                    else
                        upper = middle - 1;
                }
                return 192;
            }
        }

        public IEnumerator<int> GetEnumerator()
        {
            for (var index = 0; index < Count; index++)
                yield return this[index];
        }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
