using System.Globalization;
using Observer.Core;

namespace Observer.Desktop;

internal sealed class SessionObservationHistory(long sessionStartUtc)
{
    private const int Capacity = 100;
    private readonly object _gate = new();
    private readonly Dictionary<long, DisbursementRow> _rows = [];
    private long _sequence, _clearedThrough, _evictedStart, _evictedId;

    internal IReadOnlyList<StrictQuietRow> Capture(IReadOnlyList<StrictQuietRow> source, DisbursementOptions options)
    {
        lock (_gate)
        {
            var added = new HashSet<long>();
            foreach (var row in source.OrderBy(r => r.StartedUtc).ThenBy(r => r.ObservationId))
            {
                if (row.ObservationId <= 0 || row.StartedUtc < sessionStartUtc || row.DeadlineUtc <= _clearedThrough ||
                    (row.StartedUtc, row.ObservationId).CompareTo((_evictedStart, _evictedId)) <= 0 ||
                    _rows.ContainsKey(row.ObservationId) ||
                    !decimal.TryParse(row.Amount, NumberStyles.Number, CultureInfo.InvariantCulture, out var received)) continue;
                var planned = options.AmountMode == DisbursementAmountMode.FollowC ? received * options.FollowPercent / 100m : options.FixedAmount;
                _rows.Add(row.ObservationId, new(-++_sequence, row.ObservationId, row.Label, row.C, row.B, received,
                    decimal.Round(planned, 6, MidpointRounding.AwayFromZero), options.AmountMode, DisbursementState.Observed,
                    "", "", "", 0, 0, "", "", row.StartedUtc, 0, 0, 0, 0, 0, row.DeadlineUtc));
                added.Add(row.ObservationId);
            }
            foreach (var old in _rows.Values.OrderByDescending(r => r.CreatedUtc).ThenByDescending(r => r.ObservationId)
                         .Skip(Capacity).ToArray())
            {
                if ((old.CreatedUtc, old.ObservationId).CompareTo((_evictedStart, _evictedId)) > 0)
                    (_evictedStart, _evictedId) = (old.CreatedUtc, old.ObservationId);
                _rows.Remove(old.ObservationId);
            }
            return source.Where(r => added.Remove(r.ObservationId) && _rows.ContainsKey(r.ObservationId)).ToArray();
        }
    }

    internal void LookupFailed(long observationId, string reason)
    {
        lock (_gate)
            if (_rows.TryGetValue(observationId, out var row) && row.State == DisbursementState.Observed)
                _rows[observationId] = row with { State = DisbursementState.Unmatched, Error = reason,
                    UpdatedUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
    }

    internal bool IsPending(long observationId)
    {
        lock (_gate) return _rows.TryGetValue(observationId, out var row) && row.State == DisbursementState.Observed;
    }

    internal IReadOnlyList<DisbursementRow> FailedPage(long before, int take)
    {
        lock (_gate)
            return _rows.Values.Where(r => r.State == DisbursementState.Unmatched && -r.Id < before)
                .OrderBy(r => r.Id).Take(take).ToArray();
    }

    internal void Dismiss(DisbursementRow row)
    {
        lock (_gate)
            if (_rows.TryGetValue(row.ObservationId, out var current) && current.Id == row.Id)
                _rows[row.ObservationId] = current with { State = DisbursementState.Cancelled };
    }

    internal (long Sequence, long Clock) Snapshot()
    {
        lock (_gate) return (_sequence, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    internal void Clear((long Sequence, long Clock) snapshot)
    {
        lock (_gate)
        {
            _clearedThrough = Math.Max(_clearedThrough, snapshot.Clock);
            foreach (var row in _rows.Values.Where(r => -r.Id <= snapshot.Sequence).ToArray())
            {
                if ((row.CreatedUtc, row.ObservationId).CompareTo((_evictedStart, _evictedId)) > 0)
                    (_evictedStart, _evictedId) = (row.CreatedUtc, row.ObservationId);
                _rows.Remove(row.ObservationId);
            }
        }
    }
}
