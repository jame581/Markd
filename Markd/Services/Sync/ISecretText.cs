namespace Markd.Services.Sync;

/// <summary>One short secret kept encrypted on this device and never part of a device backup.</summary>
public interface ISecretText
{
    /// <summary>Null when nothing is stored. Throws when the stored value cannot be read.</summary>
    Task<string?> ReadAsync();

    Task WriteAsync(string value);

    Task ClearAsync();
}
