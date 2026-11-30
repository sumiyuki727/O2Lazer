using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Logging;
using osu.Game.Rulesets.O2Lazer.Host.Library;
using osu.Game.Rulesets.O2Lazer.Integration.Formats.Ojm;
using osu.Game.Rulesets.O2Lazer.Integration.Formats.Ojn;

namespace osu.Game.Rulesets.O2Lazer.Import;

public sealed record O2JamImportSummary(int Imported, int Updated, int AlreadyPresent, int Failed, bool RulesetUnavailable)
{
    public int PendingNotifications { get; init; }
    public int FailedDifficultyCalculations { get; init; }
}

public sealed class O2JamImportCancelledException(O2JamImportSummary summary, CancellationToken cancellationToken)
    : OperationCanceledException("The refresh stopped after committing part of the library.", cancellationToken)
{
    public O2JamImportSummary Summary { get; } = summary;
}

public sealed class O2JamImportService
{
    // Amortise native transaction costs while keeping prepared bytes and rollback scope bounded.
    private const int write_batch_size = 16;
    private const int scan_batch_size = 128;
    private const int scan_parallelism = 4;
    private const int preparation_parallelism = 2;
    private const long preparation_batch_bytes = 64 * 1024 * 1024;
    private readonly long preparationBatchBytes;
    private readonly Func<string, O2JamImportedSource?, long, O2JamImportPlan> prepareSource;
    private readonly IO2JamLibraryWriter writer;
    private readonly Action<string> invalidateCaches;
    private readonly Func<string, (string Hash, long Length)> readSourceFingerprint;
    private readonly O2JamLibraryNotificationQueue<string, string> notifications = new();
    private readonly O2JamLibraryWorkGate? work;

    public O2JamImportService(O2JamImportPlanner planner, IO2JamLibraryWriter writer)
        : this(planner, writer, invalidateSourceCaches)
    {
    }

    internal O2JamImportService(O2JamImportPlanner planner, IO2JamLibraryWriter writer, O2JamLibraryWorkGate work)
        : this(planner, writer, invalidateSourceCaches, work: work)
    {
    }

    internal O2JamImportService(O2JamImportPlanner planner, IO2JamLibraryWriter writer, Action<string> invalidateCaches,
                               Func<string, string>? readSourceHash = null,
                               Func<string, O2JamImportedSource?, O2JamImportPlan>? prepareSource = null,
                               long preparationBatchBytes = preparation_batch_bytes, O2JamLibraryWorkGate? work = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(preparationBatchBytes);
        this.preparationBatchBytes = preparationBatchBytes;
        this.work = work;
        this.prepareSource = prepareSource == null ? planner.Create : (path, source, _) => prepareSource(path, source);
        this.writer = writer;
        this.invalidateCaches = invalidateCaches;
        readSourceFingerprint = readSourceHash == null
            ? path => O2JamSourceSnapshot.ReadFingerprint(path)
            : path => (readSourceHash(path), new FileInfo(path).Length);
    }

    public O2JamImportSummary Import(IEnumerable<string> paths, Action<Exception, string>? failure = null)
        => Refresh(paths.ToArray(), new Dictionary<string, O2JamImportedSource>(), failure: failure);

    public O2JamImportSummary Refresh(
        IReadOnlyList<string> paths,
        IReadOnlyDictionary<string, O2JamImportedSource> importedSources,
        Action<int, int>? progress = null,
        Action<Exception, string>? failure = null,
        CancellationToken cancellationToken = default,
        O2JamLibraryRefreshMode mode = O2JamLibraryRefreshMode.Update) =>
        Refresh(paths, importedSources, progress, failure, cancellationToken, null, mode);

    internal O2JamImportSummary Refresh(
        IReadOnlyList<string> paths,
        IReadOnlyDictionary<string, O2JamImportedSource> importedSources,
        Action<int, int>? progress,
        Action<Exception, string>? failure,
        CancellationToken cancellationToken,
        Action<O2JamLibraryProgress>? preparationProgress,
        O2JamLibraryRefreshMode mode = O2JamLibraryRefreshMode.Update,
        Action<IReadOnlyList<O2JamLibraryWriteRequest>>? committed = null)
    {
        work?.Wait(cancellationToken);
        OjnDirectoryEncoding.Shared.Clear();
        writer.RetryNotifications();
        notifications.Retry([invalidateCaches]);
        var orderedPaths = paths.Select(Path.GetFullPath).Order(StringComparer.OrdinalIgnoreCase)
                                .ThenBy(path => path, StringComparer.Ordinal).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var sourcePaths = orderedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var imported = 0;
        var updated = 0;
        var existing = 0;
        var failed = 0;
        var processed = 0;
        var progressTotal = 0;
        var unavailable = false;
        var scanned = new List<ScannedSource>();
        var pending = new List<ImportGroup>();
        var scannedPaths = new Dictionary<string, ScannedSource>(StringComparer.OrdinalIgnoreCase);
        using var preparationCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task<(PreparedImport[] Items, double Elapsed)>? preparation = null;
        var content = importedSources.Where(source => !string.IsNullOrWhiteSpace(source.Value.SourceHash))
                                     .GroupBy(source => source.Value.SourceHash!, StringComparer.OrdinalIgnoreCase)
                                     .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.OrdinalIgnoreCase);

        O2JamImportSummary summary() => new(imported, updated, existing, failed, unavailable)
        {
            PendingNotifications = writer.PendingNotifications + notifications.Count,
        };

        void report(Exception exception, string path)
        {
            try { failure?.Invoke(exception, path); }
            catch (Exception observerFailure) { Logger.Error(observerFailure, "O2Jam refresh failure observer failed."); }
        }

        void publishProgress()
        {
            try { progress?.Invoke(processed, progressTotal); }
            catch (Exception exception) { Logger.Error(exception, "O2Jam refresh progress observer failed."); }
        }

        void invalidate(string path) => notifications.Publish(path, path, [invalidateCaches]);

        try
        {
            if (orderedPaths.Length > 0)
                new O2JamLibraryProgress(0, orderedPaths.Length, O2JamLibraryStage.ReadingSourceFiles).Publish(preparationProgress);
            Logger.Log($"O2Jam refresh: reading {orderedPaths.Length} source fingerprints.");
            // Source bytes remain the identity proof even when an editor preserves the file
            // stamp. Normal refresh reuses this one fingerprint instead of reading a snapshot
            // again just to decide whether the current projection can be skipped.
            // Only fingerprints survive the scan. Retaining every OJN snapshot here would make
            // memory proportional to the entire library instead of the bounded preparation batch.
            for (var offset = 0; offset < orderedPaths.Length; offset += scan_batch_size)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(scan_batch_size, orderedPaths.Length - offset);
                var batch = new ScannedSource[count];
                Parallel.For(0, count, new ParallelOptions
                {
                    MaxDegreeOfParallelism = scan_parallelism,
                    CancellationToken = cancellationToken,
                }, index =>
                {
                    work?.Wait(cancellationToken);
                    var path = orderedPaths[offset + index];
                    try
                    {
                        var fingerprint = readSourceFingerprint(path);
                        batch[index] = new ScannedSource(path, fingerprint.Hash, fingerprint.Length, null);
                    }
                    catch (Exception exception) { batch[index] = new ScannedSource(path, null, 0, exception); }
                });
                foreach (var item in batch)
                {
                    scannedPaths.Add(item.Path, item);
                    if (item.Exception != null)
                    {
                        failed++;
                        processed++;
                        report(item.Exception, item.Path);
                    }
                    else
                    {
                        scanned.Add(item);
                    }
                }
                new O2JamLibraryProgress(offset + count, orderedPaths.Length, O2JamLibraryStage.ReadingSourceFiles).Publish(preparationProgress);
            }

            var matched = 0;
            if (scanned.Count > 0)
                new O2JamLibraryProgress(0, scanned.Count, O2JamLibraryStage.MatchingSources).Publish(preparationProgress);
            Logger.Log($"O2Jam refresh: matching {scanned.Count} source fingerprints.");
            var sourceGroups = scanned.GroupBy(source => source.Hash!, StringComparer.OrdinalIgnoreCase).ToArray();
            // Refresh counts represent content identities, not duplicate file paths.
            // Unreadable paths remain separate failed work because their identity is unknown.
            progressTotal = sourceGroups.Length + processed;
            if (preparationProgress == null)
                publishProgress();
            foreach (var group in sourceGroups)
            {
                work?.Wait(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                var copies = group.ToArray();
                var path = copies[0].Path;
                var sourceLength = copies[0].Length;
                O2JamImportedSource? source = null;
                try
                {
                    if (content.TryGetValue(group.Key, out var matches))
                    {
                        if (matches.Select(match => match.Value.SetId).Distinct().Count() != 1)
                            throw new InvalidDataException("Multiple stored sets claim this OJN content; automatic merging is unavailable.");
                        var registered = matches.OrderBy(match => match.Key, StringComparer.OrdinalIgnoreCase).First();
                        source = registered.Value;
                        if (!O2JamSourcePresence.IsDefinitelyMissing(registered.Key))
                        {
                            // Existence alone does not prove this path still contains the registered
                            // source. An unreadable path cannot be silently replaced by a copy either.
                            // A successful scan already proved this path's content for this round.
                            // Preparation and commit still revalidate bytes before publishing changes.
                            if (scannedPaths.TryGetValue(registered.Key, out var registeredScan) && registeredScan.Exception != null)
                                throw registeredScan.Exception;
                            var fingerprint = registeredScan != null
                                ? (Hash: registeredScan.Hash, registeredScan.Length)
                                : readSourceFingerprint(registered.Key);
                            if (string.Equals(fingerprint.Hash, group.Key, StringComparison.OrdinalIgnoreCase))
                            {
                                path = registered.Key;
                                sourceLength = fingerprint.Length;
                            }
                        }
                        if (!string.Equals(path, registered.Key, StringComparison.OrdinalIgnoreCase)
                            && importedSources.TryGetValue(path, out var destination) && destination.SetId != source.SetId)
                            throw new InvalidDataException("The copy's destination is registered to another OJN set; automatic path exchanges are unavailable.");

                        if (string.Equals(path, registered.Key, StringComparison.OrdinalIgnoreCase)
                            && isUnchanged(path, source, mode == O2JamLibraryRefreshMode.Repair))
                        {
                            existing += copies.Length;
                            processed++;
                            invalidate(path);
                            continue;
                        }
                    }
                    pending.Add(new ImportGroup(path, group.Key, sourceLength, source, copies.Length));
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    failed += copies.Length;
                    processed++;
                    report(exception, path);
                }
                finally
                {
                    matched += copies.Length;
                    new O2JamLibraryProgress(matched, scanned.Count, O2JamLibraryStage.MatchingSources).Publish(preparationProgress);
                }
            }
            if (processed != 0)
                publishProgress();
            else
                new O2JamLibraryProgress(0, progressTotal).Publish(preparationProgress);
            Logger.Log($"O2Jam refresh: preparing {pending.Count} unique sources for bounded writes.");

            // Relocate existing content before importing replacement bytes at its previous path.
            // This preserves the old beatmap IDs and scores when both copies are in one refresh.
            pending = pending.OrderBy(group => group.Source == null).ThenBy(group => group.Path, StringComparer.OrdinalIgnoreCase).ToList();
            ImportBatch describeBatch(int offset)
            {
                var count = 0;
                var bytes = 0L;
                while (offset + count < pending.Count && count < write_batch_size)
                {
                    // Images are slices copied out of the source. Reserving twice its size
                    // covers both retained arrays without a second decode or content scan.
                    var nextBytes = checked(2 * pending[offset + count].Length);
                    if (count > 0 && nextBytes > preparationBatchBytes - bytes)
                        break;
                    bytes += nextBytes;
                    count++;
                }
                return new ImportBatch(offset, count, bytes);
            }

            Task<(PreparedImport[] Items, double Elapsed)> prepareBatch(ImportBatch batch) => Task.Run(() =>
            {
                var watch = Stopwatch.StartNew();
                var items = new PreparedImport[batch.Count];
                Parallel.For(0, items.Length, new ParallelOptions
                {
                    MaxDegreeOfParallelism = preparation_parallelism,
                    CancellationToken = preparationCancellation.Token,
                }, index =>
                {
                    work?.Wait(preparationCancellation.Token);
                    var group = pending[batch.Offset + index];
                    try
                    {
                        var plan = prepareSource(group.Path, group.Source, group.Length);
                        if (plan.SourceData.LongLength != group.Length
                            || !string.Equals(plan.SourceHash, group.Hash, StringComparison.OrdinalIgnoreCase))
                            throw new IOException("The OJN changed after its content scan.");
                        if (plan.Background.LongLength > group.Length)
                            throw new InvalidDataException("The OJN background exceeds its source snapshot.");
                        items[index] = new PreparedImport(group, plan, null);
                    }
                    catch (Exception exception) { items[index] = new PreparedImport(group, null, exception); }
                });
                return (items, watch.Elapsed.TotalMilliseconds);
            });
            var batchIndex = 0;
            // A separate frame prevents JIT-kept request/foreach temporaries from retaining
            // a committed batch when the next isolated large source starts allocating.
            [MethodImpl(MethodImplOptions.NoInlining)]
            void commitBatch(ImportBatch description, (PreparedImport[] Items, double Elapsed) batch, double waitMilliseconds, bool overlap)
            {
                work?.Wait(cancellationToken);
                var offset = description.Offset;
                var count = description.Count;
                var prepared = batch.Items;
                var requests = prepared.Where(item => item.Plan != null)
                                       .Select(item => new O2JamLibraryWriteRequest(item.Plan!, item.Group.Source?.SetId)).ToArray();
                cancellationToken.ThrowIfCancellationRequested();
                IReadOnlyList<O2JamLibraryWriteResult> results = [];
                Exception? writeFailure = null;
                var writeTime = Stopwatch.StartNew();
                try { results = writer.WriteBatch(requests, cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception exception) { writeFailure = exception; }
                writeTime.Stop();
                if (batchIndex++ % 16 == 0 || offset + count == pending.Count)
                    Logger.Log(FormattableString.Invariant($"O2Jam import batch: sources={offset + count}/{pending.Count}, prepare_overlap=byte-bounded-v2, overlap={overlap}, reserved_bytes={description.Bytes}, prepare={batch.Elapsed:F1} ms, prepare_wait={waitMilliseconds:F1} ms, write={writeTime.Elapsed.TotalMilliseconds:F1} ms."));
                var writeIndex = 0;
                foreach (var item in prepared)
                {
                    var exception = item.Exception ?? writeFailure;
                    if (exception != null)
                    {
                        failed += item.Group.Count;
                        report(exception, item.Group.Path);
                    }
                    else
                    {
                        switch (results[writeIndex++])
                        {
                            case O2JamLibraryWriteResult.Imported:
                                imported++;
                                existing += item.Group.Count - 1;
                                invalidate(item.Group.Path);
                                break;
                            case O2JamLibraryWriteResult.Updated:
                                updated++;
                                existing += item.Group.Count - 1;
                                invalidate(item.Group.Path);
                                break;
                            case O2JamLibraryWriteResult.AlreadyPresent:
                                existing += item.Group.Count;
                                invalidate(item.Group.Path);
                                break;
                            case O2JamLibraryWriteResult.RulesetUnavailable:
                                unavailable = true;
                                break;
                        }
                    }
                    processed++;
                }
                // Account for the entire committed transaction and finish its invalidations
                // before honouring cancellation raised by a post-commit observer.
                publishProgress();
                if (writeFailure == null && !cancellationToken.IsCancellationRequested)
                {
                    try { committed?.Invoke(requests); }
                    catch (Exception exception) { Logger.Error(exception, "O2Jam could not schedule committed sources for difficulty calculation."); }
                }
            }

            for (var offset = 0; offset < pending.Count;)
            {
                work?.Wait(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                var description = describeBatch(offset);
                var count = description.Count;
                preparation ??= prepareBatch(description);
                var wait = Stopwatch.StartNew();
                var batch = preparation.GetAwaiter().GetResult();
                wait.Stop();
                preparation = null;
                var next = describeBatch(offset + count);
                // Two ordinary batches plus the writer's defensive copy fit in three
                // batch budgets. A larger legal source runs alone, with its copy budgeted too.
                var overlap = next.Count > 0 && description.Bytes <= preparationBatchBytes && next.Bytes <= preparationBatchBytes;
                if (overlap)
                    preparation = prepareBatch(next);
                try { commitBatch(description, batch, wait.Elapsed.TotalMilliseconds, overlap); }
                finally { Array.Clear(batch.Items); }
                offset += count;
            }
            cancellationToken.ThrowIfCancellationRequested();
            work?.Wait(cancellationToken);
            var retainedSetIds = pending.Where(group => group.Source != null).Select(group => group.Source!.SetId).ToHashSet();
            if (failed == 0 && !unavailable)
                writer.MarkDeleted(importedSources.Where(source => !retainedSetIds.Contains(source.Value.SetId)
                                                                   && !sourcePaths.Contains(source.Key)
                                                                   && O2JamSourcePresence.IsDefinitelyMissing(source.Key))
                                                  .Select(source => source.Value.SetId));
            return summary();
        }
        catch (OperationCanceledException) when (imported + updated > 0)
        {
            throw new O2JamImportCancelledException(summary(), cancellationToken);
        }
        finally
        {
            preparationCancellation.Cancel();
            if (preparation != null)
            {
                // No reader may outlive the refresh and overlap the next operation's caches.
                try { preparation.GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { }
            }
        }
    }

    internal static bool isUnchanged(string path, O2JamImportedSource source, bool verifyContent = true)
    {
        if (!source.HasCurrentMetadata || !source.CanReuseFiles || source.LastLocalUpdate == null || source.SourceLength == null
            || string.IsNullOrWhiteSpace(source.SourceHash))
            return false;
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != source.SourceLength || O2JamSourceTimestamp.Read(path) != source.LastLocalUpdate)
            return false;
        if (source.EncodingFallback is { } encoding && OjnDirectoryEncoding.Shared.GetForFile(path) != encoding)
            return false;
        if (!source.HasCurrentEncoding)
            return false;
        if (!verifyContent)
            return true;
        var snapshot = O2JamSourceSnapshot.Read(path);
        if (snapshot.Timestamp != source.LastLocalUpdate
            || !string.Equals(snapshot.Hash, source.SourceHash, StringComparison.OrdinalIgnoreCase)
            || source.DifficultyIdentities?.Any(identity => !string.Equals(identity.Md5Hash,
                O2JamBeatmapIdentity.Md5FromSource(snapshot.Data, identity.Difficulty), StringComparison.OrdinalIgnoreCase)) == true)
            return false;
        return true;
    }

    private static void invalidateSourceCaches(string sourcePath)
    {
        // Explicit refresh also discards OJM data: an archive may change without an OJN change,
        // and these playback caches deliberately use cheap file stamps on the hot path.
        OjnDocumentCache.Shared.Invalidate(sourcePath);
        OjmArchiveCache.Shared.InvalidateSource(sourcePath);
    }

    private sealed record ScannedSource(string Path, string? Hash, long Length, Exception? Exception);
    private sealed record ImportGroup(string Path, string Hash, long Length, O2JamImportedSource? Source, int Count);
    private readonly record struct ImportBatch(int Offset, int Count, long Bytes);
    private sealed record PreparedImport(ImportGroup Group, O2JamImportPlan? Plan, Exception? Exception);
}
