namespace Observer.Desktop;

internal sealed record CatFeeCredentials(string Key, string Secret, bool Enabled = true)
{
    internal static CatFeeCredentials Review(string key, string secret, bool enabled = true) => new(Validate(key), Validate(secret), enabled);

    private static string Validate(string value)
    {
        value = value.Trim();
        if (value.Length is 0 or > 4096 || value.Any(c => c is < '!' or > '~'))
            throw new RentalIssue("请填写 CatFee 账户的 API Key 和 API Secret。");
        return value;
    }

    public override string ToString() => "CatFee 凭据";
}

internal sealed class CatFeeCredential(string directory)
{
    private readonly CatFeeSettingsFile _file = new(directory, "catfee-direct.dpapi");
    internal bool Saved => _file.Exists;

    internal CatFeeCredentials ReadSaved()
    {
        if (!Saved) throw new RentalIssue("请先在「设置与维护 → CatFee 能量租赁」配置密钥。");
        var saved = _file.Read();
        return CatFeeCredentials.Review(saved.First, saved.Second, saved.Enabled);
    }

    internal CatFeeCredentials Read()
    {
        var saved = ReadSaved();
        if (!saved.Enabled) throw new RentalIssue("CatFee 能量租赁已停用，可在设置中重新启用。");
        return saved;
    }

    internal void Save(CatFeeCredentials credentials) => _file.Save(credentials.Key, credentials.Secret, credentials.Enabled);
}
