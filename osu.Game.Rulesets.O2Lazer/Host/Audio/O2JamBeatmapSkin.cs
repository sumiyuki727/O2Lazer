using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using O2Jam.Formats.Ojm;
using osu.Framework.Audio;
using osu.Framework.Audio.Sample;
using osu.Framework.Audio.Track;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Textures;
using osu.Framework.Logging;
using osu.Game.Audio;
using osu.Game.Rulesets.O2Lazer.Beatmaps;
using osu.Game.Skinning;

namespace osu.Game.Rulesets.O2Lazer.Audio;

public interface IO2JamPlaybackResource
{
    bool IsReadyForScheduling => true;

    bool ContainsSample(int sampleId);

    bool TryGetAutomaticSampleStreaming(int sampleId, out bool streamed)
    {
        streamed = false;
        return true;
    }

    bool IsSampleReady(int sampleId) => true;

    bool IsBackgroundTrackReady(int sampleId) => true;

    void PrefetchBackgroundTrack(int sampleId) => _ = IsBackgroundTrackReady(sampleId);

    void PrefetchSample(int sampleId) => _ = IsSampleReady(sampleId);

    // False means asynchronous discovery is pending; zero means absent or unsupported.
    bool TryGetSampleLength(int sampleId, out double length)
    {
        length = 0;
        return true;
    }

    ISample? GetSample(ISampleInfo sampleInfo);

    Track? GetBackgroundTrack(int sampleId);
}

/// <summary>
/// A sample-only beatmap skin. Visual and configuration lookups deliberately fall through to the selected mania skin.
/// </summary>
public sealed class O2JamBeatmapSkin : ISkin, IO2JamPlaybackResource, IO2JamPlaybackLeaseSource, IDisposable
{
    private const long streamed_automatic_sample_threshold = 512 * 1024;
    private const int concurrent_preloads = 4;

    private static readonly O2JamPreloadScheduler preloads = new(concurrent_preloads);

    private readonly AudioManager audioManager;
    private readonly Task<OjmArchive> archiveTask;
    private readonly IDisposable? archiveOwner;
    private readonly object leaseLock = new();
    private readonly object resourceLock = new();
    private readonly CancellationTokenSource preloadCancellation = new();
    private readonly Dictionary<int, O2JamPreloadScheduler.Preparation<Track?>> prefetchedBackgroundTracks = [];
    private readonly Dictionary<int, SamplePreparation> prefetchedSamples = [];
    private readonly HashSet<int> requestedBackgroundTracks = [];
    private readonly HashSet<int> requestedSamples = [];
    private readonly HashSet<int> requestedAutomaticSamples = [];
    private readonly HashSet<int> urgentBackgroundTracks = [];
    private readonly HashSet<int> urgentSamples = [];

    private OjmArchive? archive;
    private ISampleStore? samples;
    private ITrackStore? backgroundTracks;
    private O2JamAudioPreparationHost? audioHost;
    private O2JamPreviewSchedule? pendingPreview;
    private double pendingPreviewHorizon;

    private int playbackLeases;
    private bool disposeRequested;
    private bool resourcesDisposed;
    private bool archiveCompletionObserved;
    private volatile bool allowJudgementKeySounds = true;

    internal bool AllowJudgementKeySounds
    {
        get => allowJudgementKeySounds;
        set => allowJudgementKeySounds = value;
    }

    public O2JamBeatmapSkin(OjmArchive archive, AudioManager audioManager)
        : this(Task.FromResult(archive), audioManager)
    {
    }

    internal O2JamBeatmapSkin(Task<OjmArchive> archiveTask, AudioManager audioManager, IDisposable? archiveOwner = null)
    {
        this.audioManager = audioManager;
        this.archiveTask = archiveTask;
        this.archiveOwner = archiveOwner;
    }

    public Drawable? GetDrawableComponent(ISkinComponentLookup lookup) => null;

    public Texture? GetTexture(string componentName, WrapMode wrapModeS, WrapMode wrapModeT) => null;

    public bool ContainsSample(int sampleId) => tryEnsureResources() && archive!.Samples.ContainsKey(sampleId);

    public bool IsReadyForScheduling => tryEnsureResources();

    public bool TryGetAutomaticSampleStreaming(int sampleId, out bool streamed)
    {
        streamed = false;
        lock (resourceLock)
        {
            if (!tryEnsureResources())
                return false;

            if (archive!.TryGetSample(sampleId, out var sample))
                streamed = sample.ByteLength >= streamed_automatic_sample_threshold;

            return true;
        }
    }

    public bool IsSampleReady(int sampleId)
    {
        PrefetchSamples([sampleId], true);

        lock (resourceLock)
        {
            if (!tryEnsureResources())
                return false;

            return !archive!.Samples.ContainsKey(sampleId)
                   || prefetchedSamples.TryGetValue(sampleId, out var preparation)
                   && preparation.Task.IsCompleted;
        }
    }

    public bool IsBackgroundTrackReady(int sampleId)
    {
        PrefetchBackgroundTracks([sampleId], true);

        lock (resourceLock)
        {
            if (!tryEnsureResources())
                return false;

            return !archive!.Samples.ContainsKey(sampleId)
                   || prefetchedBackgroundTracks.TryGetValue(sampleId, out var preparation) && preparation.Task.IsCompleted;
        }
    }

    public void PrefetchBackgroundTrack(int sampleId) => PrefetchBackgroundTracks([sampleId]);

    public void PrefetchSample(int sampleId) => PrefetchSamples([sampleId]);

    public bool TryGetSampleLength(int sampleId, out double length)
    {
        length = 0;
        // Use native SampleStore's cached decoder metadata; never decode or wait on the audio thread.
        PrefetchSamples([sampleId]);
        lock (resourceLock)
        {
            if (!tryEnsureResources())
                return false;
            if (!archive!.Samples.ContainsKey(sampleId))
                return true;
            if (!prefetchedSamples.TryGetValue(sampleId, out var preparation) || !preparation.Task.IsCompleted)
                return false;
            if (!preparation.Task.IsCompletedSuccessfully || preparation.Task.Result == null)
                return true;
            var sample = preparation.Task.Result;
            if (!sample.IsLoaded)
                return true;
            length = sample.Length;
            return true;
        }
    }

    public ISample? GetSample(ISampleInfo sampleInfo)
    {
        ensureResources();

        if (sampleInfo is O2JamHitSampleInfo o2Sample)
        {
            // Gameplay skin lookup must retain the sample even if native decoding is still queued.
            // Returning null here would cache permanent silence in the drawable hit object.
            PrefetchSamples([o2Sample.SampleId], true);

            SamplePreparation? prefetched;
            lock (resourceLock)
                prefetchedSamples.TryGetValue(o2Sample.SampleId, out prefetched);

            if (prefetched != null)
            {
                try
                {
                    var prepared = prefetched.Acquired.GetAwaiter().GetResult();
                    // Native DrawableSample owns and disposes the sample returned by skin lookup.
                    // Keep the readiness probe private; SampleStore.Get creates an independent
                    // instance backed by the already-preloaded factory, without decoding again.
                    return prepared == null ? null : samples!.Get(prepared.Name);
                }
                catch (Exception exception)
                {
                    Logger.Error(exception, $"O2Lazer could not prepare OJM sample {o2Sample.SampleId}.");
                    return null;
                }
            }
        }

        foreach (var lookup in sampleInfo.LookupNames)
        {
            var sample = samples!.Get(lookup);
            if (sample != null)
                return sample;
        }

        return null;
    }

    public Track? GetBackgroundTrack(int sampleId)
    {
        if (!IsBackgroundTrackReady(sampleId))
            return null;

        O2JamPreloadScheduler.Preparation<Track?>? prefetched;
        lock (resourceLock)
        {
            prefetchedBackgroundTracks.Remove(sampleId, out prefetched);
        }

        try
        {
            return prefetched?.Task.GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            Logger.Error(exception, $"O2Lazer could not prepare OJM background track {sampleId}.");
            return null;
        }
    }

    internal void PrefetchBackgroundTracks(IEnumerable<int> sampleIds, bool prioritise = false)
    {
        lock (resourceLock)
        {
            foreach (var sampleId in sampleIds)
            {
                requestedBackgroundTracks.Add(sampleId);
                if (prioritise)
                    urgentBackgroundTracks.Add(sampleId);
            }

            if (tryEnsureResources())
                startRequestedPrefetches();
        }
    }

    internal void PrefetchSamples(IEnumerable<int> sampleIds, bool prioritise = false)
    {
        lock (resourceLock)
        {
            foreach (var sampleId in sampleIds)
            {
                requestedSamples.Add(sampleId);
                if (prioritise)
                    urgentSamples.Add(sampleId);
            }

            if (tryEnsureResources())
                startRequestedPrefetches();
        }
    }

    internal void PrefetchPreview(O2JamPreviewSchedule schedule, double endTime)
    {
        lock (resourceLock)
        {
            pendingPreview = schedule;
            pendingPreviewHorizon = endTime;
            observeArchiveCompletion();

            if (tryEnsureResources())
                startRequestedPrefetches();
        }
    }

    private void collectPreviewPrefetches()
    {
        if (pendingPreview == null)
            return;
        var schedule = pendingPreview;
        pendingPreview = null;
        // Missing slots and muted events cannot choose the urgent window. Resolve the first
        // real opening after indexing, including charts whose lead-in exceeds ten seconds.
        var first = schedule.PreviewEvents.FirstOrDefault(evt => evt.Volume > 0 && archive!.Samples.ContainsKey(evt.SampleId));
        var startupEnd = first.Time + 500;
        var endTime = Math.Max(pendingPreviewHorizon, first.Time + pendingPreviewHorizon);
        foreach (var evt in schedule.BackgroundEvents.TakeWhile(evt => evt.Time <= endTime))
        {
            requestedBackgroundTracks.Add(evt.SampleId);
            if (evt.Volume > 0 && evt.Time <= startupEnd)
                urgentBackgroundTracks.Add(evt.SampleId);
        }
        foreach (var evt in schedule.PreviewEvents.TakeWhile(evt => evt.Time <= endTime).Where(evt => evt.IsKeySound))
        {
            if (evt.IsAutomatic)
                requestedAutomaticSamples.Add(evt.SampleId);
            else
                requestedSamples.Add(evt.SampleId);
            if (evt.Volume > 0 && evt.Time <= startupEnd)
            {
                urgentSamples.Add(evt.SampleId);
                if (evt.IsAutomatic)
                    urgentBackgroundTracks.Add(evt.SampleId);
            }
        }
    }

    public IBindable<TValue>? GetConfig<TLookup, TValue>(TLookup lookup)
        where TLookup : notnull
        where TValue : notnull => null;

    IDisposable IO2JamPlaybackLeaseSource.AcquirePlaybackLease()
    {
        lock (leaseLock)
        {
            ObjectDisposedException.ThrowIf(disposeRequested || resourcesDisposed, this);
            playbackLeases++;
        }

        return new PlaybackLease(this);
    }

    public void Dispose()
    {
        lock (leaseLock)
            disposeRequested = true;

        tryDisposeResources();
    }

    private void releasePlaybackLease()
    {
        lock (leaseLock)
            playbackLeases--;

        tryDisposeResources();
    }

    private void tryDisposeResources()
    {
        lock (resourceLock)
        {
            lock (leaseLock)
            {
                if (!disposeRequested || playbackLeases > 0 || resourcesDisposed)
                    return;

                resourcesDisposed = true;
            }

            preloadCancellation.Cancel();
            audioHost?.Close();
            preloadCancellation.Dispose();
            // A cache eviction cannot cancel an index still needed by a live preview or
            // gameplay lease. Release that ownership only with the actual skin resources.
            archiveOwner?.Dispose();
        }

        GC.KeepAlive(audioManager);
    }

    private bool tryEnsureResources()
    {
        lock (resourceLock)
        {
            lock (leaseLock)
            {
                if (resourcesDisposed)
                    return false;
            }

            if (backgroundTracks != null)
                return true;

            if (!archiveTask.IsCompleted)
                return false;

            try
            {
                archive = archiveTask.GetAwaiter().GetResult();
            }
            catch (Exception exception)
            {
                Logger.Error(exception, "O2Lazer could not index the selected OJM archive.");
                archive = new OjmArchive(new Dictionary<int, OjmSample>());
            }

            initialiseResourceStores();
            startRequestedPrefetches();
            return true;
        }
    }

    private void ensureResources()
    {
        if (tryEnsureResources())
            return;

        // This fallback is for gameplay skin lookups. Preview playback always checks readiness
        // first, so it never waits for archive I/O on the audio thread.
        try
        {
            archiveTask.GetAwaiter().GetResult();
        }
        catch
        {
            // tryEnsureResources logs the failure and supplies the empty archive.
        }

        if (!tryEnsureResources())
            throw new ObjectDisposedException(nameof(O2JamBeatmapSkin));
    }

    private void initialiseResourceStores()
    {
        if (backgroundTracks != null)
            return;

        var resources = new O2JamArchiveResourceStore(archive!);
        samples = audioManager.GetSampleStore(resources, audioManager.TrackMixer);
        samples.AddExtension("ogg");
        samples.PlaybackConcurrency = 32;
        backgroundTracks = audioManager.GetTrackStore(resources, audioManager.TrackMixer);

        // GetSampleStore() normally nests the store below the global sample store. Move it to a
        // non-adjustable host so O2Jam music layers never inherit FrameworkSetting.VolumeEffect.
        var parent = (AudioCollectionManager<AdjustableAudioComponent>)audioManager.Samples;
        parent.RemoveItem((AdjustableAudioComponent)samples);
        // Preserve native master adjustments (including inactive-window dimming), while
        // bypassing only the global effect store rather than bypassing master policy too.
        samples.AddAdjustment(AdjustableProperty.Volume, audioManager.AggregateVolume);
        samples.AddAdjustment(AdjustableProperty.Volume, audioManager.VolumeTrack);
        audioManager.AddItem(audioHost = new O2JamAudioPreparationHost(samples, backgroundTracks));
    }

    private void startRequestedPrefetches()
    {
        if (backgroundTracks == null || samples == null)
            return;

        collectPreviewPrefetches();
        classifyAutomaticSamples();

        using var batch = preloads.BeginBatch();
        for (var priority = 1; priority >= 0; priority--)
        {
            var prioritise = priority == 1;

            foreach (var sampleId in requestedBackgroundTracks)
            {
                if (urgentBackgroundTracks.Contains(sampleId) != prioritise)
                    continue;
                if (!archive!.Samples.ContainsKey(sampleId))
                    continue;

                if (prefetchedBackgroundTracks.TryGetValue(sampleId, out var existing))
                {
                    if (urgentBackgroundTracks.Contains(sampleId))
                        existing.Prioritise();
                    continue;
                }

                var preparation = preloads.Schedule(
                    token => audioHost!.PrepareTrackAsync($"o2jam/{sampleId}", token),
                    preloadCancellation.Token, urgentBackgroundTracks.Contains(sampleId));
                prefetchedBackgroundTracks[sampleId] = preparation;
                observeFailure(preparation.Task);
            }
            foreach (var sampleId in requestedSamples)
            {
                if (urgentSamples.Contains(sampleId) != prioritise)
                    continue;
                if (!archive!.Samples.ContainsKey(sampleId))
                    continue;

                if (prefetchedSamples.TryGetValue(sampleId, out var existing))
                {
                    if (urgentSamples.Contains(sampleId))
                        existing.Prioritise();
                    continue;
                }

                var acquired = new TaskCompletionSource<Sample?>(TaskCreationOptions.RunContinuationsAsynchronously);
                var preparation = preloads.Schedule(token => audioHost!.PrepareSampleAsync($"o2jam/{sampleId}", token, acquired),
                    preloadCancellation.Token, urgentSamples.Contains(sampleId));
                prefetchedSamples[sampleId] = new SamplePreparation(acquired.Task, preparation);
                // Queued cancellation must settle lookup too, even if the native host was never entered.
                _ = preparation.Task.ContinueWith(completed =>
                {
                    if (completed.IsCanceled)
                        acquired.TrySetCanceled();
                    else if (completed.IsFaulted)
                        acquired.TrySetException(completed.Exception!.InnerExceptions);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                observeFailure(acquired.Task);
                observeFailure(preparation.Task);
            }
        }
        requestedBackgroundTracks.Clear();
        urgentBackgroundTracks.Clear();
        requestedSamples.Clear();
        urgentSamples.Clear();
    }

    private sealed class SamplePreparation(Task<Sample?> acquired, O2JamPreloadScheduler.Preparation<Sample?> ready)
    {
        internal Task<Sample?> Acquired => acquired;
        internal Task<Sample?> Task => ready.Task;
        internal void Prioritise() => ready.Prioritise();
    }

    private void classifyAutomaticSamples()
    {
        foreach (var sampleId in requestedAutomaticSamples)
        {
            if (!archive!.TryGetSample(sampleId, out var sample))
                continue;

            if (sample.ByteLength >= streamed_automatic_sample_threshold)
                requestedBackgroundTracks.Add(sampleId);
            else
                requestedSamples.Add(sampleId);
        }

        requestedAutomaticSamples.Clear();
    }

    private void observeArchiveCompletion()
    {
        if (archiveCompletionObserved)
            return;

        archiveCompletionObserved = true;
        _ = archiveTask.ContinueWith(
            completedTask =>
            {
                lock (leaseLock)
                {
                    if (disposeRequested || resourcesDisposed)
                        return;
                }

                _ = tryEnsureResources();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void observeFailure<T>(Task<T> task) => _ = task.ContinueWith(
        completed => _ = completed.Exception,
        CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
        TaskScheduler.Default);

    private sealed class PlaybackLease(O2JamBeatmapSkin owner) : IDisposable
    {
        private O2JamBeatmapSkin? owner = owner;

        public void Dispose() => Interlocked.Exchange(ref owner, null)?.releasePlaybackLease();
    }
}
