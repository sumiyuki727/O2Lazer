using System;
using System.Collections.Generic;
using System.Linq;
using osu.Game.Rulesets.Mania.Objects;
using osu.Game.Rulesets.O2Lazer.Integration.Beatmaps;
using osu.Game.Rulesets.UI.Scrolling.Algorithms;

namespace osu.Game.Rulesets.O2Lazer.UI;

/// <summary>
/// Supplies OJN boundary models to native Mania pooling only while they can be displayed.
/// </summary>
internal sealed class O2JamBarLineWindow(IReadOnlyList<double> times, Action<BarLine> add, Action<BarLine> remove,
                                      int maximumResident = O2JamBarLineWindow.MaximumResident)
{
    internal const int MaximumResident = 2048;
    private const float display_margin = 100;
    private readonly Dictionary<int, BarLine> resident = [];
    private readonly HashSet<int> desired = [];
    private IScrollAlgorithm? previousAlgorithm;
    private double previousTimeRange;

    internal IReadOnlyCollection<BarLine> Lines => resident.Values;

    internal void Update(double time, double timeRange, float scrollLength, IScrollAlgorithm algorithm)
    {
        if (scrollLength <= 0 || !float.IsFinite(scrollLength) || timeRange <= 0 || !double.IsFinite(time) || !double.IsFinite(timeRange))
        {
            Clear();
            return;
        }

        // SequentialScrollAlgorithm caches mappings for a time range. Refresh the native cache
        // before querying a changed speed, ahead of the scrolling container's own layout update.
        if (previousAlgorithm != algorithm || previousTimeRange != timeRange)
        {
            algorithm.Reset();
            previousAlgorithm = algorithm;
            previousTimeRange = timeRange;
        }

        // Use the same native coordinate mapping and conservative 100px margin as the scrolling
        // container. Include Mania's 150ms bar-line fade rather than replacing its lifetime rules.
        var startPosition = Math.Min(-display_margin, algorithm.PositionAt(time - 150, time, timeRange, scrollLength));
        if (!float.IsFinite(startPosition))
            startPosition = -display_margin;
        var endPosition = scrollLength + display_margin;
        var start = algorithm.TimeAt(startPosition, time, timeRange, scrollLength);
        var end = algorithm.TimeAt(endPosition, time, timeRange, scrollLength);
        var first = O2JamMeasureMap.FindBoundary(times, start);
        var after = O2JamMeasureMap.FindBoundary(times, end, after: true);
        desired.Clear();

        if (after - first <= maximumResident)
        {
            for (var index = first; index < after; index++)
                desired.Add(index);
        }
        else
        {
            // An extreme number of tiny measures can occupy the same pixels. Keep a major
            // boundary where available in each pixel band; never reject or truncate the chart.
            var bands = (int)Math.Min(maximumResident, Math.Ceiling((double)endPosition - startPosition));
            var previous = first;
            for (var band = 1; band <= bands; band++)
            {
                var boundary = band == bands ? after : O2JamMeasureMap.FindBoundary(times,
                    algorithm.TimeAt(startPosition + (endPosition - startPosition) * band / bands, time, timeRange, scrollLength));
                if (boundary > previous)
                {
                    var major = previous + (4 - previous % 4) % 4;
                    desired.Add(major < boundary ? major : previous);
                }
                previous = boundary;
            }
        }

        // Remove first so even a far seek never temporarily retains two complete windows.
        foreach (var index in resident.Keys.Where(index => !desired.Contains(index)).ToArray())
        {
            remove(resident[index]);
            resident.Remove(index);
        }
        foreach (var index in desired)
        {
            if (resident.ContainsKey(index))
                continue;
            var line = new BarLine { StartTime = times[index], Major = index % 4 == 0 };
            add(line);
            resident.Add(index, line);
        }
    }

    internal void Clear(bool detach = true)
    {
        if (detach)
            foreach (var line in resident.Values)
                remove(line);
        resident.Clear();
        desired.Clear();
    }
}
