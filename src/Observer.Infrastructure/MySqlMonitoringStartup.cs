namespace Observer.Infrastructure;

public sealed record MySqlMonitoringStartupResult(ObserverStore Store, bool PendingDeferred, string PendingErrorCode);

/// <summary>Startup policy: an unusable candidate never prevents the existing monitoring connection from opening.</summary>
public static class MySqlMonitoringStartup
{
    public static async Task<MySqlMonitoringStartupResult> OpenAsync(string profilePath, string monitoringPath,
        string catalogPath, string walletPath, CancellationToken token = default)
    {
        var active = Path.GetFullPath(profilePath);
        var pending = MySqlStorageConfiguration.PendingPathFor(active);
        var pendingError = "";
        if (File.Exists(pending))
        {
            using var candidateDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            candidateDeadline.CancelAfter(TimeSpan.FromSeconds(30));
            try
            {
                var inspection = await MySqlStorageConfiguration.InspectProfileAsync(pending, candidateDeadline.Token).ConfigureAwait(false);
                if (!inspection.CanUse || string.IsNullOrEmpty(inspection.ProfileSha256))
                    pendingError = inspection.ErrorCode.Length > 0 ? inspection.ErrorCode : "TargetsNotReady";
                else
                {
                    var promotion = await MySqlStorageConfiguration.PromotePendingAsync(active, inspection.ProfileSha256, candidateDeadline.Token).ConfigureAwait(false);
                    if (!promotion.Promoted) pendingError = promotion.ErrorCode.Length > 0 ? promotion.ErrorCode : "CandidateChanged";
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) { pendingError = "PendingInspectionTimedOut"; }
            catch (Exception exception) { pendingError = MySqlStorageConfiguration.SafeConfigurationError(exception); }
            if (pendingError.Length > 0 && !File.Exists(active))
                throw new InvalidDataException("待生效数据库配置不可用，且没有可回退的当前配置");
        }
        token.ThrowIfCancellationRequested();
        if (!File.Exists(active)) throw new FileNotFoundException("DatabaseConfigurationRequired");
        // The caller must own the application startup lifecycle. No workers exist while registry mappings are replaced.
        StorageRegistry.Clear(); WalletShardRegistry.Clear();
        MySqlStorageConfiguration.Load(active, monitoringPath, catalogPath, walletPath);
        if (!StorageRegistry.IsMySql(monitoringPath)) throw new InvalidDataException("DatabaseConfigurationRequired");
        var store = new ObserverStore(monitoringPath);
        // Ordinary startup validates monitoring only. Wallet availability is checked independently by its own view model.
        await Task.Run(() => { store.ValidateIntegrity(); store.Initialize(); }, token).ConfigureAwait(false);
        return new(store, pendingError.Length > 0, pendingError);
    }
}
