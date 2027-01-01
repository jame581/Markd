using Markd.Services.Sync;

namespace Markd.Platforms.Android;

/// <summary>A secret in Android's secure storage, which the backup rules leave out of device backups.</summary>
public sealed class SecureStorageSecretText(string key) : ISecretText
{
    public Task<string?> ReadAsync() => SecureStorage.Default.GetAsync(key);

    public Task WriteAsync(string value) => SecureStorage.Default.SetAsync(key, value);

    public Task ClearAsync()
    {
        SecureStorage.Default.Remove(key);
        return Task.CompletedTask;
    }
}
