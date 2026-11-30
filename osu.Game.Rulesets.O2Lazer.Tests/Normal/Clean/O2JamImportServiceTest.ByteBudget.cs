using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NUnit.Framework;
using osu.Game.Rulesets.O2Lazer.Host.Library;
using osu.Game.Rulesets.O2Lazer.Import;

namespace osu.Game.Rulesets.O2Lazer.Tests.Normal.Clean;

public partial class O2JamImportServiceTest
{
    [TestCase(0, new[] { 2, 2, 1 })]
    [TestCase(-1, new[] { 1, 1, 1, 1, 1 })]
    public void SourceAndBackgroundReservationsSplitAtTheByteBoundary(int adjustment, int[] expected)
    {
        var paths = Enumerable.Range(0, 5).Select(createSource).ToArray();
        var budget = 4 * new FileInfo(paths[0]).Length + adjustment;
        var writer = new FakeWriter
        {
            Writing = requests => Assert.That(requests.Sum(request =>
                request.Plan.SourceData.LongLength + request.Plan.Background.LongLength) * 2, Is.LessThanOrEqualTo(2 * budget)),
        };
        var progress = new List<(int, int)>();
        var summary = new O2JamImportService(new O2JamImportPlanner(), writer, _ => { }, preparationBatchBytes: budget)
            .Refresh(paths, new Dictionary<string, O2JamImportedSource>(), (done, total) => progress.Add((done, total)));
        Assert.Multiple(() =>
        {
            Assert.That(writer.BatchSizes, Is.EqualTo(expected));
            Assert.That(summary.Imported, Is.EqualTo(5));
            Assert.That(summary.Failed, Is.Zero);
            Assert.That(progress[^1], Is.EqualTo((5, 5)));
        });
    }

    [Test]
    public void LegalSourceAboveBatchTargetRunsAloneWithoutOverlappingItsNeighbours()
    {
        var paths = Enumerable.Range(0, 3).Select(createSource).ToArray();
        var budget = 2 * new FileInfo(paths[0]).Length;
        using (var stream = new FileStream(paths[1], FileMode.Append)) stream.Write(new byte[100]);
        var events = new List<string>();
        var planner = new O2JamImportPlanner();
        var writer = new FakeWriter { Writing = requests => events.Add($"write:{requests.Single().Plan.FileName}") };
        var service = new O2JamImportService(planner, writer, _ => { }, prepareSource: (path, source) =>
        {
            events.Add($"prepare:{Path.GetFileName(path)}");
            return planner.Create(path, source);
        }, preparationBatchBytes: budget);
        var summary = service.Import(paths);
        Assert.Multiple(() =>
        {
            Assert.That(summary.Imported, Is.EqualTo(3));
            Assert.That(summary.Failed, Is.Zero);
            Assert.That(writer.BatchSizes, Is.EqualTo(new[] { 1, 1, 1 }));
            Assert.That(events, Is.EqualTo(paths.SelectMany(path => new[] { $"prepare:{Path.GetFileName(path)}", $"write:{Path.GetFileName(path)}" })));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void FailedByteBoundedBatchDoesNotBlockLaterBatchesOrTheNextRefresh(bool failPreparation)
    {
        var paths = Enumerable.Range(0, 5).Select(createSource).ToArray();
        var planner = new O2JamImportPlanner();
        var writer = new FakeWriter { FailFirstBatch = !failPreparation };
        var fail = failPreparation;
        var service = new O2JamImportService(planner, writer, _ => { }, prepareSource: (path, source) =>
        {
            if (fail && path == paths[0])
                throw new IOException("Injected preparation failure.");
            return planner.Create(path, source);
        }, preparationBatchBytes: 4 * new FileInfo(paths[0]).Length);
        var summary = service.Import(paths);
        Assert.That(summary.Failed, Is.EqualTo(failPreparation ? 1 : 2));
        Assert.That(summary.Imported, Is.EqualTo(5 - summary.Failed));
        Assert.That(writer.MissingChecks, Is.Zero);
        fail = false;
        var retry = service.Import(paths);
        Assert.That(retry.Failed, Is.Zero);
        Assert.That(retry.Imported, Is.EqualTo(summary.Failed));
        Assert.That(writer.Content, Has.Count.EqualTo(5));
    }

    [TestCase(-1)]
    [TestCase(1)]
    public void LengthChangesAfterScanFailBeforeAllocatingAPlan(int delta)
    {
        var path = createSource(0);
        var writer = new FakeWriter();
        var errors = new List<Exception>();
        var service = new O2JamImportService(new O2JamImportPlanner(), writer);
        var summary = service.Refresh([path], new Dictionary<string, O2JamImportedSource>(), null,
            (exception, _) => errors.Add(exception), default, progress =>
            {
                if (progress.Stage == O2JamLibraryStage.ReadingSourceFiles && progress.Processed == progress.Total)
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Write);
                    stream.SetLength(stream.Length + delta);
                }
            });
        Assert.That(summary.Failed, Is.EqualTo(1));
        Assert.That(writer.Requests, Is.Empty);
        Assert.That(writer.MissingChecks, Is.Zero);
        Assert.That(errors.Single(), Is.TypeOf<IOException>());
        Assert.That(errors.Single().Message, Does.Contain("content scan"));
    }

    [Test]
    public void CompletedBatchDoesNotRetainItsArraysWhileAnIsolatedSourceIsPrepared()
    {
        var paths = Enumerable.Range(0, 2).Select(createSource).ToArray();
        var budget = 2 * new FileInfo(paths[0]).Length;
        using (var stream = new FileStream(paths[1], FileMode.Append)) stream.WriteByte(0);
        WeakReference? previous = null;
        var released = false;
        var planner = new O2JamImportPlanner();
        var service = new O2JamImportService(planner, new DiscardingBudgetWriter(), _ => { }, prepareSource: (path, source) =>
        {
            if (path == paths[1])
            {
                GC.Collect();
                released = !previous!.IsAlive;
            }
            var plan = planner.Create(path, source);
            if (path == paths[0])
                previous = new WeakReference(plan.SourceData);
            return plan;
        }, preparationBatchBytes: budget);
        Assert.That(service.Import(paths).Imported, Is.EqualTo(2));
        Assert.That(released, Is.True, "The preceding task and commit scope must release their plan arrays.");
    }

    private sealed class DiscardingBudgetWriter : IO2JamLibraryWriter
    {
        public int PendingNotifications => 0;
        public void RetryNotifications() { }
        public int MarkDeleted(IEnumerable<Guid> setIds) => 0;
        public O2JamLibraryWriteResult Write(O2JamImportPlan plan) => O2JamLibraryWriteResult.Imported;
        public IReadOnlyList<O2JamLibraryWriteResult> WriteBatch(IReadOnlyList<O2JamLibraryWriteRequest> requests, System.Threading.CancellationToken cancellationToken = default)
            => requests.Select(_ => O2JamLibraryWriteResult.Imported).ToArray();
    }
}
