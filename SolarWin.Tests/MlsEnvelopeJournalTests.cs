using SolarWin.Services;

namespace SolarWin.Tests;

public sealed class MlsEnvelopeJournalTests
{
    [Fact]
    public void RestartRetainsAppliedReceiptUntilAcknowledged()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            var id = Guid.NewGuid();
            var journal = new MlsEnvelopeJournal(path);
            journal.Mark(id, false);
            Assert.True(new MlsEnvelopeJournal(path).IsUncertain(id));
            journal.Mark(id, true);
            var reopened = new MlsEnvelopeJournal(path);
            Assert.True(reopened.IsApplied(id));
            Assert.False(reopened.IsUncertain(id));
            reopened.Remove(id);
            Assert.False(new MlsEnvelopeJournal(path).IsApplied(id));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void CorruptReceiptStoreFailsClosed()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json");
        try
        {
            File.WriteAllText(path, "{truncated");
            Assert.Throws<System.Text.Json.JsonException>(() => new MlsEnvelopeJournal(path));
        }
        finally { File.Delete(path); }
    }
}
