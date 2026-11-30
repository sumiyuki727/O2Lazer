using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using osu.Framework.Extensions;
using osu.Game.Database;
using osu.Game.Extensions;
using osu.Game.Models;

namespace osu.Game.Rulesets.O2Lazer.Import;

// Native Add always rehashes its input and the stored file. Its public API cannot
// accept a verified, still-locked file, so keep this reuse confined to one batch.
internal sealed class O2JamImportFiles : IDisposable
{
    private readonly RealmFileStore files;
    private readonly Dictionary<string, FileStream> verified = new(StringComparer.Ordinal);
    private readonly Dictionary<O2JamImportPlan, string[]> planHashes = new(ReferenceEqualityComparer.Instance);

    internal string[] Hashes { get; }
    internal int VerifiedCount => verified.Count;

    internal O2JamImportFiles(RealmFileStore files, IReadOnlyList<O2JamLibraryWriteRequest> requests)
    {
        this.files = files;
        foreach (var request in requests)
        {
            var plan = request.Plan;
            using var background = new MemoryStream(plan.Background, writable: false);
            planHashes[plan] = plan.Background.Length == 0
                ? [plan.SourceHash.ToLowerInvariant()]
                : [plan.SourceHash.ToLowerInvariant(), background.ComputeSHA2Hash()];
        }
        Hashes = planHashes.Values.SelectMany(hashes => hashes).Distinct(StringComparer.Ordinal).ToArray();
    }

    internal IReadOnlyList<string> For(O2JamImportPlan plan) => planHashes[plan];

    internal void Prepare(CancellationToken cancellationToken)
    {
        // Storage may be wrapped by OsuStorage. Use its public stream and physical path,
        // then acquire our own Windows sharing guarantee without unwrapping private state.
        // POSIX permits unlinking an open file; retain native commit-time checks there.
        if (!OperatingSystem.IsWindows())
            return;
        foreach (var hash in Hashes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = new RealmFile { Hash = hash }.GetStoragePath();
            if (!files.Storage.Exists(path))
                continue;
            using var stream = files.Storage.GetStream(path, FileAccess.Read, FileMode.Open);
            if (stream?.GetType() != typeof(FileStream) || stream.CanWrite
                || !string.Equals(Path.GetFullPath(((FileStream)stream).Name), Path.GetFullPath(files.Storage.GetFullPath(path)), StringComparison.OrdinalIgnoreCase))
                continue;
            FileStream? guard = new(((FileStream)stream).Name, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                if (guard.ComputeSHA2Hash() == hash)
                {
                    verified.Add(hash, guard);
                    guard = null;
                }
            }
            finally { guard?.Dispose(); }
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    internal bool IsVerified(string hash) => verified.TryGetValue(hash, out var guard)
        && string.Equals(Path.GetFullPath(guard.Name), Path.GetFullPath(files.Storage.GetFullPath(
            new RealmFile { Hash = hash }.GetStoragePath())), StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        foreach (var stream in verified.Values)
            stream.Dispose();
        verified.Clear();
    }
}
