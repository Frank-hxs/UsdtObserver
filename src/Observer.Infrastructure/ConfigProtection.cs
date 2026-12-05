using System.Security.Cryptography;
using System.Text;

namespace Observer.Infrastructure;

internal static class ConfigProtection
{
    public static string Protect(string json)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("只支持 Windows 本机凭据保护");
        return "dpapi:" + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(json), null, DataProtectionScope.CurrentUser));
    }
    public static string Unprotect(string value)
    {
        if (!value.StartsWith("dpapi:", StringComparison.Ordinal)) return value;
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(value[6..]), null, DataProtectionScope.CurrentUser));
    }
}
