using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Markd.Core.Sync;
using Markd.Services.Sync;
using Markd.Services.Sync.Cloud;
using Microsoft.Extensions.Logging;

namespace Markd.Platforms.Windows
{
    /// <summary>
    /// Google sign-in on Windows: the system browser with a loopback redirect to 127.0.0.1 and PKCE. The refresh token,
    /// account id and email live in a DPAPI file (google-token.bin) beside the sync passphrase file, since SecureStorage
    /// is unverified on the unpackaged build. The access token is only kept in memory.
    /// </summary>
    public sealed class GoogleWindowsAuthService : ICloudAuthService
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Markd.Sync.GoogleToken");
        private static readonly TimeSpan ExpiryMargin = TimeSpan.FromSeconds(60);

        private readonly string _path;
        private readonly GoogleOAuthClient _client;
        private readonly LoopbackBrowser _browser;
        private readonly ILogger<GoogleWindowsAuthService> _logger;
        private readonly SemaphoreSlim _gate = new(1, 1);

        private bool _loaded;
        private StoredToken? _stored;
        private string? _accessToken;
        private DateTime _accessExpiresUtc;

        public GoogleWindowsAuthService(string dataDirectory, ILogger<GoogleWindowsAuthService> logger)
            : this(dataDirectory, new HttpClient { Timeout = TimeSpan.FromSeconds(30) }, logger)
        {
        }

        public GoogleWindowsAuthService(string dataDirectory, HttpClient http, ILogger<GoogleWindowsAuthService> logger)
        {
            _path = Path.Combine(dataDirectory, "google-token.bin");
            _client = new GoogleOAuthClient(http, CloudConfig.GoogleDesktopClientId, CloudConfig.GoogleDesktopClientSecret);
            _browser = new LoopbackBrowser("Google", url => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }), logger);
            _logger = logger;
        }

        public CloudAccount? Account => _stored is { } stored ? new CloudAccount(stored.AccountId, stored.Email) : null;

        public bool SignInLeavesApp => true;

        public async Task LoadAsync()
        {
            await _gate.WaitAsync();
            try
            {
                if (_loaded)
                    return;
                _loaded = true;
                if (!File.Exists(_path))
                    return;

                var bytes = ProtectedData.Unprotect(await File.ReadAllBytesAsync(_path), Entropy, DataProtectionScope.CurrentUser);
                var stored = JsonSerializer.Deserialize<StoredToken>(bytes);
                _stored = stored is { RefreshToken.Length: > 0, AccountId.Length: > 0 } ? stored : null;
            }
            catch (Exception ex)
            {
                // A damaged file or one from another Windows account: signed out, so sync asks to sign in again.
                _logger.LogWarning("Reading the Google token file failed: {Error}", ex.GetType().Name);
                _stored = null;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken ct)
        {
            await LoadAsync();
            await _gate.WaitAsync(ct);
            try
            {
                if (_stored is not { } stored)
                    throw new SyncAuthException("Not signed in to Google.");
                if (!forceRefresh && _accessToken is { } cached && DateTime.UtcNow < _accessExpiresUtc - ExpiryMargin)
                    return cached;

                var tokens = await _client.RefreshAsync(stored.RefreshToken, ct);
                if (!string.IsNullOrEmpty(tokens.RefreshToken) && tokens.RefreshToken != stored.RefreshToken)
                {
                    // Kept in memory even when the file cannot be written, so this session goes on with the new one.
                    var rotated = stored with { RefreshToken = tokens.RefreshToken };
                    _stored = rotated;
                    try
                    {
                        await SaveAsync(rotated);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning("Saving the rotated Google refresh token failed: {Error}", ex.GetType().Name);
                    }
                }

                _accessToken = tokens.AccessToken;
                _accessExpiresUtc = tokens.ExpiresUtc;
                return tokens.AccessToken;
            }
            finally
            {
                _gate.Release();
            }
        }

        public async Task<CloudAccount?> SignInAsync(string? loginHint, CancellationToken ct)
        {
            await LoadAsync();
            if (ct.IsCancellationRequested)
                return null;

            return await _browser.RunAsync(
                redirectUri => CodeFlowRequest.Create(redirectUri, loginHint,
                    (challenge, state) => _client.BuildAuthorizationUrl(redirectUri, challenge, state, loginHint, forceConsent: true)),
                (request, code, token) => CompleteAsync(code, request.Verifier, request.RedirectUri, token),
                ct);
        }

        public async Task SignOutAsync()
        {
            await _gate.WaitAsync();
            try
            {
                _stored = null;
                _accessToken = null;
                _loaded = true;
                File.Delete(_path);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Deleting the Google token file failed: {Error}", ex.GetType().Name);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Exchanges the code, reads the account and stores both. Nothing is stored when any step fails.</summary>
        private async Task<CloudAccount> CompleteAsync(string code, string verifier, string redirectUri, CancellationToken ct)
        {
            var tokens = await _client.ExchangeCodeAsync(code, verifier, redirectUri, ct);
            var account = await _client.GetAccountAsync(tokens.AccessToken, ct);
            var stored = new StoredToken(tokens.RefreshToken!, account.Id, account.Email);

            await _gate.WaitAsync(ct);
            try
            {
                await SaveAsync(stored);
                _stored = stored;
                _accessToken = tokens.AccessToken;
                _accessExpiresUtc = tokens.ExpiresUtc;
            }
            finally
            {
                _gate.Release();
            }

            return account;
        }

        private async Task SaveAsync(StoredToken stored)
        {
            var protectedBytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(stored), Entropy, DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            await File.WriteAllBytesAsync(temp, protectedBytes);
            File.Move(temp, _path, overwrite: true);
        }

        private sealed record StoredToken(string RefreshToken, string AccountId, string? Email);
    }
}
