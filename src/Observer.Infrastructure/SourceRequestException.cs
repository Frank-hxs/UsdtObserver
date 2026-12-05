using System.Net;

namespace Observer.Infrastructure;

public sealed class SourceRequestException(HttpStatusCode statusCode, TimeSpan? retryAfter, bool quotaExhausted = false)
    : HttpRequestException(quotaExhausted ? "服务商报告 API 额度已耗尽" : $"只读接口返回 HTTP {(int)statusCode}", null, statusCode)
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
    public bool QuotaExhausted { get; } = quotaExhausted;
    public bool FrequencyLimited { get; init; }
    internal bool IsCooldown { get; init; }
    internal string? ResponseIssue { get; init; }
}
