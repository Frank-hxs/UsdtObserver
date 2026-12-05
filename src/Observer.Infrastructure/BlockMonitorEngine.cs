using System.Data.Common;
using Observer.Core;

namespace Observer.Infrastructure;

public sealed class BlockMonitorEngine(ObserverStore store, IChainReader reader, Func<MonitorConfig, bool>? include = null)
{
    public event Action<MonitorSnapshot>? Changed;

    public async Task RunAsync(CancellationToken ct)
    {
        Dictionary<string, int> attempts = [];
        Dictionary<string, DateTimeOffset> retryAt = [];
        Dictionary<string, MonitorConfig> connections = [];
        Dictionary<(Chain Chain, string Endpoint, string ApiKey), DateTimeOffset> sourceRetryAt = [];
        while (!ct.IsCancellationRequested)
        {
            // A head request is shared across every contract/address on this network in this cycle.
            Dictionary<(Chain Chain, string Endpoint, string ApiKey), long> heads = [];
            Dictionary<(Chain Chain, long Height, string Endpoint), BlockHeader> headers = [];
            foreach (var capture in store.CaptureConfigs().Where(c => include?.Invoke(c) ?? true))
            {
                ct.ThrowIfCancellationRequested();
                var watches = store.WatchesForCapture(capture.Id);
                var sourceKey = (capture.Chain, capture.Endpoint, capture.ApiKey);
                if (!connections.TryGetValue(capture.Id, out var previousConfig) || previousConfig != capture)
                {
                    connections[capture.Id] = capture; attempts.Remove(capture.Id); retryAt.Remove(capture.Id);
                }
                if (retryAt.TryGetValue(capture.Id, out var retry) && retry > DateTimeOffset.UtcNow) continue;
                if (sourceRetryAt.TryGetValue(sourceKey, out var sourceRetry) && sourceRetry > DateTimeOffset.UtcNow)
                {
                    Emit(watches, store.Position(capture.Id).Height, 0, "等待共享接口恢复", "同节点其他采集任务正在退避，避免重复请求或突破配额", "等待覆盖");
                    continue;
                }
                long cursor = -1;
                var fetchingHead = false;
                try
                {
                    if (!heads.TryGetValue(sourceKey, out var head))
                    {
                        fetchingHead = true;
                        head = await reader.GetHeadAsync(capture, ct); heads[sourceKey] = head;
                        fetchingHead = false;
                        store.RememberHead(capture.Chain, head);
                    }
                    var target = head - capture.Confirmations;
                    var position = store.Position(capture.Id); cursor = position.Height;
                    if (cursor > target) throw new InvalidDataException("来源确认边界落后于共享扫描进度");
                    async Task<BlockHeader> Header(long height)
                    {
                        var key = (capture.Chain, height, capture.Endpoint);
                        if (!headers.TryGetValue(key, out var header)) { header = await reader.ReadHeaderAsync(capture, height, ct); headers[key] = header; }
                        return header;
                    }
                    if (store.SessionStartUtc > 0 && position.TimeUtc < store.SessionStartUtc)
                    {
                        if (target < capture.StartBlock || (await Header(target)).TimeUtc < store.SessionStartUtc)
                        {
                            Emit(watches, cursor, head, "等待新的已确认区块", "本次启动前的交易已跳过", "等待本次运行的覆盖");
                            continue;
                        }
                        // Locate the first eligible height using headers only. No skipped block is marked as scanned.
                        var first = Math.Max(capture.StartBlock, cursor + 1);
                        var high = target;
                        while (first < high)
                        {
                            var middle = first + (high - first) / 2;
                            if ((await Header(middle)).TimeUtc < store.SessionStartUtc) first = middle + 1;
                            else high = middle;
                        }
                        if (first > 0 && (cursor >= 0 || first > capture.StartBlock))
                        {
                            var parent = await Header(first - 1);
                            if (parent.Height != cursor || parent.Hash != position.Hash)
                                position = await store.SetSessionBlockParentAsync(capture.Id, position, parent, ct);
                        }
                    }
                    var history = store.RecentBlocks(capture.Id);
                    if (history.Count > 0 && history[0].TimeUtc >= store.SessionStartUtc && (await Header(history[0].Height)).Hash != history[0].Hash)
                    {
                        Emit(watches, cursor, head, "重组校验", "共享采集发现链分支变化；归档旧证据并寻找共同祖先", "等待覆盖");
                        StoredBlock? ancestor = null;
                        foreach (var local in history.Skip(1))
                            if ((await Header(local.Height)).Hash == local.Hash) { ancestor = local; break; }
                        await store.RollbackAsync(capture.Id, ancestor, position.Hash, ct);
                        if (store.SessionStartUtc > 0) continue;
                        position = store.Position(capture.Id);
                    }
                    var next = position.Height < 0 ? capture.StartBlock : position.Height + 1;
                    for (var i = 0; i < 20 && next <= target; i++, next++)
                    {
                        var batch = store.CachedBlock(capture.Id, next);
                        if (batch == null || batch.ParentHash.Length == 0) batch = await reader.ReadBlockAsync(capture, next, ct);
                        await store.CommitAsync(capture, batch, ct); cursor = next;
                    }
                    position = store.Position(capture.Id);
                    var now = DateTimeOffset.UtcNow;
                    var fresh = position.TimeUtc <= now.AddMinutes(2).ToUnixTimeMilliseconds() && position.TimeUtc >= now.AddMinutes(-10).ToUnixTimeMilliseconds();
                    var caughtUp = position.Height >= target && position.Height >= 0 && fresh;
                    foreach (var watch in watches)
                    {
                        var watchedPosition = store.Position(watch.Id);
                        var covered = caughtUp && watchedPosition.Height >= watch.StartBlock;
                        await store.RecordSilenceAsync(watch, watchedPosition, covered, ct);
                        await store.AnalyzeRisksAsync(watch, ct);
                        var silence = SilenceRule.IsEligible(watchedPosition.AnchorUtc, watchedPosition.TimeUtc, watch.SilenceSeconds, covered)
                            ? "已验证观察窗无新出账" : "等待连续覆盖 / 计时中";
                        Emit([watch], position.Height, head, covered ? "持续监控" : "历史补扫",
                            $"共享采集 · {watches.Count} 个地址复用同一份区块与事件 · 确认余量 {capture.Confirmations}", silence);
                    }
                    attempts.Remove(capture.Id); retryAt.Remove(capture.Id);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException or FormatException or System.Data.Common.DbException or OperationCanceledException or OverflowException or KeyNotFoundException or ArgumentException)
                {
                    var count = attempts.GetValueOrDefault(capture.Id) + 1; attempts[capture.Id] = count;
                    var delay = Math.Min(300, Math.Pow(2, Math.Min(count, 8))) + Random.Shared.Next(1, 5);
                    if (ex is SourceRequestException source && source.RetryAfter is { } requested) delay = Math.Max(delay, Math.Clamp(requested.TotalSeconds, 0, 86400));
                    retryAt[capture.Id] = DateTimeOffset.UtcNow.AddSeconds(delay);
                    if (fetchingHead || ex is HttpRequestException or OperationCanceledException)
                        sourceRetryAt[sourceKey] = retryAt[capture.Id];
                    var state = ex is SourceRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden } ? "检查节点设置" : "自动恢复中";
                    Emit(watches, cursor, 0, state, $"共享任务 {ex.GetType().Name} · {delay:0} 秒后重试；修改统一节点设置后重新连接", "等待覆盖");
                }
            }
            await Task.Delay(2000, ct);
        }
    }
    private void Emit(IReadOnlyList<MonitorConfig> watches, long cursor, long head, string state, string detail, string silence)
    {
        foreach (var watch in watches) Changed?.Invoke(new(watch.Id, watch.Label, watch.Chain.ToString(), watch.Address, state, cursor, head, detail, silence));
    }
}
