using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Observer.Core;

public sealed record MySqlWalletTarget(RelationalStoreRole Role, string Database, int ShardIndex);

/// <summary>Stable physical names. Shard zero retains the original databases and their existing records.</summary>
public static class MySqlWalletLayout
{
    public const string RoutingVersion = "sha256-address-v1";
    private static readonly Regex DatabaseName = new("^[A-Za-z][A-Za-z0-9_]{0,63}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    public static IReadOnlyList<int> AllowedShardCounts { get; } = Array.AsReadOnly(new[] { 1, 2, 4, 8, 16, 32, 64 });

    public static string GetCatalogDatabase(MySqlStorageOptions options, int index) => GetDatabase(options, options.CatalogDatabase, index);
    public static string GetVaultDatabase(MySqlStorageOptions options, int index) => GetDatabase(options, options.VaultDatabase, index);
    public static string GetTopologyDatabase(MySqlStorageOptions options) => options.VaultDatabase + "_topology";

    /// <summary>Optional main-wallet storage is separate from every generated-wallet shard and topology.</summary>
    public static string GetMainWalletDatabase(MySqlStorageOptions options) => RelatedDatabase(options.VaultDatabase, "_main");
    public static string GetWalletHistoryDatabase(MySqlStorageOptions options) => RelatedDatabase(options.VaultDatabase, "_history");

    public static string GetDirectPaymentsDatabase(MySqlStorageOptions options) => RelatedDatabase(options.VaultDatabase, "_payments");

    /// <summary>可选的后缀匹配索引库（每个钱包分片一个）：派生数据，可随时从地址目录重建，不进入存储设置的目标清单。</summary>
    public static string GetSuffixIndexDatabase(MySqlStorageOptions options, int index) =>
        RelatedDatabase(GetVaultDatabase(options, index), "_suffix");

    private static string RelatedDatabase(string baseName, string suffix)
    {
        var name = baseName + suffix;
        if (name.Length <= 64) return name;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(baseName.ToLowerInvariant()))).ToLowerInvariant()[..12];
        return baseName[..(63 - suffix.Length - hash.Length)] + "_" + hash + suffix;
    }

    public static string GetLogicalPath(string basePath, int index)
    {
        if (index is < 0 or >= 64) throw new ArgumentOutOfRangeException(nameof(index));
        var path = Path.GetFullPath(basePath);
        return index == 0 ? path : path + ".shard-" + index.ToString("D2", CultureInfo.InvariantCulture);
    }

    private static string GetDatabase(MySqlStorageOptions options, string baseName, int index)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (index < 0 || index >= options.WalletShardCount || index >= 64) throw new ArgumentOutOfRangeException(nameof(index));
        return index == 0 ? baseName : baseName + "_s" + index.ToString("D2", CultureInfo.InvariantCulture);
    }

    public static IReadOnlyList<MySqlWalletTarget> EnumerateTargets(MySqlStorageOptions options)
    {
        Validate(options);
        var result = new List<MySqlWalletTarget> { new(RelationalStoreRole.Monitor, options.MonitorDatabase, -1) };
        for (var index = 0; index < options.WalletShardCount; index++)
        {
            result.Add(new(RelationalStoreRole.Catalog, GetCatalogDatabase(options, index), index));
            result.Add(new(options.WalletPrivateKeysPlaintext ? RelationalStoreRole.PlainVault : RelationalStoreRole.Vault, GetVaultDatabase(options, index), index));
        }
        if (options.WalletShardCount > 1) result.Add(new(RelationalStoreRole.WalletTopology, GetTopologyDatabase(options), -2));
        return result;
    }

    public static void Validate(MySqlStorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!AllowedShardCounts.Contains(options.WalletShardCount)) throw new ArgumentException("钱包分片数量无效", nameof(options));
        if (options.WalletShardCount > 1 && !options.WalletPrivateKeysPlaintext)
            throw new ArgumentException("分库仅支持当前 MySQL 明文自有钱包模式", nameof(options));
        if (options.WalletGenerationBatchSize is < 16 or > 100 || options.WalletWriteConcurrency is < 1 or > 4 ||
            options.WalletBatchDelayMilliseconds is < 100 or > 5000)
            throw new ArgumentException("钱包批量生成参数超出允许范围", nameof(options));
        var names = new List<string> { options.MonitorDatabase, options.CatalogDatabase, options.VaultDatabase };
        for (var index = 1; index < options.WalletShardCount; index++)
        {
            names.Add(GetCatalogDatabase(options, index)); names.Add(GetVaultDatabase(options, index));
        }
        if (options.WalletShardCount > 1) names.Add(GetTopologyDatabase(options));
        if (names.Any(name => name == null || !DatabaseName.IsMatch(name)) || names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count)
            throw new ArgumentException("数据库及分片名称必须有效、各不相同，并且不超过 64 个字符", nameof(options));
    }
}
