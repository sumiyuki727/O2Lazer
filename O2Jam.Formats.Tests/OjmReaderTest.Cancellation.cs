using System;
using System.Threading;
using NUnit.Framework;
using O2Jam.Formats.Ojm;

namespace osu.Game.Rulesets.O2Lazer.Tests.Normal.Clean;

public partial class OjmReaderTest
{
    [Test]
    public void CancelledLazyIndexDoesNotOpenTheSource()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.Throws<OperationCanceledException>(() => new OjmReader().ReadLazy("nonexistent-index.ojm", null, cancellation.Token));
    }

    [TestCase("OJM")]
    [TestCase("OMC")]
    [TestCase("M30")]
    public void CompletedLazyPayloadsDoNotDependOnTheIndexCancellationToken(string format)
    {
        withArchive(format, (path, _) =>
        {
            using var cancellation = new CancellationTokenSource();
            var archive = new OjmReader().ReadLazy(path, null, cancellation.Token);
            cancellation.Cancel();
            Assert.That(archive.Samples[0].Data, Is.Not.Empty);
            Assert.That(archive.IsSourceInvalidated, Is.False);
        });
    }
}
