using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using O2Jam.Formats.Ojn;
using osu.Framework.Logging;
using osu.Game.Rulesets.Mania.Beatmaps;
using osu.Game.Rulesets.O2Lazer.Import;
using osu.Game.Rulesets.O2Lazer.Integration.Formats.Ojn;

namespace osu.Game.Rulesets.O2Lazer.Difficulty;

internal sealed record O2JamLibraryDifficultySource(string Path, O2JamImportedSource Source);

internal interface IO2JamLibraryDifficultyStore
{
    IReadOnlyList<O2JamLibraryDifficultySource> GetPendingDifficultySources(string path, CancellationToken cancellationToken);
    O2JamLibraryDifficultySource RefreshDifficultySource(O2JamLibraryDifficultySource source, CancellationToken cancellationToken);
    byte[] ReadDifficultySource(O2JamLibraryDifficultySource source);
    void WriteDifficulties(O2JamLibraryDifficultySource source, IReadOnlyList<O2JamImportDifficultyCache> difficulties, CancellationToken cancellationToken);
}

internal readonly record struct O2JamLibraryDifficultySourceCheck(O2JamLibraryDifficultySource Source, Exception? Failure = null);
internal sealed record O2JamLibraryDifficultyCacheWrite(O2JamLibraryDifficultySource Source, IReadOnlyList<O2JamImportDifficultyCache> Difficulties);
internal readonly record struct O2JamLibraryDifficultyOutcome(O2JamLibraryDifficultySource Source, int WrittenSlots = 0, Exception? Failure = null);

internal interface IO2JamLibraryDifficultyBatchStore : IO2JamLibraryDifficultyStore
{
    // Results preserve input order. Identity failures belong to one source; a transaction
    // failure or cancellation aborts the write batch and is thrown to its caller.
    IReadOnlyList<O2JamLibraryDifficultySourceCheck> RefreshDifficultySources(IReadOnlyList<O2JamLibraryDifficultySource> sources, CancellationToken cancellationToken);
    IReadOnlyList<O2JamLibraryDifficultyOutcome> WriteDifficultyBatch(IReadOnlyList<O2JamLibraryDifficultyCacheWrite> writes, CancellationToken cancellationToken);
}

/// <summary>
/// Calculates versioned native mania attributes from committed source snapshots.
/// </summary>
internal sealed class O2JamLibraryDifficultyProcessor(IO2JamLibraryDifficultyStore store, string phase = "deferred", bool readAhead = false,
                                                    O2JamLibraryWorkGate? work = null)
{
    internal const int BatchSize = 16;
    private readonly Stopwatch cacheReadTime = new();
    private TimeSpan sourceIoTime;
    private TimeSpan sourceHashTime;
    private readonly Stopwatch sourceWaitTime = new();
    private readonly Stopwatch decodeTime = new();
    private readonly Stopwatch projectionTime = new();
    private readonly Stopwatch calculateTime = new();
    private readonly Stopwatch cacheWriteTime = new();
    private int processedBatches;
    private int attemptedSources;
    private int prefetchedSources;

    public int Process(string path, Action<O2JamLibraryProgress>? progress, CancellationToken cancellationToken,
                       int completed = 0, IReadOnlySet<Guid>? failedDuringImport = null)
    {
        work?.Wait(cancellationToken);
        var elapsed = Stopwatch.StartNew();
        new O2JamLibraryProgress(completed, 0, O2JamLibraryStage.CalculatingDifficulties).Publish(progress);
        var sources = store.GetPendingDifficultySources(path, cancellationToken)
            .Where(source => failedDuringImport?.Contains(source.Source.SetId) != true).ToArray();
        var failed = failedDuringImport?.Count ?? 0;
        var calculated = 0;
        var skipped = 0;
        new O2JamLibraryProgress(completed, completed + sources.Length, O2JamLibraryStage.CalculatingDifficulties).Publish(progress);
        Logger.Log($"O2Jam refresh: calculating missing mania difficulty for {sources.Length} stored sources after collection synchronisation; completed_during_import={completed}.");
        for (var offset = 0; offset < sources.Length; offset += BatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = sources.Skip(offset).Take(BatchSize).ToArray();
            var results = ProcessBatch(batch, cancellationToken);
            foreach (var result in results)
            {
                if (result.Failure != null)
                {
                    failed++;
                    Logger.Error(result.Failure, $"O2Jam deferred difficulty calculation failed for '{result.Source.Path}'.");
                }
                else if (result.WrittenSlots == 0)
                    skipped++;
                else
                    calculated += result.WrittenSlots;
            }
            new O2JamLibraryProgress(completed + offset + batch.Length, completed + sources.Length, O2JamLibraryStage.CalculatingDifficulties).Publish(progress);
        }
        cancellationToken.ThrowIfCancellationRequested();
        LogTimings();
        Logger.Log($"O2Jam refresh: deferred difficulty finished; sources={sources.Length}, calculated_slots={calculated}, skipped_sources={skipped}, failed_sources={failed}, elapsed_ms={elapsed.Elapsed.TotalMilliseconds:F1}.");
        return failed;
    }

    internal IReadOnlyList<O2JamLibraryDifficultyOutcome> ProcessBatch(IReadOnlyList<O2JamLibraryDifficultySource> sources, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (sources.Count > BatchSize)
            throw new ArgumentOutOfRangeException(nameof(sources));
        if (sources.Count == 0)
            return [];
        processedBatches++;
        attemptedSources += sources.Count;
        try { return processBatch(sources, cancellationToken); }
        finally
        {
            if (processedBatches == 1 || processedBatches % 16 == 0)
                LogTimings();
        }
    }

    private IReadOnlyList<O2JamLibraryDifficultyOutcome> processBatch(IReadOnlyList<O2JamLibraryDifficultySource> sources, CancellationToken cancellationToken)
    {
        work?.Wait(cancellationToken);
        var results = sources.Select(source => new O2JamLibraryDifficultyOutcome(source)).ToArray();
        IReadOnlyList<O2JamLibraryDifficultySourceCheck> checks;
        cacheReadTime.Start();
        try
        {
            checks = store is IO2JamLibraryDifficultyBatchStore batchStore
                ? batchStore.RefreshDifficultySources(sources, cancellationToken)
                : sources.Select(source => checkSource(source, cancellationToken)).ToArray();
            if (checks.Count != sources.Count)
                throw new InvalidOperationException("The difficulty cache read batch returned an incomplete result.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) { return sources.Select(source => new O2JamLibraryDifficultyOutcome(source, Failure: exception)).ToArray(); }
        finally { cacheReadTime.Stop(); }

        var writes = new List<O2JamLibraryDifficultyCacheWrite>();
        var writeIndices = new List<int>();
        calculateSources(checks, results, writes, writeIndices, cancellationToken);
        if (writes.Count == 0)
            return results;

        work?.Wait(cancellationToken);
        cacheWriteTime.Start();
        try
        {
            var outcomes = store is IO2JamLibraryDifficultyBatchStore batchStore
                ? batchStore.WriteDifficultyBatch(writes, cancellationToken)
                : writes.Select(write => writeSource(write, cancellationToken)).ToArray();
            if (outcomes.Count != writes.Count)
                throw new InvalidOperationException("The difficulty cache write batch returned an incomplete result.");
            for (var index = 0; index < outcomes.Count; index++)
                results[writeIndices[index]] = outcomes[index];
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            // Native writes are atomic. Leave every affected source for the next refresh,
            // without retrying a failed transaction source by source in this round.
            foreach (var index in writeIndices)
                results[index] = new O2JamLibraryDifficultyOutcome(results[index].Source, Failure: exception);
        }
        finally { cacheWriteTime.Stop(); }
        return results;
    }

    // End the working-data frame before publishing the bounded numeric-result batch.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void calculateSources(IReadOnlyList<O2JamLibraryDifficultySourceCheck> checks, O2JamLibraryDifficultyOutcome[] results,
                                  List<O2JamLibraryDifficultyCacheWrite> writes, List<int> writeIndices, CancellationToken token)
    {
        var pending = new List<(int Index, O2JamLibraryDifficultySource Source, O2JamStoredDifficultyIdentity[] Missing)>();
        for (var index = 0; index < checks.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var check = checks[index];
            results[index] = new O2JamLibraryDifficultyOutcome(check.Source, Failure: check.Failure);
            if (check.Failure != null)
                continue;
            try
            {
                var missing = check.Source.Source.DifficultyIdentities!
                    .Where(identity => check.Source.Source.ManiaCache?.Any(cache => cache.Difficulty == identity.Difficulty) != true).ToArray();
                if (missing.Length > 0)
                    pending.Add((index, check.Source, missing));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception exception) { results[index] = new O2JamLibraryDifficultyOutcome(check.Source, Failure: exception); }
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<PreparedSource>? nextRead = null;
        try
        {
            for (var index = 0; index < pending.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var item = pending[index];
                var prepared = nextRead == null ? readSource(item.Source, token) : finishRead(nextRead);
                nextRead = null;
                sourceIoTime += prepared.ReadTime;
                sourceHashTime += prepared.HashTime;
                try
                {
                    token.ThrowIfCancellationRequested();
                    // Only the tail opts in: native storage reads contain no Realm models,
                    // and one next source can overlap decoding/calculation without competing
                    // with import writes. Each read retains the existing 64 MiB source limit.
                    if (readAhead && phase == "deferred" && prepared.Failure == null && index + 1 < pending.Count)
                    {
                        var nextSource = pending[index + 1].Source;
                        nextRead = Task.Run(() => readSource(nextSource, cancellation.Token));
                        prefetchedSources++;
                    }
                    var difficulties = calculateSource(item.Source, item.Missing, prepared, token);
                    writes.Add(new O2JamLibraryDifficultyCacheWrite(item.Source, difficulties));
                    writeIndices.Add(item.Index);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception exception) { results[item.Index] = new O2JamLibraryDifficultyOutcome(item.Source, Failure: exception); }
                finally { prepared.Discard(); }
            }
        }
        finally
        {
            cancellation.Cancel();
            // Cancellation/abort must not let a storage read outlive its library session.
            if (nextRead != null)
                finishRead(nextRead).Discard();
        }
    }

    private PreparedSource finishRead(Task<PreparedSource> task)
    {
        sourceWaitTime.Start();
        try { return task.GetAwaiter().GetResult(); }
        finally { sourceWaitTime.Stop(); }
    }

    private PreparedSource readSource(O2JamLibraryDifficultySource source, CancellationToken token)
    {
        var readTime = new Stopwatch();
        var hashTime = new Stopwatch();
        try
        {
            token.ThrowIfCancellationRequested();
            work?.Wait(token);
            readTime.Start();
            var data = store.ReadDifficultySource(source);
            readTime.Stop();
            OjnReadLimits.Default.CheckSourceLength(data.LongLength);
            token.ThrowIfCancellationRequested();
            hashTime.Start();
            var hash = Convert.ToHexString(SHA256.HashData(data));
            hashTime.Stop();
            if (!string.Equals(hash, source.Source.SourceHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The stored OJN no longer matches the imported source.");
            return new PreparedSource(data, null, readTime.Elapsed, hashTime.Elapsed);
        }
        catch (Exception exception)
        {
            readTime.Stop();
            hashTime.Stop();
            return new PreparedSource(null, exception, readTime.Elapsed, hashTime.Elapsed);
        }
    }

    private O2JamLibraryDifficultySourceCheck checkSource(O2JamLibraryDifficultySource source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { return new O2JamLibraryDifficultySourceCheck(store.RefreshDifficultySource(source, token)); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception exception) { return new O2JamLibraryDifficultySourceCheck(source, exception); }
    }

    private O2JamLibraryDifficultyOutcome writeSource(O2JamLibraryDifficultyCacheWrite write, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            store.WriteDifficulties(write.Source, write.Difficulties, token);
            return new O2JamLibraryDifficultyOutcome(write.Source, write.Difficulties.Count);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception exception) { return new O2JamLibraryDifficultyOutcome(write.Source, Failure: exception); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private IReadOnlyList<O2JamImportDifficultyCache> calculateSource(O2JamLibraryDifficultySource source,
                                                                   O2JamStoredDifficultyIdentity[] missing, PreparedSource prepared,
                                                                   CancellationToken cancellationToken)
    {
        var data = prepared.TakeData();
        cancellationToken.ThrowIfCancellationRequested();
        work?.Wait(cancellationToken);
        OjnDocument document;
        decodeTime.Start();
        try
        {
            document = new OjnReader(OjnMetadataEncoding.Automatic,
                source.Source.EncodingFallback is { } encoding ? () => encoding : null)
                .ReadCharts(data, missing.Select(identity => identity.Difficulty.ToFormat()).ToArray());
        }
        finally { decodeTime.Stop(); }
        var difficulties = new List<O2JamImportDifficultyCache>();
        foreach (var identity in missing)
        {
            cancellationToken.ThrowIfCancellationRequested();
            work?.Wait(cancellationToken);
            projectionTime.Start();
            ManiaBeatmap beatmap;
            try { beatmap = new OjnBeatmapFactory().CreateDifficultyProjection(document, identity.Difficulty); }
            finally { projectionTime.Stop(); }
            calculateTime.Start();
            try
            {
                var attributes = O2JamManiaStarRating.CalculateBaselineAttributes(beatmap, cancellationToken);
                difficulties.Add(new O2JamImportDifficultyCache(identity.Difficulty, attributes.StarRating, attributes.MaxCombo, O2JamManiaStarRating.CacheVersion));
            }
            finally { calculateTime.Stop(); }
        }
        return difficulties;
    }

    private sealed class PreparedSource(byte[]? data, Exception? failure, TimeSpan readTime, TimeSpan hashTime)
    {
        public Exception? Failure => failure;
        public TimeSpan ReadTime => readTime;
        public TimeSpan HashTime => hashTime;

        public byte[] TakeData()
        {
            if (failure != null)
                ExceptionDispatchInfo.Capture(failure).Throw();
            var result = data!;
            // Completed Task results must not retain already-consumed source arrays.
            data = null;
            return result;
        }

        public void Discard() => data = null;
    }

    internal void LogTimings() => Logger.Log(FormattableString.Invariant(
        $"O2Jam difficulty timings: phase={phase}, projection_mode=native-mania-v2, cache_mode={(store is IO2JamLibraryDifficultyBatchStore ? "batch-v1" : "single-v1")}, source_read_mode={(readAhead && phase == "deferred" ? "tail-lookahead-v1" : "serial-v1")}, batches={processedBatches}, attempted_sources={attemptedSources}, batch_limit={BatchSize}, prefetched_sources={prefetchedSources}, cache_read_ms={cacheReadTime.Elapsed.TotalMilliseconds:F1}, source_read_hash_ms={(sourceIoTime + sourceHashTime).TotalMilliseconds:F1}, source_read_ms={sourceIoTime.TotalMilliseconds:F1}, source_hash_ms={sourceHashTime.TotalMilliseconds:F1}, source_wait_ms={sourceWaitTime.Elapsed.TotalMilliseconds:F1}, decode_ms={(decodeTime.Elapsed + projectionTime.Elapsed).TotalMilliseconds:F1}, ojn_decode_ms={decodeTime.Elapsed.TotalMilliseconds:F1}, projection_ms={projectionTime.Elapsed.TotalMilliseconds:F1}, calculate_ms={calculateTime.Elapsed.TotalMilliseconds:F1}, cache_write_ms={cacheWriteTime.Elapsed.TotalMilliseconds:F1}."));
}
