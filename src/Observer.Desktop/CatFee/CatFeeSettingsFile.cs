using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Observer.Desktop;

internal sealed class CatFeeSettingsFile(string directory, string name)
{
    private string FilePath => Path.Combine(directory, name);
    internal bool Exists => File.Exists(FilePath);

    internal (string First, string Second, bool Enabled) Read()
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        byte[] plain;
        try { plain = ProtectedData.Unprotect(File.ReadAllBytes(FilePath), null, DataProtectionScope.CurrentUser); }
        catch (CryptographicException) { throw new RentalIssue("当前 Windows 用户无法解密这份 CatFee 配置。"); }
        try
        {
            var fields = Encoding.UTF8.GetString(plain).Split('\n');
            // Earlier installations stored just the two credential fields. A saved pair was enabled.
            return fields switch
            {
                [var first, var second] => (first, second, true),
                [var first, var second, "1"] => (first, second, true),
                [var first, var second, "0"] => (first, second, false),
                _ => throw new RentalIssue("CatFee 配置格式无效，请重新填写并保存。")
            };
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal void Save(string first, string second, bool enabled)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        Directory.CreateDirectory(directory);
        var plain = Encoding.UTF8.GetBytes(string.Join('\n', first, second, enabled ? "1" : "0"));
        var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                output.Write(encrypted);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, FilePath, overwrite: true);
        }
        finally { CryptographicOperations.ZeroMemory(plain); File.Delete(temporary); }
    }

    internal void Clear() { if (Exists) File.Delete(FilePath); }
}
