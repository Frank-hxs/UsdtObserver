namespace Observer.Core;

public sealed record FollowOptions(bool Enabled = true, int WindowMinutes = 1440, int MaxPending = 1000, int TargetsPerRound = 4, int PollSeconds = 30, int CObservationMinutes = 5)
{
    public FollowOptions Validate()
    {
        if (CObservationMinutes is < 1 or > 1440) throw new FormatException("C观察时长必须为1–1440分钟，默认5分钟");
        if (WindowMinutes is < 1 or > 10080 || MaxPending is < 10 or > 10000 || TargetsPerRound is < 1 or > 8 || PollSeconds is < 10 or > 3600)
            throw new FormatException("跟踪窗口 1–10080 分钟、待跟踪线索上限 10–10000、每轮地址 1–8、轮询 10–3600 秒");
        return this;
    }
}
public sealed record FollowWork(string ScopeId, MonitorConfig Config, long UntilUtc);
public sealed record FollowTargetRow(long Id, string WatchId, string Label, string A, string B, string FirstHash, string FirstAmount,
    string FirstTime, string Until, string State, string Coverage, int Outgoing, string Error);
public sealed record FollowPathRow(string A, string B, string C, string FirstHash, string SecondHash, string FirstTime, string SecondTime,
    string FirstAmount, string SecondAmount, string Observation = "", string Deadline = "", string ReasonHash = "", string ReasonAddress = "", long SecondHeight = 0, string CCoverage = "", string CError = "", string BCoverage = "", string BError = "", string Progress = "")
{
    public long EventId { get; init; }
    public long SecondUtc { get; init; }
}
public sealed record FollowSummary(int Targets, int Pending, int DiscoveryLimited, int CPending = 0, bool CAtCapacity = false);
