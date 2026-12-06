using Markd.Core.Sync;
using Microsoft.Extensions.Logging;

namespace Markd.Services.Sync;

/// <summary>Keeps the sync passphrase in the platform's secure storage (phone layouts).</summary>
public sealed class SecureStorageSyncSecretStore(ILogger<SecureStorageSyncSecretStore> logger) : ISyncSecretStore
{
    private const string Key = "markd.sync.passphrase";

    public async Task<string?> GetPassphraseAsync()
    {
        try
        {
            return await SecureStorage.Default.GetAsync(Key);
        }
        catch (Exception ex)
        {
            // Some devices fail to read secure storage (for example after a backup restore). Treat it as no
            // passphrase, so sync asks for it again instead of crashing.
            logger.LogWarning(ex, "Reading the sync passphrase from secure storage failed");
            return null;
        }
    }

    public async Task SetPassphraseAsync(string? passphrase)
    {
        try
        {
            if (passphrase is null)
                SecureStorage.Default.Remove(Key);
            else
                await SecureStorage.Default.SetAsync(Key, passphrase);
        }
        catch (Exception ex)
        {
            // Rethrown, as the contract asks: a passphrase the cloud already uses but this device did not keep must
            // be reported (the sync service asks for it again), and a clear that failed must not pass as done.
            logger.LogWarning(ex, "Writing the sync passphrase to secure storage failed");
            if (passphrase is not null)
                TryRemove();
            throw;
        }
    }

    /// <summary>
    /// After a failed write the old passphrase no longer matches the cloud (a change already uploaded under the new
    /// one), and a failed write can leave Android's encrypted entry unreadable: drop it, so sync simply asks.
    /// </summary>
    private void TryRemove()
    {
        try
        {
            SecureStorage.Default.Remove(Key);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Removing the old sync passphrase after a failed write failed too");
        }
    }
}
