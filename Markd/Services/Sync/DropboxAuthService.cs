using System.Text.Json;
using Markd.Core.Sync;
using Markd.Services.Sync.Cloud;
using Microsoft.Extensions.Logging;

namespace Markd.Services.Sync;

/// <summary>
/// Dropbox sign-in on Windows and Android: the system browser and PKCE, without a client secret. The refresh token,
/// account id and email are kept in the given secret store, the access token only in memory. Signing out forgets them
/// and never revokes anything.
/// </summary>
public sealed class DropboxAuthService(
    DropboxOAuthClient client, ICodeFlowBrowser browser, ISecretText store, ILogger<DropboxAuthService> logger) : ICloudAuthService
{
    private static readonly TimeSpan ExpiryMargin = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _gate = new(1, 1);

    private bool _loaded;
    private int _signOuts;
    private StoredToken? _stored;
    private string? _accessToken;
    private DateTime _accessExpiresUtc;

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
            if (await store.ReadAsync() is { } json)
                _stored = JsonSerializer.Deserialize<StoredToken>(json) is { RefreshToken.Length: > 0, AccountId.Length: > 0 } stored ? stored : null;
        }
        catch (Exception ex)
        {
            // Damaged, or written by another Windows account: signed out, so sync asks to sign in again.
            logger.LogWarning("Reading the stored Dropbox sign-in failed: {Error}", ex.GetType().Name);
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
                throw new SyncAuthException("Not signed in to Dropbox.");
            if (!forceRefresh && _accessToken is { } cached && DateTime.UtcNow < _accessExpiresUtc - ExpiryMargin)
                return cached;

            var tokens = await client.RefreshAsync(stored.RefreshToken, ct);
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
        return await browser.RunAsync(
            redirectUri => CodeFlowRequest.Create(redirectUri, loginHint,
                (challenge, state) => client.BuildAuthorizationUrl(redirectUri, challenge, state)),
            async (request, code, token) => (await CompleteAsync(request, code, onlyExpectedAccount: false, token))!,
            ct);
    }

    /// <summary>
    /// Android: takes the address a browser tab opened Markd with. Finishes a sign-in that was running when Android
    /// closed Markd, so the next Connect or sync finds the account. Nobody is there to notice another account being chosen
    /// then, and the next sync would merge this device into it, so only the expected account is kept. True when an account
    /// was stored, so a linked device should sync now. Never throws.
    /// </summary>
    public async Task<bool> HandleRedirectAsync(string? address)
    {
        try
        {
            if (browser is not AppRedirectBrowser app || await app.HandleAsync(address) is not { } resumed)
                return false;

            await LoadAsync();
            var account = await CompleteAsync(resumed.Request, resumed.Code, onlyExpectedAccount: true, CancellationToken.None);
            logger.LogInformation(account is null
                ? "Dropped an interrupted Dropbox sign-in: another account, or signed out meanwhile"
                : "Finished a Dropbox sign-in that was interrupted");
            return account is not null;
        }
        catch (Exception ex)
        {
            // The user simply signs in again.
            logger.LogWarning("Finishing the interrupted Dropbox sign-in failed: {Error}", ex.GetType().Name);
            return false;
        }
    }

    public async Task SignOutAsync()
    {
        await _gate.WaitAsync();
        try
        {
            _signOuts++;
            _stored = null;
            _accessToken = null;
            _loaded = true;
            await store.ClearAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning("Deleting the stored Dropbox sign-in failed: {Error}", ex.GetType().Name);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Exchanges the code, reads the account and stores both. Nothing is stored when any step fails, or (null) when
    /// only the expected account counts and it is another one or the user signed out meanwhile.
    /// </summary>
    private async Task<CloudAccount?> CompleteAsync(CodeFlowRequest request, string code, bool onlyExpectedAccount, CancellationToken ct)
    {
        var signOuts = Volatile.Read(ref _signOuts);
        var tokens = await client.ExchangeCodeAsync(code, request.Verifier, request.RedirectUri, ct);
        var account = await client.GetAccountAsync(tokens.AccessToken, ct);
        var stored = new StoredToken(tokens.RefreshToken!, account.Id, account.Email);

        await _gate.WaitAsync(ct);
        try
        {
            if (onlyExpectedAccount
                && (_signOuts != signOuts
                    || (_stored is { } current && current.AccountId != account.Id)
                    || (request.LoginHint is { } hint && !string.Equals(hint, account.Email, StringComparison.OrdinalIgnoreCase))))
                return null;

            await store.WriteAsync(JsonSerializer.Serialize(stored));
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

    private sealed record StoredToken(string RefreshToken, string AccountId, string? Email);
}
