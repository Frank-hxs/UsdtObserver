using System;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Security;

namespace Observer.RuntimeDiagnostics;

internal static class IncidentHistory
{
    public static void Read(IncidentLog log)
    {
        try
        {
            Scan(log, "System", 2004, "Microsoft-Windows-Resource-Exhaustion-Detector");
            Scan(log, "Application", 1000, "Application Error");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void Scan(IncidentLog log, string channel, int eventId, string provider)
    {
        var query = $"*[System[Provider[@Name='{provider}'] and EventID={eventId} and TimeCreated[timediff(@SystemTime) <= 604800000]]]";
        try
        {
            using var reader = new EventLogReader(new EventLogQuery(channel, PathType.LogName, query) { ReverseDirection = true });
            int matched = 0;
            for (int i = 0; i < 128 && matched < 12; i++)
            {
                using var entry = reader.ReadEvent();
                if (entry == null) break;
                string? role = "system";
                if (channel == "Application")
                {
                    var fields = entry.Properties;
                    var name = fields.Count == 0 ? null : fields[0].Value as string;
                    role = name?.ToLowerInvariant() switch
                    {
                        "observer.desktop.exe" => "desktop",
                        "observer.walletworker.exe" => "wallet",
                        "mysqld.exe" => "mysql",
                        _ => null
                    };
                }
                if (role == null) continue;
                log.Write($"windows-history channel={channel} event={eventId} role={role} timeUtc={entry.TimeCreated?.ToUniversalTime():O}");
                matched++;
            }
            log.Write($"history-check channel={channel} event={eventId} matched={matched} lookbackDays=7");
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException or SecurityException)
        { log.Write($"history-check channel={channel} event={eventId} status=unavailable"); }
    }
}
