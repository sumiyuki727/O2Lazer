using System.Collections.Generic;
using System.Linq;
using O2Jam.Core;
using O2Jam.Formats.Ojn;
using osu.Game.Audio;
using osu.Game.Beatmaps.ControlPoints;
using osu.Game.Rulesets.Mania.Objects;
using osu.Game.Rulesets.Mania.Beatmaps;
using osu.Game.Rulesets.Mania.UI;
using osu.Game.Rulesets.O2Lazer.Beatmaps;
using osu.Game.Rulesets.O2Lazer.Integration.Beatmaps;
using osu.Game.Rulesets.O2Lazer.Objects;

namespace osu.Game.Rulesets.O2Lazer.Integration.Formats.Ojn;

public sealed class OjnBeatmapFactory
{
    public ManiaBeatmap CreateDifficultyProjection(OjnDocument document, O2JamDifficulty difficulty)
    {
        var chart = document.Charts.Single(candidate => candidate.Difficulty == difficulty.ToFormat());
        var timingMap = new O2JamTimingMap(document.Metadata.InitialBpm, chart.BpmEvents.Select(change => change.ToGameplay()));
        var beatmap = new ManiaBeatmap(new StageDefinition(O2JamBeatmap.ColumnCount));
        beatmap.Difficulty.CircleSize = O2JamBeatmap.ColumnCount;
        beatmap.Difficulty.SliderMultiplier = 1;
        beatmap.Difficulty.OverallDifficulty = System.Math.Clamp((int)chart.Level, 0, 10);
        var previousStart = double.NegativeInfinity;
        var requiresSort = false;
        // Native difficulty consumes absolute object times, not gameplay samples, measure
        // lines or source positions. Build its input once without a gameplay intermediate.
        foreach (var note in chart.Notes.Where(note => note.IsPlayable))
        {
            var start = timingMap.TimeAt(note.Position);
            requiresSort |= start.CompareTo(previousStart) < 0;
            previousStart = start;
            beatmap.HitObjects.Add(note.Type == OjnNoteType.Hold && note.EndPosition is { } end
                ? new HoldNote { StartTime = start, Duration = timingMap.TimeAt(end) - start, Column = note.Channel - 2 }
                : new Note { StartTime = start, Column = note.Channel - 2 });
        }
        // Reader charts are already ordered and positive BPM preserves that order. Keep
        // stable sorting for documents supplied by other callers without copying normal input.
        if (requiresSort)
            beatmap.HitObjects = beatmap.HitObjects.OrderBy(hitObject => hitObject.StartTime).ToList();
        return beatmap;
    }

    public O2JamBeatmap Create(OjnDocument document, OjnDifficulty difficulty) => Create(document, difficulty.ToGameplay());

    public O2JamBeatmap Create(OjnDocument document, O2JamDifficulty difficulty)
    {
        var chart = document.Charts.Single(candidate => candidate.Difficulty == difficulty.ToFormat());
        var timingMap = new O2JamTimingMap(document.Metadata.InitialBpm, chart.BpmEvents.Select(change => change.ToGameplay()));
        var beatmap = new O2JamBeatmap(difficulty, timingMap)
        {
            Level = chart.Level,
        };

        beatmap.Difficulty.OverallDifficulty = System.Math.Clamp((int)chart.Level, 0, 10);
        addTimingPoints(beatmap, document.Metadata.InitialBpm, chart.BpmEvents.Select(change => change.ToGameplay()));
        var measures = new O2JamMeasureMap(timingMap, chart);
        beatmap.MeasureLineTimes = measures;
        beatmap.SourceMeasureTickLengths = measures.TickLengths;

        foreach (var note in chart.Notes)
        {
            if (!note.IsPlayable)
            {
                var kind = note.SampleKind == OjnSampleKind.Background
                    ? O2JamAudioEventKind.Background
                    : O2JamAudioEventKind.KeySound;
                beatmap.AutomaticAudioEvents.Add(new O2JamAudioEvent(timingMap.TimeAt(note.Position), note.SampleId, note.Volume, note.Pan, kind));
                continue;
            }

            var column = note.Channel - 2;
            ManiaHitObject hitObject;
            if (note.Type == OjnNoteType.Hold && note.EndPosition is { } endPosition)
            {
                IList<HitSampleInfo> headSamples = [new O2JamHitSampleInfo(note.SampleId, note.Volume, note.Pan)];
                var startTime = timingMap.TimeAt(note.Position);
                var endTime = timingMap.TimeAt(endPosition);

                hitObject = new O2JamHoldNote
                {
                    StartTime = startTime,
                    Duration = endTime - startTime,
                    Column = column,
                    HeadChartPosition = note.Position,
                    TailChartPosition = endPosition,
                    TimingMap = timingMap,
                    Samples = headSamples,
                    // Release records carry sample references, but O2Jam only sounds the hold head.
                    NodeSamples = [headSamples, []],
                };
            }
            else
            {
                hitObject = new O2JamNote
                {
                    StartTime = timingMap.TimeAt(note.Position),
                    Column = column,
                    ChartPosition = note.Position,
                    TimingMap = timingMap,
                    Samples = [new O2JamHitSampleInfo(note.SampleId, note.Volume, note.Pan)],
                };
            }

            beatmap.HitObjects.Add(hitObject);
            if (note.RawPosition is { } head)
            {
                var tail = note.RawEndPosition is { } end ? new O2JamSourcePosition(end.Measure, end.Tick) : (O2JamSourcePosition?)null;
                beatmap.SourcePositions.Add(hitObject, new O2JamObjectSourcePosition(new O2JamSourcePosition(head.Measure, head.Tick), tail));
            }
        }

        beatmap.HitObjects = beatmap.HitObjects.OrderBy(hitObject => hitObject.StartTime).ToList();
        beatmap.AutomaticAudioEvents.Sort((left, right) => left.Time.CompareTo(right.Time));
        return beatmap;
    }

    private static void addTimingPoints(O2JamBeatmap beatmap, float initialBpm, IEnumerable<O2JamBpmEvent> events)
    {
        beatmap.ControlPointInfo.Add(0, new TimingControlPoint { BeatLength = 60_000 / initialBpm });

        var timingMap = beatmap.TimingMap;
        foreach (var bpmEvent in events)
        {
            beatmap.ControlPointInfo.Add(timingMap.TimeAt(bpmEvent.Position), new TimingControlPoint
            {
                BeatLength = 60_000 / bpmEvent.Bpm,
            });
        }
    }

}
