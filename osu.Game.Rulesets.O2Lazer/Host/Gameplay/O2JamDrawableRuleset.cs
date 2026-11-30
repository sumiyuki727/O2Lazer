using System.Collections.Generic;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Extensions.IEnumerableExtensions;
using osu.Framework.Extensions.ObjectExtensions;
using osu.Framework.Input;
using osu.Framework.Threading;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.ControlPoints;
using osu.Game.Configuration;
using osu.Game.Input.Handlers;
using osu.Game.Replays;
using osu.Game.Rulesets.Mania;
using osu.Game.Rulesets.Mania.Beatmaps;
using osu.Game.Rulesets.Mania.Configuration;
using osu.Game.Rulesets.Mania.Objects;
using osu.Game.Rulesets.Mania.Replays;
using osu.Game.Rulesets.Mania.Skinning;
using osu.Game.Rulesets.Mania.UI;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.O2Lazer.Beatmaps;
using osu.Game.Rulesets.O2Lazer.Audio;
using osu.Game.Rulesets.O2Lazer.Configuration;
using osu.Game.Rulesets.O2Lazer.Replays;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.Objects.Drawables;
using osu.Game.Rulesets.UI;
using osu.Game.Rulesets.UI.Scrolling;
using osu.Game.Scoring;
using osu.Game.Screens.Play;
using osu.Game.Skinning;

namespace osu.Game.Rulesets.O2Lazer.UI;

public partial class O2JamDrawableRuleset : DrawableScrollingRuleset<ManiaHitObject>
{
    public const double MaximumTimeRange = 11485;

    private static readonly double[] o2jam_speed_multipliers = [0.5, 1, 1.5, 2, 2.5, 3, 3.5, 4, 4.5, 5, 6, 8];

    public new ManiaPlayfield Playfield => (ManiaPlayfield)base.Playfield;

    public new O2JamBeatmap Beatmap => (O2JamBeatmap)base.Beatmap;

    protected new O2JamRulesetConfigManager Config => (O2JamRulesetConfigManager)base.Config;

    public IEnumerable<BarLine> BarLines => barLineWindow?.Lines ?? fallbackBarLines;

    private readonly O2JamBarLineWindow? barLineWindow;
    private readonly IEnumerable<BarLine> fallbackBarLines = [];

    protected override bool RelativeScaleBeatLengths => true;

    private readonly Bindable<ManiaScrollingDirection> configDirection = new();
    private readonly BindableDouble configScrollSpeed = new();
    private readonly BindableDouble speedAdjustment = new(1);

    [Cached]
    private readonly O2JamHitSoundRateAdjustments hitSoundRateAdjustments = new();

    [Resolved(CanBeNull = true)]
    private GameplayClockContainer? gameplayClock { get; set; }

    private ISkinSource currentSkin = null!;
    private O2JamBeatmapSkin? gameplaySampleSkin;
    private O2JamPreviewTrack? gameplayTrack;
    private ScheduledDelegate? pendingSkinChange;
    private float hitPosition;

    public double TargetTimeRange { get; private set; }

    public O2JamDrawableRuleset(Ruleset ruleset, IBeatmap beatmap, IReadOnlyList<Mod>? mods = null)
        : base(ruleset, beatmap, mods)
    {
        if (Beatmap.MeasureLineTimes.Count > 0)
            barLineWindow = new O2JamBarLineWindow(Beatmap.MeasureLineTimes, line => Playfield.Add(line),
                line => ((O2JamManiaPlayfield)Playfield).RemoveBarLine(line));
        else
            fallbackBarLines = new BarLineGenerator<BarLine>(Beatmap).BarLines;
        TimeRange.MinValue = 1;
        TimeRange.MaxValue = MaximumTimeRange;

        // The native helper owns one audio target, which must remain the gameplay clock for live
        // BGM pitch changes. Visual compensation only needs the selected rate's scalar value.
        foreach (var mod in Mods)
        {
            var speedChange = mod switch
            {
                ModRateAdjust rateAdjust => rateAdjust.SpeedChange,
                ModTimeRamp timeRamp => timeRamp.SpeedChange,
                ModAdaptiveSpeed adaptiveSpeed => adaptiveSpeed.SpeedChange,
                _ => null,
            };

            if (speedChange == null)
                continue;

            speedAdjustment.BindTo(speedChange);
            break;
        }

        hitSoundRateAdjustments.Configure(Mods);
        hitSoundRateAdjustments.BindPlaybackDisabled(IsPaused);
        // Column empty-hit sounds and MS drawables also need the same musical-voice lifecycle.
        hitSoundRateAdjustments.RegisterSoundContainer(this);
    }

    [BackgroundDependencyLoader]
    private void load(ISkinSource source)
    {
        currentSkin = source;
        gameplaySampleSkin = source.AllSources.OfType<O2JamBeatmapSkin>().FirstOrDefault();
        gameplayTrack = O2JamPreviewCoordinator.EnterGameplay();
        if (gameplaySampleSkin != null)
        {
            // Track transfer can retain a previous difficulty's skin. Native judgement lookup
            // must instead be gated on the skin used by this gameplay's ruleset provider.
            gameplaySampleSkin.AllowJudgementKeySounds = true;
        }
        hitSoundRateAdjustments.BindSeek(gameplayClock);
        bindReplayAudio();

        currentSkin.SourceChanged += onSkinChange;
        updateSkinPosition();

        foreach (var point in ControlPoints)
        {
            point.Velocity = 1;
            point.BaseBeatLength *= Beatmap.Difficulty.SliderMultiplier;
            point.EffectPoint = new EffectControlPoint();
        }

        fallbackBarLines.ForEach(Playfield.Add);

        Config.BindWith(O2JamRulesetSetting.ScrollDirection, configDirection);
        configDirection.BindValueChanged(direction => Direction.Value = (ScrollingDirection)direction.NewValue, true);

        Config.BindWith(O2JamRulesetSetting.ScrollSpeed, configScrollSpeed);
        configScrollSpeed.BindValueChanged(speed =>
        {
            if (AllowScrollSpeedAdjustment)
                TargetTimeRange = ComputeScrollTime(speed.NewValue);
        });

        TimeRange.Value = TargetTimeRange = ComputeScrollTime(configScrollSpeed.Value);
    }

    public static double ComputeScrollTime(double scrollSpeed) => MaximumTimeRange / scrollSpeed;

    public static double GetO2JamSpeedMultiplier(double scrollSpeed)
    {
        var multiplier = scrollSpeed / O2JamRulesetConfigManager.DefaultScrollSpeed;
        return o2jam_speed_multipliers.MinBy(candidate => System.Math.Abs(candidate - multiplier));
    }

    protected override void AdjustScrollSpeed(int amount) => configScrollSpeed.Value += amount;

    protected override void Update()
    {
        base.Update();

        const float distance_to_default_hit_position = 768 - LegacyManiaSkinConfiguration.DEFAULT_HIT_POSITION;
        var scale = (768 - hitPosition) / distance_to_default_hit_position;
        TimeRange.Value = TargetTimeRange
                          * speedAdjustment.Value
                          * scale;

        if (barLineWindow != null && IsLoaded)
        {
            var height = Playfield.Stages.Count > 0 ? Playfield.Stages[0].HitObjectContainer.DrawHeight : 0;
            barLineWindow.Update(Time.Current, TimeRange.Value, height, ScrollingInfo.Algorithm.Value);
        }
    }

    public override PlayfieldAdjustmentContainer CreatePlayfieldAdjustmentContainer() => new O2JamPlayfieldAdjustmentContainer(this);

    protected override Playfield CreatePlayfield() => new O2JamManiaPlayfield(Beatmap.Stages);

    public override int Variant => O2LazerIdentity.O2Jam7KVariant;

    protected override PassThroughInputManager CreateInputManager() => new ManiaInputManager(Ruleset.RulesetInfo, Variant);

    public override DrawableHitObject<ManiaHitObject>? CreateDrawableRepresentation(ManiaHitObject hitObject) => null;

    protected override ReplayInputHandler CreateReplayInputHandler(Replay replay) => new O2JamFramedReplayInputHandler(replay);

    protected override ReplayRecorder CreateReplayRecorder(Score score) => new O2JamReplayRecorder(score);

    protected override ResumeOverlay CreateResumeOverlay() => new DelayedResumeOverlay();

    private void onSkinChange()
    {
        pendingSkinChange?.Cancel();
        pendingSkinChange = Scheduler.Add(updateSkinPosition);
    }

    private void updateSkinPosition()
    {
        hitPosition = currentSkin.GetConfig<ManiaSkinConfigurationLookup, float>(
                          new ManiaSkinConfigurationLookup(LegacyManiaSkinConfigurationLookups.HitPosition))?.Value
                      ?? Stage.HIT_TARGET_POSITION;
        pendingSkinChange = null;
    }

    protected override void Dispose(bool isDisposing)
    {
        // Framework subtree disposal may run off the update thread. Native containers own
        // shutdown there; only release our references instead of mutating their children.
        barLineWindow?.Clear(detach: false);
        disposeSyncDiagnostics();
        unbindReplayAudio();
        if (gameplaySampleSkin != null)
            gameplaySampleSkin.AllowJudgementKeySounds = true;
        O2JamPreviewCoordinator.ExitGameplay(gameplayTrack);
        base.Dispose(isDisposing);
        hitSoundRateAdjustments.UnbindAll();

        if (currentSkin.IsNotNull())
            currentSkin.SourceChanged -= onSkinChange;
    }

    partial void disposeSyncDiagnostics();
}
