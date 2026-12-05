using Microsoft.Data.Sqlite;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed partial class ObserverStore
{
    private string _recentRuntimeError = "";
    internal void SetRecentRuntimeError(string value) => Volatile.Write(ref _recentRuntimeError, value);
    public long CanonicalRevision() { using var c = Open(); return SettingNumber(c, null, "CanonicalRevision"); }

    public async Task DiscoverRecentFollowLinksAsync(string dataId, IReadOnlyList<Transfer> events, CancellationToken token)
    {
        if (events.Count == 0) return;
        await _writer.WaitAsync(token);
        try
        {
            using var c = Open(); using var tx = c.BeginTransaction(); var options = ReadFollowOptions(c, tx);
            if (!options.Enabled) return;
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var floor = Math.Max(now - 300000L, SettingNumber(c, tx, "FollowClearedBeforeUtc") + 1);
            var watches = Configs().Where(w => w.Enabled && w.Chain == Chain.Tron && DataId(w.Id) == dataId).ToArray();
            foreach (var watch in watches)
                foreach (var seed in events.Where(e => e.MonitorId == dataId && e.From == watch.Address && e.To != e.From && Amount.Parse(e.RawAmount) > 0 && e.TimeUtc >= floor && e.Height >= watch.StartBlock).OrderByDescending(e => e.TimeUtc).Take(50))
                {
                    token.ThrowIfCancellationRequested();
                    using var verify = c.CreateCommand(); verify.Transaction = tx;
                    verify.CommandText = "SELECT MonitorId,Height,BlockHash,TxHash,Ordinal,Sender,Recipient,Amount,TimeUtc,TxIndex FROM Events WHERE EventKey=$key";
                    verify.Parameters.AddWithValue("$key", seed.Key);
                    Transfer canonical;
                    using (var r = verify.ExecuteReader())
                    {
                        if (!r.Read()) continue;
                        canonical = new(seed.Key, r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetInt32(4), r.GetString(5), r.GetString(6), r.GetString(7), r.GetInt64(8), r.GetInt32(9));
                    }
                    if (canonical.MonitorId != seed.MonitorId || canonical.Height != seed.Height || canonical.BlockHash != seed.BlockHash ||
                        canonical.TxHash != seed.TxHash || canonical.Ordinal != seed.Ordinal || canonical.From != seed.From || canonical.To != seed.To ||
                        canonical.RawAmount != Amount.Parse(seed.RawAmount).ToString(System.Globalization.CultureInfo.InvariantCulture) || canonical.TimeUtc != seed.TimeUtc) continue;
                    if (!TryEnqueueFollow(c, tx, watch, canonical, options, now, true, realtime: true))
                    { SetRecentRuntimeError("近期交易已入库；实时跟踪队列已满，等待空位或调整上限"); break; }
                }
            token.ThrowIfCancellationRequested(); tx.Commit();
        }
        finally { _writer.Release(); }
    }
}
