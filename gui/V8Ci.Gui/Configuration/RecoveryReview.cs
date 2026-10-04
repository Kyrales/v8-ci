using System.Collections.ObjectModel;

namespace V8Ci.Gui.Configuration;

public sealed class RecoveryReview
{
    internal DocumentSet Owner { get; }
    internal string? JournalHash { get; }
    public IReadOnlyList<ExternalComparison> Files { get; }
    public bool OriginalBackupUnavailable { get; }
    internal RecoveryReview(DocumentSet owner, string? journalHash, ExternalComparison[] files)
    {
        Owner = owner; JournalHash = journalHash;
        Files = new ReadOnlyCollection<ExternalComparison>(files);
        OriginalBackupUnavailable = owner.Recovery is null;
    }
}
