using Observer.Core;

namespace Observer.Infrastructure;

public sealed class WalletTransferSync(WalletHistoryStore ledger, Func<long?, int, CancellationToken, Task<MainWalletPage>> wallets,
    Func<NodeConnection?> connection, IChainReader chain, IAddressHistoryReader history)
{
    public async Task<(int Wallets, bool More, int Incomplete)> ReadRoundAsync(CancellationToken token, bool force = false)
    {
        long? after = null;
        NodeConnection? node = null;
        BlockHeader? boundary = null;
        var more = false;
        var count = 0;
        var incomplete = 0;
        do
        {
            var entries = await wallets(after, 50, token).ConfigureAwait(false);
            foreach (var owner in entries.Rows)
            {
                token.ThrowIfCancellationRequested();
                if (owner.Chain != Chain.Tron) continue;
                node ??= connection() ?? throw new InvalidOperationException("请在节点设置中配置 TRON 主网");
                var config = new MonitorConfig("main-wallet-history", "", Chain.Tron, node.Endpoint, MainWalletAsset.TronUsdt,
                    owner.Address, 6, 0, ApiKey: node.ApiKey);
                if (boundary == null)
                {
                    var height = await chain.GetHeadAsync(config, token).ConfigureAwait(false);
                    boundary = await chain.ReadHeaderAsync(config, height, token).ConfigureAwait(false);
                }
                var cursor = await ledger.ReadCursorAsync(owner, token).ConfigureAwait(false);
                var stamp = ObserverStore.ConnectionStamp(config);
                bool resume = cursor.Fingerprint.Length > 0 && cursor.SourceStamp == stamp;
                long until = resume ? cursor.ToUtc : boundary.TimeUtc - Math.Max(0, node.IndexLagSeconds) * 1000L;
                var from = Math.Max(owner.ImportedUtc, cursor.FromUtc);
                count++;
                if (until < from || until > boundary.TimeUtc) continue;
                if (!force && cursor.SourceStamp == stamp && cursor.Fingerprint.Length == 0 && until - cursor.ToUtc < 120_000) continue;
                var window = new AddressWindow(owner.Address, config, from, until, boundary.Height, boundary.Hash,
                    resume ? cursor.Fingerprint : null, NewestFirst: true, OutgoingOnly: true);
                AddressHistoryPage page;
                try { page = await history.ReadPageAsync(window, token).ConfigureAwait(false); }
                catch (HttpRequestException e) when (resume && e.StatusCode is System.Net.HttpStatusCode.BadRequest or System.Net.HttpStatusCode.Gone)
                {
                    // A provider can expire a fingerprint. Keep the same lower bound and re-read with event deduplication.
                    await ledger.CommitPageAsync(owner, cursor, cursor with { Fingerprint = "", ToUtc = 0 }, [], token).ConfigureAwait(false);
                    incomplete++; continue;
                }
                catch (InvalidDataException) { incomplete++; continue; }
                if (page.Events.Any(e => e.From != owner.Address || e.Height < 0 || e.Height > boundary.Height ||
                        e.TimeUtc < from || e.TimeUtc > until))
                {
                    incomplete++; continue;
                }
                var pending = !string.IsNullOrEmpty(page.NextFingerprint);
                if (pending && page.NextFingerprint == window.Fingerprint) { incomplete++; continue; }
                var nextFrom = pending ? from : Math.Max(from, until - Math.Max(60, node.OverlapSeconds) * 1000L);
                var next = new WalletHistoryCursor(nextFrom, until, page.NextFingerprint ?? "", stamp, cursor.Revision + 1);
                await ledger.CommitPageAsync(owner, cursor, next, page.Events, token).ConfigureAwait(false);
                more |= pending;
            }
            after = entries.NextCursor;
        } while (after != null);
        return (count, more, incomplete);
    }
}
