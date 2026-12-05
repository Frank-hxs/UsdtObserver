namespace Observer.Core;

/// <summary>A bounded, fixed observation window shared by cases querying the same address.</summary>
public sealed record CObservationProbe(string ScopeId, MonitorConfig Config, long FromUtc, long UntilUtc,
    IReadOnlyList<long> ObservationIds);
