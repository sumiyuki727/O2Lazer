using System;
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using O2Jam.Formats.Ojn;
using osu.Framework.Allocation;
using osu.Framework.Audio.Sample;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Textures;
using osu.Framework.Testing;
using osu.Framework.Timing;
using osu.Game.Audio;
using osu.Game.Beatmaps.ControlPoints;
using osu.Game.Configuration;
using osu.Game.Rulesets.Mania.Objects;
using osu.Game.Rulesets.Mania.Objects.Drawables;
using osu.Game.Rulesets.Objects.Drawables;
using osu.Game.Rulesets.O2Lazer.Integration.Formats.Ojn;
using osu.Game.Rulesets.O2Lazer.UI;
using osu.Game.Rulesets.Timing;
using osu.Game.Rulesets.UI.Scrolling;
using osu.Game.Rulesets.UI.Scrolling.Algorithms;
using osu.Game.Skinning;

namespace osu.Game.Rulesets.O2Lazer.Tests.Normal.Clean;

[TestFixture]
[NonParallelizable]
public partial class O2JamBarLinePoolTest
{
    [TestCase(false, ScrollingDirection.Down)]
    [TestCase(false, ScrollingDirection.Up)]
    [TestCase(true, ScrollingDirection.Down)]
    [TestCase(true, ScrollingDirection.Up)]
    public void NativePoolRecyclesLoadedLinesAcrossRewindsResizeAndSkinReload(bool sequential, ScrollingDirection direction)
    {
        using var host = new TestRunHeadlessGameHost($"O2JamBarLinePool-{Guid.NewGuid():N}");
        var game = new PoolGame(sequential, direction);
        host.Run(game);
        if (game.Failure != null)
            throw game.Failure;
        Assert.That(game.Completed, Is.True);
    }

    private partial class PoolGame : osu.Framework.Game
    {
        private readonly ManualClock sourceClock = new();
        private readonly FramedClock frameClock;
        private readonly ScrollingInfo scrolling;
        private readonly HashSet<DrawableHitObject> seenDrawables = [];
        private readonly double[] seeks = [0, 4_000_000_000, 2000, 2_000_000_000, 0];
        private BarLinePlayfield playfield = null!;
        private ReloadableSkin skin = null!;
        private O2JamBarLineWindow window = null!;
        private int frames;
        private int settled;
        private int phase;
        public Exception? Failure;
        public bool Completed;

        internal PoolGame(bool sequential, ScrollingDirection direction)
        {
            frameClock = new FramedClock(sourceClock);
            MultiplierControlPoint[] points =
            [
                new(0), new(4000) { TimingPoint = new TimingControlPoint { BeatLength = 250 } },
            ];
            scrolling = new ScrollingInfo(direction, sequential ? new SequentialScrollAlgorithm(points) : new ConstantScrollAlgorithm());
        }

        protected override IReadOnlyDependencyContainer CreateChildDependencies(IReadOnlyDependencyContainer parent)
        {
            var dependencies = new DependencyContainer(base.CreateChildDependencies(parent));
            dependencies.CacheAs<IScrollingInfo>(scrolling);
            dependencies.CacheAs<IGameplaySettings>(new Settings());
            return dependencies;
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();
            var beatmap = new OjnBeatmapFactory().Create(new OjnReader().Read(OjnTestData.CreateSparseChart(1_999_999)), OjnDifficulty.EX);
            playfield = new BarLinePlayfield();
            window = new O2JamBarLineWindow(beatmap.MeasureLineTimes, playfield.Add, line => Assert.That(playfield.Remove(line), Is.True), 8);
            Add(skin = new ReloadableSkin { Clock = frameClock, Child = playfield });
        }

        protected override void Update()
        {
            base.Update();
            if (playfield?.IsLoaded == true)
                window.Update(sourceClock.CurrentTime, scrolling.Range.Value, playfield.HitObjectContainer.DrawHeight, scrolling.Algorithm.Value);
        }

        protected override void UpdateAfterChildren()
        {
            base.UpdateAfterChildren();
            if (Completed || Failure != null)
                return;
            try
            {
                if (++frames > 300)
                    throw new TimeoutException("Native bar-line pool did not complete the seek sequence.");
                if (!playfield.IsLoaded || ++settled < 4)
                    return;
                Assert.That(window.Lines.Count, Is.InRange(1, 8));
                Assert.That(playfield.HitObjectContainer.Entries.Count(), Is.EqualTo(window.Lines.Count));
                Assert.That(playfield.HitObjectContainer.AliveEntries.Count, Is.InRange(1, window.Lines.Count));
                foreach (var (entry, drawable) in playfield.HitObjectContainer.AliveEntries)
                {
                    Assert.That(drawable, Is.TypeOf<DrawableBarLine>());
                    Assert.That(window.Lines, Does.Contain(entry.HitObject));
                    Assert.That(drawable.Y, Is.EqualTo(playfield.HitObjectContainer.PositionAtTime(entry.HitObject.StartTime)).Within(0.01));
                    seenDrawables.Add(drawable);
                }
                Assert.That(seenDrawables.Count, Is.LessThanOrEqualTo(8), "Native pooled drawables must be reused after removal.");
                if (++phase == seeks.Length)
                {
                    window.Clear();
                    Assert.That(playfield.HitObjectContainer.Entries, Is.Empty);
                    Assert.That(playfield.HitObjectContainer.AliveEntries, Is.Empty);
                    Completed = true;
                    Host.Exit();
                    return;
                }
                if (phase == 2)
                {
                    skin.Reload();
                    scrolling.Range.Value = 1000;
                    playfield.Height = 0.8f;
                }
                sourceClock.CurrentTime = seeks[phase];
                frameClock.ProcessFrame();
                settled = 0;
            }
            catch (Exception exception)
            {
                Failure = exception;
                Host.Exit();
            }
        }
    }

    private partial class BarLinePlayfield : ScrollingPlayfield
    {
        [BackgroundDependencyLoader]
        private void load() => RegisterPool<BarLine, DrawableBarLine>(2, 8);
    }

    private sealed class ScrollingInfo(ScrollingDirection direction, IScrollAlgorithm algorithm) : IScrollingInfo
    {
        internal readonly BindableDouble Range = new(4000);
        public IBindable<ScrollingDirection> Direction { get; } = new Bindable<ScrollingDirection>(direction);
        public IBindable<double> TimeRange => Range;
        public IBindable<IScrollAlgorithm> Algorithm { get; } = new Bindable<IScrollAlgorithm>(algorithm);
    }

    private sealed class Settings : IGameplaySettings
    {
        public IBindable<float> ComboColourNormalisationAmount { get; } = new BindableFloat();
        public IBindable<float> PositionalHitsoundsLevel { get; } = new BindableFloat();
    }

    private partial class ReloadableSkin() : SkinProvidingContainer(new LineSkin())
    {
        internal void Reload() => SetSources([new LineSkin()]);
    }

    private sealed class LineSkin : ISkin
    {
        public Drawable? GetDrawableComponent(ISkinComponentLookup lookup) => new Box { RelativeSizeAxes = Axes.X, Height = 1 };
        public Texture? GetTexture(string componentName, WrapMode wrapModeS, WrapMode wrapModeT) => null;
        public ISample? GetSample(ISampleInfo sample) => null;
        public IBindable<TValue>? GetConfig<TLookup, TValue>(TLookup lookup) where TLookup : notnull where TValue : notnull => null;
    }
}
