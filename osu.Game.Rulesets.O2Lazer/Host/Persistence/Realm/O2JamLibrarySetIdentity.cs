using System;
using System.Linq;
using osu.Game.Beatmaps;

namespace osu.Game.Rulesets.O2Lazer.Import;

internal static class O2JamLibrarySetIdentity
{
    internal static bool IsOwned(BeatmapSetInfo set) =>
        set.Beatmaps.Count > 0 && set.Beatmaps.All(beatmap => string.Equals(
            beatmap.Ruleset.ShortName, O2LazerIdentity.ShortName, StringComparison.Ordinal));

    internal static string? FindSourceHash(BeatmapSetInfo set, string sourceFileName) =>
        set.Files.FirstOrDefault(file => string.Equals(file.Filename, sourceFileName, StringComparison.OrdinalIgnoreCase))?.File.Hash;
}
