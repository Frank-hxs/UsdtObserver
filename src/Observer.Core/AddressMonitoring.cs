namespace Observer.Core;

public sealed record AddressWindow(string ScopeId, MonitorConfig Config, long FromUtc, long ToUtc,
    long BoundaryHeight, string BoundaryHash, string? Fingerprint, int PageCount = 0, string PolicyStamp = "", bool NewestFirst = false, long Revision = 0, bool SourceFresh = true, bool OutgoingOnly = false);
public sealed record AddressHistoryPage(IReadOnlyList<Transfer> Events, string? NextFingerprint, int SourceRows);
public sealed record AddressScope(string Id, string DataId, string Address, long StartBlock, long StartUtc,
    long CoveredUtc, long BoundaryHeight, string BoundaryHash, long LastSuccessUtc, long LastPageUtc,
    string State, string LastError, long NextAttemptUtc, string ConnectionStamp = "");
public sealed record AddressQualityRow(string Address, string State, string CoveredUntil, string LastSuccess,
    string Delay, int PendingPages, string LastError)
{
    public string ScopeId { get; init; } = "";
}
public sealed record RequestQualityRow(string Node, long Requests, long Succeeded, long Failed, long RateLimited,
    int Waiting, int Active, long CacheHits, string State, string LastSuccess)
{
    public bool QuotaExhausted { get; init; }
    public bool TemporarilyRateLimited { get; init; }
    public long TodayRequests { get; init; }
    public string TodayBreakdown { get; init; } = "";
    public int WarningBudget { get; init; }
}
public interface IAddressHistoryReader
{
    Task<AddressHistoryPage> ReadPageAsync(AddressWindow window, CancellationToken token);
}
