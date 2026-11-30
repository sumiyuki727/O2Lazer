using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using O2Jam.Formats.Ojm;

namespace osu.Game.Rulesets.O2Lazer.Integration.Formats.Ojm;

/// <summary>
/// Retains a small number of indexed OJM archives across WorkingBeatmap instances.
/// Sample payloads remain lazy even when song select starts indexing a newly selected archive early.
/// </summary>
internal sealed class OjmArchiveCache
{
    private const int default_max_entries = 12;
    private const long default_max_decoded_bytes = 384 * 1024 * 1024;

    internal static OjmArchiveCache Shared { get; } = new(default_max_entries, default_max_decoded_bytes, loadArchive);

    private readonly int maxEntries;
    private readonly long maxDecodedBytes;
    private readonly Func<string, IReadOnlySet<int>?, CancellationToken, OjmArchive> loader;
    private readonly SemaphoreSlim indexSlots;
    private readonly object cacheLock = new();
    private readonly Dictionary<CacheKey, Entry> entries = [];
    private long accessSequence;

    internal OjmArchiveCache(
        int maxEntries,
        long maxDecodedBytes,
        Func<string, IReadOnlySet<int>?, OjmArchive> loader)
        : this(maxEntries, maxDecodedBytes, (path, ids, _) => loader(path, ids))
    {
    }

    internal OjmArchiveCache(int maxEntries, long maxDecodedBytes,
                             Func<string, IReadOnlySet<int>?, CancellationToken, OjmArchive> loader,
                             int indexConcurrency = 2)
    {
        if (maxEntries <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxEntries));
        if (maxDecodedBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxDecodedBytes));
        if (indexConcurrency <= 0)
            throw new ArgumentOutOfRangeException(nameof(indexConcurrency));

        this.maxEntries = maxEntries;
        this.maxDecodedBytes = maxDecodedBytes;
        this.loader = loader;
        indexSlots = new SemaphoreSlim(indexConcurrency, indexConcurrency);
    }

    internal OjmArchive Get(string sourcePath, string archivePath, IReadOnlySet<int> sampleIds)
        => getAsync(sourcePath, archivePath, sampleIds, CancellationToken.None).GetAwaiter().GetResult();

    internal OjmArchive GetAll(string sourcePath, string archivePath)
        => GetAllAsync(sourcePath, archivePath).GetAwaiter().GetResult();

    internal Task<OjmArchive> GetAllAsync(string sourcePath, string archivePath, CancellationToken token = default)
        => getAsync(sourcePath, archivePath, null, token);

    internal void InvalidateSource(string sourcePath)
    {
        var canonicalSource = Path.GetFullPath(sourcePath);
        lock (cacheLock)
        {
            var staleKeys = entries.Keys
                                   .Where(key => string.Equals(key.SourcePath, canonicalSource, StringComparison.OrdinalIgnoreCase))
                                   .ToArray();
            foreach (var key in staleKeys)
                entries.Remove(key);
        }
    }

    internal bool IsCurrentArchive(string sourcePath, OjmArchive archive)
    {
        var key = new CacheKey(Path.GetFullPath(sourcePath), "*");
        lock (cacheLock)
            return entries.TryGetValue(key, out var entry)
                   && entry.Archive.IsCompletedSuccessfully
                   && ReferenceEquals(entry.Archive.Result, archive)
                   && !archive.IsSourceInvalidated;
    }

    private async Task<OjmArchive> getAsync(string sourcePath, string archivePath, IReadOnlySet<int>? sampleIds, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var canonicalSource = Path.GetFullPath(sourcePath);
        var canonicalArchive = Path.GetFullPath(archivePath);
        var sourceSnapshot = FileSnapshot.From(canonicalSource);
        var archiveSnapshot = FileSnapshot.From(canonicalArchive);
        var requestedSamples = sampleIds?.ToHashSet();
        var key = new CacheKey(canonicalSource, createSampleKey(requestedSamples));
        Entry entry;
        var start = false;

        lock (cacheLock)
        {
            if (!entries.TryGetValue(key, out entry!)
                || !entry.Matches(canonicalArchive, sourceSnapshot, archiveSnapshot, requestedSamples)
                || entry.Archive.IsFaulted || entry.Archive.IsCanceled
                || (entry.Archive.IsCompletedSuccessfully && entry.Archive.Result.IsSourceInvalidated))
            {
                entry = new Entry(
                    key,
                    canonicalArchive,
                    sourceSnapshot,
                    archiveSnapshot,
                    requestedSamples);
                entries[key] = entry;
                start = true;
            }

            entry.Users++;
            entry.LastAccess = ++accessSequence;
            trim(entry);
        }

        if (start)
            _ = loadEntry(entry);
        try
        {
            return await entry.Archive.WaitAsync(token).ConfigureAwait(false);
        }
        finally
        {
            var cancel = false;
            lock (cacheLock)
            {
                // A wrapper owns only its wait, not another difficulty's shared index.
                // Abandoned queued/running work is cancelled only after the final waiter leaves.
                if (--entry.Users == 0 && !entry.Archive.IsCompleted)
                {
                    removeIfCurrent(entry);
                    cancel = true;
                }
            }
            if (cancel)
                entry.Cancel();
        }
    }

    private async Task loadEntry(Entry entry)
    {
        var acquired = false;
        var token = entry.Cancellation.Token;
        try
        {
            // Native ThreadedTaskScheduler bounds threads but retains cancelled queued Tasks
            // and cannot own per-source cancellation. WaitAsync removes abandoned waiters
            // without occupying a worker or creating another index for the same cache entry.
            await indexSlots.WaitAsync(token).ConfigureAwait(false);
            acquired = true;
            var archive = await Task.Run(() => loader(entry.ArchivePath, entry.SampleIds, token), token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            lock (cacheLock)
            {
                if (entries.TryGetValue(entry.Key, out var current) && ReferenceEquals(current, entry))
                {
                    entry.DecodedByteLength = archive.DecodedByteLength;
                    trim(entry);
                }
            }
            entry.Completion.TrySetResult(archive);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            lock (cacheLock) removeIfCurrent(entry);
            entry.Completion.TrySetCanceled(token);
        }
        catch (Exception exception)
        {
            lock (cacheLock) removeIfCurrent(entry);
            entry.Completion.TrySetException(exception);
            // Every consumer can cancel before a failing loader returns. Observe this
            // shared completion even then; the original error still reaches active waiters.
            _ = entry.Archive.Exception;
        }
        finally
        {
            if (acquired) indexSlots.Release();
            entry.Cancellation.Dispose();
        }
    }

    private void removeIfCurrent(Entry entry)
    {
        if (entries.TryGetValue(entry.Key, out var current) && ReferenceEquals(current, entry))
            entries.Remove(entry.Key);
    }

    private void trim(Entry retained)
    {
        while (entries.Count > maxEntries || entries.Values.Sum(entry => entry.DecodedByteLength) > maxDecodedBytes)
        {
            var victim = entries.Values
                                .Where(entry => !ReferenceEquals(entry, retained))
                                .MinBy(entry => entry.LastAccess);
            if (victim == null)
                return;

            entries.Remove(victim.Key);
        }
    }

    private static string createSampleKey(IReadOnlySet<int>? sampleIds) =>
        sampleIds == null ? "*" : string.Join(',', sampleIds.Order());

    private static OjmArchive loadArchive(string path, IReadOnlySet<int>? sampleIds, CancellationToken token)
        => new OjmReader().ReadLazy(path, sampleIds, token);

    private readonly record struct FileSnapshot(long Length, DateTime LastWriteTimeUtc)
    {
        public static FileSnapshot From(string path)
        {
            var info = new FileInfo(path);
            return new FileSnapshot(info.Length, info.LastWriteTimeUtc);
        }
    }

    private readonly record struct CacheKey(string SourcePath, string Samples);

    private sealed class Entry
    {
        public CacheKey Key { get; }
        public string ArchivePath { get; }
        public FileSnapshot SourceSnapshot { get; }
        public FileSnapshot ArchiveSnapshot { get; }
        public IReadOnlySet<int>? SampleIds { get; }
        public readonly TaskCompletionSource<OjmArchive> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly CancellationTokenSource Cancellation = new();
        public Task<OjmArchive> Archive => Completion.Task;
        public int Users { get; set; }
        public long LastAccess { get; set; }
        public long DecodedByteLength { get; set; }

        public Entry(
            CacheKey key,
            string archivePath,
            FileSnapshot sourceSnapshot,
            FileSnapshot archiveSnapshot,
            IReadOnlySet<int>? sampleIds)
        {
            Key = key;
            ArchivePath = archivePath;
            SourceSnapshot = sourceSnapshot;
            ArchiveSnapshot = archiveSnapshot;
            SampleIds = sampleIds;
        }

        public void Cancel()
        {
            try { Cancellation.Cancel(); }
            // Completion can win the race after the last waiter decided to cancel.
            catch (ObjectDisposedException) { }
        }

        public bool Matches(
            string archivePath,
            FileSnapshot sourceSnapshot,
            FileSnapshot archiveSnapshot,
            IReadOnlySet<int>? sampleIds) =>
            string.Equals(ArchivePath, archivePath, StringComparison.OrdinalIgnoreCase)
            && SourceSnapshot == sourceSnapshot
            && ArchiveSnapshot == archiveSnapshot
            && (SampleIds == null ? sampleIds == null : sampleIds != null && SampleIds.SetEquals(sampleIds));
    }
}
