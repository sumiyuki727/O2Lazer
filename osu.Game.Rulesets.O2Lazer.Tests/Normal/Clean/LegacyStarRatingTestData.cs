using System.Globalization;

namespace osu.Game.Rulesets.O2Lazer.Tests.Normal.Clean;

internal static class LegacyStarRatingTestData
{
    // Historical entries remain readable, but current production writes use raw levels.
    internal static string TagFromLevel(ushort level) =>
        "o2lazer-o2jam-stars:1:" + (level * 0.1).ToString("R", CultureInfo.InvariantCulture);
}
