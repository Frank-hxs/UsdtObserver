namespace Observer.Core;

public sealed record StrictQuietRow(
    long ObservationId, long LinkId, string WatchId, string Label, string A, string B, string C,
    string FirstHash, string SecondHash, string FirstAmount, string Amount,
    long StartedUtc, long DeadlineUtc, int WindowMinutes);

public sealed record StrictQuietCursor(long DeadlineUtc, long ObservationId);

public sealed record StrictQuietPageResult(IReadOnlyList<StrictQuietRow> Rows, StrictQuietCursor? NextCursor)
{
    public bool HasNext => NextCursor != null;
}
