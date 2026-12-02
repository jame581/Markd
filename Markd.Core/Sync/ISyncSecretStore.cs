namespace Markd.Core.Sync
{
    /// <summary>The sync passphrase, kept per device in the platform's secure storage (implemented in the app).</summary>
    public interface ISyncSecretStore
    {
        /// <summary>Null when there is none or it cannot be read: the user is asked for it again.</summary>
        Task<string?> GetPassphraseAsync();

        /// <summary>Null clears it. Throws when the passphrase could not be stored or cleared.</summary>
        Task SetPassphraseAsync(string? passphrase);
    }
}
