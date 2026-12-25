namespace FF.AgentCollaboration.Domain;

internal sealed record OutputCleanupEntry(
    string Path,
    string Name,
    bool IsDirectory,
    long Bytes,
    int FileCount,
    DateTime ModifiedUtc,
    string Category,
    string Reason,
    bool DefaultSelected);

internal sealed record OutputCleanupPreview(
    string Token,
    string Project,
    string Folder,
    int Days,
    long TotalBytes,
    int CleanCount,
    long CleanBytes,
    int ConfirmCount,
    long ConfirmBytes,
    int KeepCount,
    long KeepBytes,
    OutputCleanupEntry[] Items,
    bool Truncated);

internal sealed record OutputCleanupResult(
    int Deleted,
    long FreedBytes,
    int Failed,
    string[] Errors);
