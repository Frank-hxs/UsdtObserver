namespace Observer.Core;

/// <summary>Public metadata only. Imported main wallets are never generated-wallet catalog entries.</summary>
public sealed record MainWalletEntry(long Id, Chain Chain, string Address, string Label, bool HasPrivateKey, long ImportedUtc);
public sealed record MainWalletPage(IReadOnlyList<MainWalletEntry> Rows, long? NextCursor, bool IsInitialized);

public enum OutgoingWalletSelection { NoEligibleWallet, ChooseWallet, Automatic, Manual }
public sealed record OutgoingWalletPreference(OutgoingWalletSelection Selection, MainWalletEntry? Wallet, long EffectiveUtc)
{
    public static OutgoingWalletPreference None { get; } = new(OutgoingWalletSelection.NoEligibleWallet, null, 0);
}

public static class MainWalletAsset
{
    public const string TronUsdt = "TR7NHqjeKQxGTCi8q8ZY4pL8otSzgjLj6t";
}

public sealed record WalletTransferKey(long TimeUtc, long Id)
{
    public static WalletTransferKey First { get; } = new(long.MaxValue, long.MaxValue);
}

public sealed record WalletTransferEntry(long Id, long TimeUtc, string Owner, string Recipient, string RawAmount,
    string Hash, int LogIndex, long Height)
{
    public WalletTransferKey PageKey => new(TimeUtc, Id);
    public string LocalTime => DateTimeOffset.FromUnixTimeMilliseconds(TimeUtc).LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss");
    public string AmountText => Amount.Format(RawAmount, 6);
}

/// <summary>Stable, non-sensitive error codes; never retains provider exceptions or private-key parameters.</summary>
public sealed class MainWalletException(string code) : Exception(code)
{
    public string Code { get; } = code;
}
