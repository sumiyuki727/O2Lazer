using System;
using System.IO;
using System.Linq;
using System.Threading;
using osu.Game.Beatmaps;
using osu.Game.Database;
using osu.Game.Rulesets.O2Lazer.Host.Library;
using osu.Game.Scoring;
using Realms;

namespace osu.Game.Rulesets.O2Lazer.Import;

internal static class O2JamLocalScoreLinks
{
    private const int batch_size = 64;

    internal static int Restore(RealmAccess realm, string path, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var root = Path.GetFullPath(path);
        if (!Path.EndsInDirectorySeparator(root))
            root += Path.DirectorySeparatorChar;
        var hashes = realm.Run(database => database.All<ScoreInfo>()
            .Filter("Ruleset.ShortName == $0 AND DeletePending == false AND (BeatmapInfo == NULL OR BeatmapInfo.BeatmapSet == NULL OR BeatmapInfo.BeatmapSet.DeletePending == true)", O2LazerIdentity.ShortName)
            .AsEnumerable().Select(score =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                return score.BeatmapHash;
            }).Where(hash => !string.IsNullOrEmpty(hash)).Distinct(StringComparer.Ordinal).ToArray());
        var restored = 0;
        for (var offset = 0; offset < hashes.Length; offset += batch_size)
        {
            cancellationToken.ThrowIfCancellationRequested();
            restored += realm.Write(database =>
            {
                var changed = 0;
                foreach (var hash in hashes.Skip(offset).Take(batch_size))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var beatmap = findUniqueTarget(database, hash);
                    if (beatmap == null || !O2JamLibraryWriter.tryGetSourcePath(beatmap, out var sourcePath)
                        || !sourcePath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        continue;
                    changed += Restore(database, beatmap);
                }
                cancellationToken.ThrowIfCancellationRequested();
                return changed;
            });
        }
        return restored;
    }

    internal static int Restore(Realm database, BeatmapInfo beatmap)
    {
        var set = beatmap.BeatmapSet;
        if (set is not { DeletePending: false } || !O2JamLibraryWriter.isOwnedByO2Lazer(set)
            || O2JamImportMetadata.Read(beatmap.Metadata.Tags, out var projection) != O2JamImportMetadataStatus.Valid
            || projection!.ProjectionVersion != O2JamImportMetadata.ProjectionVersion)
            return 0;
        var sourceHashes = set.Files.Where(file => file.Filename.EndsWith(".ojn", StringComparison.OrdinalIgnoreCase))
                              .Select(file => file.File.Hash).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        // A legacy shared source hash cannot identify EX/NX/HX after its original link is lost.
        if (sourceHashes.Length != 1 || beatmap.Hash != O2JamBeatmapIdentity.FromSource(sourceHashes[0], projection.Difficulty))
            return 0;

        var scores = database.All<ScoreInfo>().Where(score => score.BeatmapHash == beatmap.Hash).ToArray();
        var restored = scores.Count(score => !score.DeletePending && score.BeatmapInfo?.ID != beatmap.ID);
        if (restored == 0 || findUniqueTarget(database, beatmap.Hash)?.ID != beatmap.ID)
            return 0;
        // Native reassociation matches only Hash. Refuse conflicting owners instead of moving
        // another ruleset's score or detaching unrelated data already attached to this target.
        if (scores.Any(score => score.Ruleset.ShortName != O2LazerIdentity.ShortName
                                || score.BeatmapInfo is { } previous && previous.ID != beatmap.ID
                                    && previous.BeatmapSet is { DeletePending: false })
            || beatmap.Scores.AsEnumerable().Any(score => score.BeatmapHash != beatmap.Hash || score.Ruleset.ShortName != O2LazerIdentity.ShortName))
            return 0;
        beatmap.UpdateLocalScores(database);
        return restored;
    }

    private static BeatmapInfo? findUniqueTarget(Realm database, string hash)
    {
        var matches = database.All<BeatmapInfo>()
                              .Filter("Hash ==[c] $0 AND BeatmapSet != NULL AND BeatmapSet.DeletePending == false", hash)
                              .AsEnumerable().Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
}
