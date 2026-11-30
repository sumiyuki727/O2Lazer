using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Game.Rulesets.O2Lazer.Import;

namespace osu.Game.Rulesets.O2Lazer.Tests.Normal.Clean;

public partial class O2JamImportServiceTest
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task GameplayPausesAtTheNextImportBatchWithoutHoldingAWrite(bool cancel)
    {
        var paths = Enumerable.Range(0, 17).Select(createSource).ToArray();
        var paused = 0;
        using var entered = new ManualResetEventSlim();
        using var committed = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        using var work = new O2JamLibraryWorkGate(() =>
        {
            if (Volatile.Read(ref paused) == 0) return false;
            entered.Set();
            return true;
        });
        var writer = new FakeWriter { Writing = _ => Volatile.Write(ref paused, 1) };
        var service = new O2JamImportService(new O2JamImportPlanner(), writer, _ => { }, work: work);
        var task = Task.Run(() => service.Refresh(paths, new Dictionary<string, O2JamImportedSource>(), null, null, cancellation.Token,
            null, committed: _ => committed.Set()));
        try
        {
            Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(committed.Wait(TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(await Task.WhenAny(task, Task.Delay(100)), Is.Not.SameAs(task));
            Assert.That(writer.Requests, Has.Count.EqualTo(16));
            Assert.That(writer.MissingChecks, Is.Zero);
            writer.Writing = null;
            if (cancel)
            {
                cancellation.Cancel();
                var failure = Assert.ThrowsAsync<O2JamImportCancelledException>(async () => await task.WaitAsync(TimeSpan.FromSeconds(5)))!;
                Assert.That(failure.Summary.Imported, Is.EqualTo(16));
                Assert.That(writer.Requests, Has.Count.EqualTo(16));
                Assert.That(writer.MissingChecks, Is.Zero);
            }
            else
            {
                Volatile.Write(ref paused, 0);
                var summary = await task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.That(summary.Imported, Is.EqualTo(17));
                Assert.That(summary.Failed, Is.Zero);
                Assert.That(writer.BatchSizes, Is.EqualTo(new[] { 16, 1 }));
            }
        }
        finally
        {
            writer.Writing = null;
            Volatile.Write(ref paused, 0);
            cancellation.Cancel();
            try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) { }
        }
    }
}
