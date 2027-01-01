using System.Security.Cryptography;
using System.Text;
using Markd.Services.Sync;

namespace Markd.Platforms.Windows
{
    /// <summary>
    /// A secret in a file encrypted with DPAPI for the current Windows user. Used instead of SecureStorage, which is
    /// unverified on the unpackaged build (no package identity).
    /// </summary>
    /// <param name="purpose">Mixed into the encryption, so one secret's file cannot stand in for another's.</param>
    public sealed class DpapiSecretText(string path, string purpose) : ISecretText
    {
        private readonly byte[] _entropy = Encoding.UTF8.GetBytes(purpose);

        public async Task<string?> ReadAsync()
        {
            if (!File.Exists(path))
                return null;
            return Encoding.UTF8.GetString(
                ProtectedData.Unprotect(await File.ReadAllBytesAsync(path), _entropy, DataProtectionScope.CurrentUser));
        }

        public async Task WriteAsync(string value)
        {
            var protectedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), _entropy, DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            await File.WriteAllBytesAsync(temp, protectedBytes);
            File.Move(temp, path, overwrite: true);
        }

        public Task ClearAsync()
        {
            File.Delete(path);
            return Task.CompletedTask;
        }
    }
}
