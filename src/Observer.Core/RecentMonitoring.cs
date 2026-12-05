namespace Observer.Core;

/// <summary>Coverage of a separate recent query lane; it never implies that older history is complete.</summary>
public sealed record RecentAddressState(string ScopeId, long FromUtc, long CoveredUtc, long BoundaryHeight,
    string BoundaryHash, long LastCheckedUtc, long LastCompleteUtc, string State, string Error,
    long NextAttemptUtc, string ConnectionStamp);
