namespace DocuPack.Core.Models;

public sealed record SyncProgress(
    int CurrentIndex,
    int TotalFiles,
    string CurrentFile,
    string Status
);

public sealed class SyncReport
{
    public int AddedCount { get; set; }
    public int UpdatedCount { get; set; }
    public int DeletedCount { get; set; }
    public int SkippedCount { get; set; }
    public TimeSpan Elapsed { get; set; }
}