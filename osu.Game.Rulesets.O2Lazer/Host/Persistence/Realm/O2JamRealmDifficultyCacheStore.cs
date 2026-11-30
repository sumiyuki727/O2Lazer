using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using O2Jam.Formats.Ojn;
using osu.Game.Beatmaps;
using osu.Game.Database;
using osu.Game.Extensions;
using osu.Game.Models;
using osu.Game.Rulesets.O2Lazer.Beatmaps;
using osu.Game.Rulesets.O2Lazer.Difficulty;
using osu.Game.Rulesets.O2Lazer.Host.Library;
using Realms;

namespace osu.Game.Rulesets.O2Lazer.Import;

// Difficulty writes have their own identity validation and transaction. File reservation,
// metadata migration and recovery remain with the library import writer.
internal sealed class O2JamRealmDifficultyCacheStore(RealmAccess realm, RealmFileStore files, OjnReadLimits sourceLimits,
                                                    Action<BeatmapInfo> publish, Action<int>? checkpoint)
{
    internal byte[] ReadSource(O2JamLibraryDifficultySource source)
    {
        using var stream = files.Storage.GetStream(new RealmFile { Hash = source.Source.SourceHash!.ToLowerInvariant() }.GetStoragePath());
        return sourceLimits.ReadSource(stream);
    }

    internal O2JamLibraryDifficultySource RefreshSource(O2JamLibraryDifficultySource source,
                                                       CancellationToken cancellationToken) => realm.Run(database =>
        refreshDifficultySource(database, source, cancellationToken));

    private static O2JamLibraryDifficultySource refreshDifficultySource(Realm database, O2JamLibraryDifficultySource source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var set = findDifficultySet(database, source);
        var caches = source.Source.DifficultyIdentities!.Select(identity =>
            ReadCache(findDifficultyBeatmap(set, source, identity.Difficulty), identity.Difficulty))
            .OfType<O2JamImportDifficultyCache>().ToArray();
        return source with { Source = source.Source with { ManiaCache = caches } };
    }

    internal IReadOnlyList<O2JamLibraryDifficultySourceCheck> RefreshSources(
        IReadOnlyList<O2JamLibraryDifficultySource> sources, CancellationToken cancellationToken) => realm.Run(database =>
    {
        if (sources.Count > O2JamLibraryDifficultyProcessor.BatchSize)
            throw new ArgumentOutOfRangeException(nameof(sources));
        var checks = new List<O2JamLibraryDifficultySourceCheck>();
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { checks.Add(new O2JamLibraryDifficultySourceCheck(refreshDifficultySource(database, source, cancellationToken))); }
            catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException)
            {
                checks.Add(new O2JamLibraryDifficultySourceCheck(source, exception));
            }
        }
        return (IReadOnlyList<O2JamLibraryDifficultySourceCheck>)checks;
    });

    private static BeatmapSetInfo findDifficultySet(Realm database, O2JamLibraryDifficultySource source)
    {
        var set = database.Find<BeatmapSetInfo>(source.Source.SetId);
        // Results belong to committed content, never to a replacement at its former path.
        if (set is not { DeletePending: false } || !O2JamLibrarySetIdentity.IsOwned(set)
            || !string.Equals(O2JamLibrarySetIdentity.FindSourceHash(set, Path.GetFileName(source.Path)), source.Source.SourceHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The imported source changed before its difficulty cache could be committed.");
        return set;
    }

    private static BeatmapInfo findDifficultyBeatmap(BeatmapSetInfo set, O2JamLibraryDifficultySource source, O2Jam.Core.O2JamDifficulty difficulty)
    {
        var beatmap = set.Beatmaps.Single(candidate => candidate.Ruleset.ShortName == O2LazerIdentity.ShortName
            && string.Equals(candidate.Hash, O2JamBeatmapIdentity.FromSource(source.Source.SourceHash!, difficulty), StringComparison.OrdinalIgnoreCase));
        var identity = source.Source.DifficultyIdentities!.Single(candidate => candidate.Difficulty == difficulty);
        if (!string.Equals(beatmap.MD5Hash, identity.Md5Hash, StringComparison.OrdinalIgnoreCase)
            || O2JamImportMetadata.Read(beatmap.Metadata.Tags, out var projection) != O2JamImportMetadataStatus.Valid
            || projection!.ProjectionVersion != O2JamImportMetadata.ProjectionVersion || projection.Difficulty != difficulty)
            throw new InvalidDataException("The difficulty projection changed before its cache could be committed.");
        return beatmap;
    }

    internal static O2JamImportDifficultyCache? ReadCache(BeatmapInfo beatmap, O2Jam.Core.O2JamDifficulty difficulty) =>
        O2JamStarRatingMetadata.HasCurrentManiaVersion(beatmap.Metadata.Tags)
        && O2JamStarRatingMetadata.ReadMania(beatmap) is { } stars
        && O2JamStarRatingMetadata.ReadManiaMaxCombo(beatmap.Metadata.Tags) is { } maxCombo
            ? new O2JamImportDifficultyCache(difficulty, stars, maxCombo, O2JamManiaStarRating.CacheVersion)
            : null;

    internal void WriteSource(O2JamLibraryDifficultySource source, IReadOnlyList<O2JamImportDifficultyCache> difficulties,
                              CancellationToken cancellationToken)
    {
        var result = writeDifficultyBatch([new O2JamLibraryDifficultyCacheWrite(source, difficulties)], cancellationToken)[0];
        if (result.Failure != null)
            ExceptionDispatchInfo.Capture(result.Failure).Throw();
    }

    internal IReadOnlyList<O2JamLibraryDifficultyOutcome> WriteBatch(
        IReadOnlyList<O2JamLibraryDifficultyCacheWrite> writes, CancellationToken cancellationToken) => writeDifficultyBatch(writes, cancellationToken);

    private IReadOnlyList<O2JamLibraryDifficultyOutcome> writeDifficultyBatch(IReadOnlyList<O2JamLibraryDifficultyCacheWrite> writes,
                                                                            CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (writes.Count > O2JamLibraryDifficultyProcessor.BatchSize)
            throw new ArgumentOutOfRangeException(nameof(writes));
        if (writes.Count == 0)
            return [];
        var updated = new List<BeatmapInfo>();
        var results = new O2JamLibraryDifficultyOutcome[writes.Count];
        realm.Write(database =>
        {
            for (var index = 0; index < writes.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var write = writes[index];
                List<(BeatmapInfo Beatmap, O2JamImportDifficultyCache Cache)> changes;
                try { changes = validateDifficultyWrite(database, write, cancellationToken); }
                catch (Exception exception) when (exception is InvalidDataException or InvalidOperationException)
                {
                    results[index] = new O2JamLibraryDifficultyOutcome(write.Source, Failure: exception);
                    continue;
                }
                // Validate every slot of this source before changing any of them. An invalid
                // identity rejects only this source; mutation/commit failures roll back all.
                foreach (var (beatmap, cache) in changes)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    beatmap.StarRating = cache.StarRating;
                    beatmap.Metadata.Tags = O2JamStarRatingMetadata.WithManiaCache(beatmap.Metadata.Tags, cache.MaxCombo);
                    updated.Add(beatmap.Detach());
                }
                results[index] = new O2JamLibraryDifficultyOutcome(write.Source, changes.Count);
                checkpoint?.Invoke(index);
            }
            cancellationToken.ThrowIfCancellationRequested();
        });
        foreach (var beatmap in updated)
            publish(beatmap);
        return results;
    }

    private static List<(BeatmapInfo Beatmap, O2JamImportDifficultyCache Cache)> validateDifficultyWrite(
        Realm database, O2JamLibraryDifficultyCacheWrite write, CancellationToken cancellationToken)
    {
        var set = findDifficultySet(database, write.Source);
        if (write.Difficulties.Select(cache => cache.Difficulty).Distinct().Count() != write.Difficulties.Count)
            throw new InvalidDataException("The deferred mania cache has duplicate difficulty slots.");
        var changes = new List<(BeatmapInfo, O2JamImportDifficultyCache)>();
        foreach (var cache in write.Difficulties)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cache.Version != O2JamManiaStarRating.CacheVersion || !double.IsFinite(cache.StarRating) || cache.StarRating < 0 || cache.MaxCombo < 0)
                throw new InvalidDataException("The deferred mania difficulty cache is invalid.");
            var beatmap = findDifficultyBeatmap(set, write.Source, cache.Difficulty);
            if (ReadCache(beatmap, cache.Difficulty) == null)
                changes.Add((beatmap, cache));
        }
        return changes;
    }

}
