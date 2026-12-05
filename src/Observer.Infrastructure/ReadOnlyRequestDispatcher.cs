using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Observer.Core;

namespace Observer.Infrastructure;

/// <summary>Single shared transport: rate budget, concurrency, coalescing, response bounds and health.</summary>
public sealed class ReadOnlyRequestDispatcher(HttpClient http, string? usageFile = null)
{
    private sealed record Limit(DateTimeOffset Until, HttpStatusCode Status, bool Exhausted, bool Frequency, string ResponseIssue);
    private sealed class NodeState
    {
        public readonly SemaphoreSlim Concurrency = new(2, 2);
        public readonly object Gate = new();
        public long NextPermitTicks;
        public readonly Dictionary<string, Limit> Limits = new();
        public int WarningBudget;
        public long Requests, Success, Failures, Limited, Hits, LastSuccess;
        public int Waiting, Active;
    }
    private sealed record Cached(JsonElement Value, DateTimeOffset Expires);

    // A shared request owns its lifetime. Each consumer holds a lease so cancelling one
    // address cannot stop another, while the final cancellation stops queued work too.
    private sealed class RequestFlight
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _lifetime = new();
        private int _waiters;
        private bool _started, _accepting = true, _finished, _cancelling, _disposed;
        private readonly TaskCompletionSource<JsonElement> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public RequestFlight() => Token = _lifetime.Token;
        public CancellationToken Token { get; }
        public Task<JsonElement> Task => _completion.Task;

        public bool TryAcquire(out bool start)
        {
            lock (_gate)
            {
                start = false;
                if (!_accepting) return false;
                _waiters++;
                start = !_started;
                _started = true;
                return true;
            }
        }

        public void Release(Action remove)
        {
            lock (_gate)
            {
                if (--_waiters != 0 || !_accepting) return;
                _accepting = false;
                _cancelling = true;
            }

            // Remove only this generation before cancellation, allowing immediate retry.
            remove();
            try { _lifetime.Cancel(); }
            finally
            {
                lock (_gate) _cancelling = false;
                DisposeWhenFinished();
            }
        }

        public void Complete(JsonElement value, Action cache)
        {
            lock (_gate)
            {
                if (!_accepting)
                {
                    _completion.TrySetCanceled(new CancellationToken(true));
                    return;
                }
                _accepting = false;
                cache();
                _completion.TrySetResult(value);
            }
        }

        public void Fail(Exception error)
        {
            lock (_gate)
            {
                _accepting = false;
                if (error is OperationCanceledException cancelled) _completion.TrySetCanceled(cancelled.CancellationToken);
                else
                {
                    _completion.TrySetException(error);
                    // All consumers may have left before an HTTP failure arrived.
                    _ = _completion.Task.Exception;
                }
            }
        }

        public void Finish()
        {
            lock (_gate) _finished = true;
            DisposeWhenFinished();
        }

        private void DisposeWhenFinished()
        {
            lock (_gate)
            {
                if (!_finished || _cancelling || _disposed) return;
                _disposed = true;
            }
            _lifetime.Dispose();
        }
    }

    private sealed class RequestLease(RequestFlight flight, Action remove) : IDisposable
    {
        private RequestFlight? _flight = flight;
        public void Dispose() => Interlocked.Exchange(ref _flight, null)?.Release(remove);
    }

    private readonly ConcurrentDictionary<string, NodeState> _nodes = new();
    private readonly ConcurrentDictionary<string, RequestFlight> _flights = new();
    private readonly ConcurrentDictionary<string, Cached> _cache = new();
    private long _cacheVersion;
    internal long CacheVersion => Volatile.Read(ref _cacheVersion);
    private readonly DailyRequestMeter _usage = new(usageFile, TimeProvider.System);
    public void SaveUsage() => _usage.Save();
    public event Action? QuotaChanged;

    public void SetWarningBudget(NodeConnection connection)
    {
        if (!Uri.TryCreate(connection.Endpoint, UriKind.Absolute, out var uri)) return;
        var node = uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        Volatile.Write(ref _nodes.GetOrAdd(node, _ => new()).WarningBudget, Math.Max(0, connection.EffectiveDailyWarningBudget));
    }

    public async Task<JsonElement> SendAsync(HttpRequestMessage request, CancellationToken token,
        TimeSpan? cacheFor = null, int requestsPerSecond = 5, bool forceFresh = false, int? dailyWarningBudget = null)
    {
        token.ThrowIfCancellationRequested();
        if (request.Method != HttpMethod.Get && request.Method != HttpMethod.Post) throw new InvalidOperationException("只读传输仅允许已定义查询");
        var uri = request.RequestUri ?? throw new ArgumentException("接口地址缺失");
        var node = uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped);
        var state = _nodes.GetOrAdd(node, _ => new());
        if (dailyWarningBudget.HasValue) Volatile.Write(ref state.WarningBudget, Math.Max(0, dailyWarningBudget.Value));
        var body = request.Content == null ? null : await request.Content.ReadAsByteArrayAsync(token);
        var headers = request.Headers.Select(h => new KeyValuePair<string, string[]>(h.Key, h.Value.ToArray())).ToArray();
        var contentType = request.Content?.Headers.ContentType?.ToString();
        var material = request.Method + "|" + uri.AbsoluteUri + "|" + Convert.ToBase64String(body ?? []) + "|" + string.Join(";", headers.Select(h => h.Key + ":" + string.Join(',', h.Value)));
        var key = Volatile.Read(ref _cacheVersion) + ":" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))) + (forceFresh ? ":fresh" : "");
        if (forceFresh) cacheFor = null;
        var credential = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(';', headers.Where(h => h.Key.Equals("TRON-PRO-API-KEY", StringComparison.OrdinalIgnoreCase) || h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase)).SelectMany(h => h.Value)))));
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (_cache.TryGetValue(key, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
            {
                Interlocked.Increment(ref state.Hits);
                return cached.Value;
            }
            if (_flights.Count > 256) throw new IOException("请求队列已满，等待下一个调度周期");
            var created = new RequestFlight();
            var flight = _flights.GetOrAdd(key, created);
            if (flight != created) created.Finish();
            if (!flight.TryAcquire(out var start))
            {
                RemoveFlight(key, flight);
                continue;
            }
            if (flight != created) Interlocked.Increment(ref state.Hits);
            using var lease = new RequestLease(flight, () => RemoveFlight(key, flight));
            using var cancellation = token.Register(static value => ((RequestLease)value!).Dispose(), lease);
            if (start) _ = RunFlightAsync(flight, request.Method, uri, headers, body, contentType,
                state, Math.Clamp(requestsPerSecond, 1, 100), credential, key, cacheFor);
            return await flight.Task.WaitAsync(token);
        }
    }

    private async Task RunFlightAsync(RequestFlight flight, HttpMethod method, Uri uri,
        KeyValuePair<string, string[]>[] headers, byte[]? body, string? contentType,
        NodeState state, int rate, string credential, string key, TimeSpan? cacheFor)
    {
        try
        {
            flight.Token.ThrowIfCancellationRequested();
            using var copy = new HttpRequestMessage(method, uri);
            foreach (var h in headers) copy.Headers.TryAddWithoutValidation(h.Key, h.Value);
            if (body != null)
            {
                copy.Content = new ByteArrayContent(body);
                if (contentType != null) copy.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            }
            var (value, responseBytes) = await ExecuteAsync(copy, state, rate, credential, flight.Token);
            flight.Complete(value, () =>
            {
                if (cacheFor is not { } ttl || ttl <= TimeSpan.Zero || responseBytes >= 256 * 1024) return;
                if (_cache.Count >= 128)
                    foreach (var entry in _cache.OrderBy(pair => pair.Value.Expires).Take(16))
                        ((ICollection<KeyValuePair<string, Cached>>)_cache).Remove(entry);
                _cache[key] = new(value, DateTimeOffset.UtcNow.Add(ttl));
            });
        }
        catch (Exception error) { flight.Fail(error); }
        finally
        {
            RemoveFlight(key, flight);
            flight.Finish();
        }
    }

    private void RemoveFlight(string key, RequestFlight flight) =>
        ((ICollection<KeyValuePair<string, RequestFlight>>)_flights).Remove(new(key, flight));

    private async Task<(JsonElement Value, int Bytes)> ExecuteAsync(HttpRequestMessage request, NodeState state, int rate, string credential, CancellationToken token)
    {
        Interlocked.Increment(ref state.Waiting);
        var acquired = false; var admitted = false;
        try
        {
            if (!await state.Concurrency.WaitAsync(TimeSpan.FromSeconds(30), token)) throw new IOException("请求排队超时");
            acquired = true;
            long permit;
            lock (state.Gate)
            {
                CheckLimit(state, credential);
                permit = Math.Max(state.NextPermitTicks, System.Diagnostics.Stopwatch.GetTimestamp());
                state.NextPermitTicks = permit + System.Diagnostics.Stopwatch.Frequency / rate;
            }
            var delay = TimeSpan.FromSeconds((permit - System.Diagnostics.Stopwatch.GetTimestamp()) / (double)System.Diagnostics.Stopwatch.Frequency);
            if (delay > TimeSpan.Zero) await Task.Delay(delay, token);
            token.ThrowIfCancellationRequested();
            lock (state.Gate) CheckLimit(state, credential);
            Interlocked.Decrement(ref state.Waiting); Interlocked.Increment(ref state.Active);
            admitted = true;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(http.Timeout == Timeout.InfiniteTimeSpan ? TimeSpan.FromSeconds(15) : http.Timeout);
                token.ThrowIfCancellationRequested();
                Interlocked.Increment(ref state.Requests);
                _usage.Record(request.RequestUri!.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped), ProviderUsage.Category(request.RequestUri));
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                if (!response.IsSuccessStatusCode)
                {
                    var header = response.Headers.RetryAfter;
                    var retry = header?.Delta ?? (header?.Date is { } date ? date - DateTimeOffset.UtcNow : (TimeSpan?)null);
                    var tracksLimit = response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.PaymentRequired;
                    (bool Exhausted, bool Frequency, string? Detail) reason = default;
                    if (tracksLimit || request.RequestUri!.AbsolutePath.EndsWith("/triggerconstantcontract", StringComparison.Ordinal))
                    {
                        try { reason = await ProviderUsage.ReadErrorAsync(response.Content, timeout.Token); }
                        catch (Exception ex) when (ex is IOException or HttpRequestException) { }
                        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                    }
                    var failure = tracksLimit ? RegisterLimit(state, credential, response.StatusCode, retry, reason.Exhausted, reason.Frequency, response.StatusCode)
                        : new SourceRequestException(response.StatusCode, retry);
                    throw OperationDiagnostics.WithNodeDetail(failure, reason.Detail);
                }
                const int maximum = 32 * 1024 * 1024;
                if (response.Content.Headers.ContentLength > maximum) throw new InvalidDataException("响应超过 32MB 上限");
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
                using var bytes = new MemoryStream();
                var chunk = ArrayPool<byte>.Shared.Rent(65536);
                try
                {
                    int count;
                    while ((count = await stream.ReadAsync(chunk.AsMemory(0, 65536), timeout.Token)) > 0)
                    {
                        if (bytes.Length + count > maximum) throw new InvalidDataException("响应超过 32MB 上限");
                        bytes.Write(chunk, 0, count);
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(chunk); }
                timeout.Token.ThrowIfCancellationRequested();
                var responseBytes = checked((int)bytes.Length);
                using var doc = JsonDocument.Parse(bytes.GetBuffer().AsMemory(0, responseBytes));
                var root = doc.RootElement.Clone();
                timeout.Token.ThrowIfCancellationRequested();
                if (root.ValueKind == JsonValueKind.Object)
                {
                    var code = root.TryGetProperty("statusCode", out var status) && status.ValueKind == JsonValueKind.Number && status.TryGetInt32(out var number) ? number : 0;
                    var exhausted = ProviderUsage.ErrorText(root) != null;
                    var frequency = ProviderUsage.ErrorText(root, frequency: true) != null;
                    if (exhausted || frequency || code is 429 or 403 or 401 or 402)
                    {
                        var header = response.Headers.RetryAfter;
                        var failure = RegisterLimit(state, credential, (HttpStatusCode)(code is >= 400 and <= 599 ? code : 429),
                            header?.Delta ?? (header?.Date is { } date ? date - DateTimeOffset.UtcNow : (TimeSpan?)null), exhausted, frequency, response.StatusCode, code);
                        throw OperationDiagnostics.WithNodeDetail(failure, OperationDiagnostics.NodeReplyDetail(root));
                    }
                    OperationDiagnostics.CheckNodeResponse(root);
                }
                Interlocked.Increment(ref state.Success); Interlocked.Exchange(ref state.LastSuccess, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                return (root, responseBytes);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { Interlocked.Increment(ref state.Failures); throw; }
            finally { Interlocked.Decrement(ref state.Active); }
        }
        finally
        {
            if (!admitted) Interlocked.Decrement(ref state.Waiting);
            if (acquired) state.Concurrency.Release();
        }
    }
    private static void CheckLimit(NodeState state, string credential)
    {
        if (state.Limits.TryGetValue(credential, out var limit) && limit.Until > DateTimeOffset.UtcNow)
            throw new SourceRequestException(limit.Status, limit.Until - DateTimeOffset.UtcNow, limit.Exhausted)
                { FrequencyLimited = limit.Frequency, IsCooldown = true, ResponseIssue = limit.ResponseIssue };
    }
    private SourceRequestException RegisterLimit(NodeState state, string credential, HttpStatusCode status, TimeSpan? retry, bool exhausted, bool frequency,
        HttpStatusCode responseStatus, int bodyStatus = 0)
    {
        var now = DateTimeOffset.UtcNow;
        var fallback = exhausted ? 1800 : !frequency && status is (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) ? 300 : 5;
        var wait = TimeSpan.FromSeconds(Math.Clamp(retry?.TotalSeconds ?? fallback, 1, 86400));
        // The shared cooldown may keep an earlier limit. Record the evidence for this response separately.
        var reported = bodyStatus > 0 ? bodyStatus : (int)responseStatus;
        var cause = exhausted ? "节点 API 额度已耗尽" : frequency || reported == 429 ? "节点限流" :
            reported is 401 or 403 ? "节点拒绝访问" : reported == 402 ? "节点要求核对计费" : "节点服务暂不可用";
        var statusText = bodyStatus > 0 ? $"HTTP {(int)responseStatus}，响应内状态码 {bodyStatus}" : $"HTTP {(int)responseStatus}";
        var responseIssue = $"{cause}（{statusText}）";
        var limit = new Limit(now + wait, status, exhausted, frequency, responseIssue);
        lock (state.Gate)
        {
            foreach (var key in state.Limits.Where(p => p.Value.Until <= now).Select(p => p.Key).ToArray()) state.Limits.Remove(key);
            if (state.Limits.TryGetValue(credential, out var old))
            {
                var priorWins = old.Exhausted && !exhausted || old.Exhausted == exhausted && old.Until > limit.Until;
                limit = (priorWins ? old : limit) with { Until = old.Until > limit.Until ? old.Until : limit.Until };
            }
            state.Limits[credential] = limit;
        }
        Interlocked.Increment(ref state.Limited);
        if (limit.Exhausted || limit.Frequency || limit.Status == HttpStatusCode.TooManyRequests) QuotaChanged?.Invoke();
        return new(limit.Status, limit.Until - now, limit.Exhausted) { FrequencyLimited = limit.Frequency, ResponseIssue = responseIssue };
    }
    public void InvalidateCache() { Interlocked.Increment(ref _cacheVersion); _cache.Clear(); }
    public IReadOnlyList<RequestQualityRow> Snapshot()
    {
        foreach (var node in _usage.SavedNodes()) _nodes.GetOrAdd(node, _ => new());
        return _nodes.Select(pair =>
        {
            var s = pair.Value;
            Limit? limit;
            var (today, breakdown) = _usage.Get(pair.Key);
            lock (s.Gate)
            {
                limit = s.Limits.Values.Where(l => l.Until > DateTimeOffset.UtcNow).OrderByDescending(l => l.Exhausted).ThenByDescending(l => l.Until).FirstOrDefault();
            }
            var limited = limit != null && !limit.Exhausted && (limit.Frequency || limit.Status == HttpStatusCode.TooManyRequests);
            var state = limit == null ? "可调度" : limit.Exhausted ? $"API 额度已耗尽，{limit.Until.ToLocalTime():MM-dd HH:mm} 后再试"
                : limited ? $"限流等待 {Math.Max(1, Math.Ceiling((limit.Until - DateTimeOffset.UtcNow).TotalSeconds))} 秒"
                : limit.Status == HttpStatusCode.PaymentRequired ? "账户计费待核实"
                : limit.Status == HttpStatusCode.ServiceUnavailable ? "服务暂不可用" : "凭据 / 权限待核实";
            return new RequestQualityRow(pair.Key, Interlocked.Read(ref s.Requests), Interlocked.Read(ref s.Success), Interlocked.Read(ref s.Failures), Interlocked.Read(ref s.Limited),
                Volatile.Read(ref s.Waiting), Volatile.Read(ref s.Active), Interlocked.Read(ref s.Hits), state,
                s.LastSuccess == 0 ? "尚无成功请求" : DateTimeOffset.FromUnixTimeMilliseconds(s.LastSuccess).ToLocalTime().ToString("HH:mm:ss"))
                { QuotaExhausted = limit?.Exhausted == true, TemporarilyRateLimited = limited, TodayRequests = today, TodayBreakdown = breakdown, WarningBudget = Volatile.Read(ref s.WarningBudget) };
        }).ToArray();
    }
}
