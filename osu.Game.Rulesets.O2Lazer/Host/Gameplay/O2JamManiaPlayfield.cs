using System;
using System.Reflection.Emit;
using JetBrains.Annotations;
using osu.Framework.Allocation;
using osu.Game.Rulesets.Mania;
using osu.Game.Rulesets.Mania.Beatmaps;
using osu.Game.Rulesets.Mania.UI;
using osu.Game.Rulesets.Mania.Objects;
using osu.Game.Rulesets.Objects;
using osu.Game.Rulesets.UI;
using osu.Game.Rulesets.O2Lazer.Objects;
using osu.Game.Rulesets.O2Lazer.UI.Objects;

namespace osu.Game.Rulesets.O2Lazer.UI;

public partial class O2JamManiaPlayfield : ManiaPlayfield
{
    // Stage.Remove(HitObject) routes to a column, while its BarLine Add overload uses the
    // stage's own manager. Call the public Playfield body to free that same native entry.
    private static readonly Func<Playfield, HitObject, bool> removeStageObject = createStageRemoval();

    private static Func<Playfield, HitObject, bool> createStageRemoval()
    {
        var method = new DynamicMethod(nameof(RemoveBarLine), typeof(bool), [typeof(Playfield), typeof(HitObject)], typeof(O2JamManiaPlayfield).Module);
        var il = method.GetILGenerator();
        il.Emit(OpCodes.Ldarg_0);
        il.Emit(OpCodes.Ldarg_1);
        il.Emit(OpCodes.Call, typeof(Playfield).GetMethod(nameof(Remove), [typeof(HitObject)])!);
        il.Emit(OpCodes.Ret);
        return method.CreateDelegate<Func<Playfield, HitObject, bool>>();
    }

    internal void RemoveBarLine(BarLine line)
    {
        foreach (var stage in Stages)
            removeStageObject(stage, line);
    }

    public O2JamManiaPlayfield(System.Collections.Generic.List<StageDefinition> stageDefinitions)
        : base(stageDefinitions)
    {
    }

    [Pure]
    protected override Stage CreateStage(int firstColumnIndex, StageDefinition stageDefinition, ref ManiaAction columnAction) =>
        new O2JamManiaStage(firstColumnIndex, stageDefinition, ref columnAction);
}

public partial class O2JamManiaStage : Stage
{
    public O2JamManiaStage(int firstColumnIndex, StageDefinition definition, ref ManiaAction columnStartAction)
        : base(firstColumnIndex, definition, ref columnStartAction)
    {
    }

    [Pure]
    protected override Column CreateColumn(int index, bool isSpecial) => new O2JamManiaColumn(index, isSpecial);
}

public partial class O2JamManiaColumn : Column
{
    public O2JamManiaColumn(int index, bool isSpecial)
        : base(index, isSpecial)
    {
    }

    [BackgroundDependencyLoader]
    private void load()
    {
        // Exact-type pools let O2Jam own judgement while native Mania drawables remain the visual foundation.
        RegisterPool<O2JamNote, O2JamDrawableNote>(10, 50);
        RegisterPool<O2JamHoldNote, O2JamDrawableHoldNote>(10, 50);
        RegisterPool<O2JamHoldHead, O2JamDrawableHoldHead>(10, 50);
        RegisterPool<O2JamHoldTail, O2JamDrawableHoldTail>(10, 50);
        RegisterPool<O2JamHoldBody, O2JamDrawableHoldBody>(10, 50);
    }
}
