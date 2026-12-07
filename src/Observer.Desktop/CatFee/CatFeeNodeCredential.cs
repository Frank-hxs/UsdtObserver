using Observer.Infrastructure;

namespace Observer.Desktop;

internal sealed record CatFeeNodeSettings(string Url, string Key, bool Enabled = true)
{
    internal static CatFeeNodeSettings Review(string url, string key, bool enabled = true)
    {
        url = url.Trim().TrimEnd('/');
        if (url.Length == 0) return new("", "", false);
        if (!url.Contains("://", StringComparison.Ordinal)) url = "https://" + url;
        if (url.Length > 256 || !Uri.TryCreate(url, UriKind.Absolute, out var parsed) ||
            parsed.Scheme != Uri.UriSchemeHttps || parsed.UserInfo.Length != 0 ||
            !parsed.Host.EndsWith(".catfee.vip", StringComparison.OrdinalIgnoreCase))
            throw new RentalIssue("无感节点域名格式应为 https://xxxx.catfee.vip。");
        // 只保留 scheme + host：粘贴带 /wallet/… 路径的完整链接时去掉路径，避免广播时路径重复。
        url = parsed.GetLeftPart(UriPartial.Authority);
        key = key.Trim();
        if (key.Length > 4096 || key.Any(c => c is < '!' or > '~'))
            throw new RentalIssue("无感节点密钥只能包含可见 ASCII 字符，或留空。");
        return new(url, key, enabled);
    }

    internal void Apply() => DirectPaymentService.ConfigureSeamlessNode(
        Enabled && Url.Length > 0 ? Url : null, Enabled && Key.Length > 0 ? Key : null);

    public override string ToString() => "无感节点配置";
}

/// <summary>CatFee 无感能量节点配置（DPAPI 加密保存：节点域名 + 可选节点密钥）。</summary>
internal sealed class CatFeeNodeCredential(string directory)
{
    private readonly CatFeeSettingsFile _file = new(directory, "catfee-seamless.dpapi");
    internal bool Saved => _file.Exists;

    internal CatFeeNodeSettings Read()
    {
        if (!Saved) return new("", "", false);
        var saved = _file.Read();
        return CatFeeNodeSettings.Review(saved.First, saved.Second, saved.Enabled);
    }

    internal void Save(CatFeeNodeSettings settings) => _file.Save(settings.Url, settings.Key, settings.Enabled);

    internal void Clear() => _file.Clear();
}
