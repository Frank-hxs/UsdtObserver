namespace Observer.Core;

[Flags]
public enum DataClearScope { Tracking = 1, Risks = 2, Notifications = 4, Observations = 8, AllResults = 15 }

public sealed record CleanupPreview(DataClearScope Scope, long FollowLinks, long CObservations, long Risks, long Alerts, long Observations)
{
    public long Total => FollowLinks + CObservations + Risks + Alerts + Observations;
}
public sealed record CleanupReceipt(DataClearScope Scope, long Deleted, long CompletedUtc, string BackupPath);
