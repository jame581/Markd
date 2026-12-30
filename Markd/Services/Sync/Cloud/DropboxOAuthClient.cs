using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Markd.Core.Sync;
using static Markd.Services.Sync.Cloud.CloudHttp;

namespace Markd.Services.Sync.Cloud;

/// <summary>Tokens from Dropbox's token endpoint. A refresh returns no refresh token: the first one stays valid.</summary>
public sealed record DropboxTokens(string AccessToken, string? RefreshToken, DateTime ExpiresUtc);

/// <summary>
/// Dropbox OAuth for an installed app (authorization code with PKCE and no secret), without any UI. Transport failures
/// become <see cref="SyncOfflineException"/>, a refused grant <see cref="SyncAuthException"/>, and the caller's
/// cancellation passes through as OperationCanceledException.
/// </summary>
public sealed class DropboxOAuthClient(HttpClient http, string appKey)
{
    /// <summary>What sync needs, a subset of what the app is set up with at Dropbox.</summary>
    private static readonly string[] Scopes = ["account_info.read", "files.metadata.read", "files.content.read", "files.content.write"];
    private const string AuthorizationEndpoint = "https://www.dropbox.com/oauth2/authorize";
    private const string TokenEndpoint = "https://api.dropboxapi.com/oauth2/token";
    private const string AccountEndpoint = "https://api.dropboxapi.com/2/users/get_current_account";

    /// <summary>The consent page. Without a scope parameter Dropbox asks for all the permissions the app is set up with.</summary>
    public string BuildAuthorizationUrl(string redirectUri, string codeChallenge, string state)
    {
        (string Name, string Value)[] parameters =
        [
            ("client_id", appKey),
            ("redirect_uri", redirectUri),
            ("response_type", "code"),
            ("code_challenge", codeChallenge),
            ("code_challenge_method", "S256"),
            ("state", state),
            ("token_access_type", "offline"),
            // Otherwise a browser that approved Markd before returns at once, with whatever account it is signed in to.
            ("force_reapprove", "true"),
        ];
        return AuthorizationEndpoint + "?" + string.Join("&", parameters.Select(p => $"{p.Name}={Uri.EscapeDataString(p.Value)}"));
    }

    /// <summary>
    /// Exchanges the authorization code. No refresh token is a <see cref="SyncAuthException"/>, a grant without all
    /// the scopes sync needs a <see cref="SignInMissingPermissionException"/>.
    /// </summary>
    public async Task<DropboxTokens> ExchangeCodeAsync(string code, string verifier, string redirectUri, CancellationToken ct)
    {
        var (tokens, scope) = await RequestTokensAsync(new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = redirectUri,
        }, ct);

        // Without a scope field the grant equals the request (RFC 6749 5.1).
        if (scope is not null && Scopes.Except(scope.Split(' ')).Any())
            throw new SignInMissingPermissionException();
        if (string.IsNullOrEmpty(tokens.RefreshToken))
            throw new SyncAuthException("Dropbox returned no refresh token.");
        return tokens;
    }

    /// <summary>A new access token for a stored refresh token. A revoked grant is a <see cref="SyncAuthException"/>.</summary>
    public async Task<DropboxTokens> RefreshAsync(string refreshToken, CancellationToken ct) =>
        (await RequestTokensAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken }, ct)).Tokens;

    /// <summary>The account behind an access token: the stable account id and the email.</summary>
    public async Task<CloudAccount> GetAccountAsync(string accessToken, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, AccountEndpoint)
        {
            // The call has no arguments, which Dropbox wants as a JSON null.
            Content = new StringContent("null", Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var response = await SendAsync(http, request, ct);
        if (response.Status == HttpStatusCode.Unauthorized)
            throw new SyncAuthException("Dropbox refused the access token.");
        if (!IsSuccess(response.Status))
            throw new InvalidOperationException($"Reading the Dropbox account failed with HTTP {(int)response.Status}.");

        var root = Parse(response.Body);
        var id = GetString(root, "account_id");
        if (string.IsNullOrEmpty(id))
            throw new InvalidOperationException("The Dropbox account has no id.");
        return new CloudAccount(id, GetString(root, "email"));
    }

    private async Task<(DropboxTokens Tokens, string? Scope)> RequestTokensAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        form["client_id"] = appKey;
        var response = await SendAsync(http, new HttpRequestMessage(HttpMethod.Post, TokenEndpoint) { Content = new FormUrlEncodedContent(form) }, ct);
        var root = Parse(response.Body);
        if (!IsSuccess(response.Status))
        {
            // Only the error code: the description is Dropbox's text and never needed.
            var error = GetString(root, "error");
            if (error == "invalid_grant")
                throw new SyncAuthException("Dropbox refused the grant.");
            throw new InvalidOperationException($"The Dropbox token request failed with HTTP {(int)response.Status} ({error ?? "no error code"}).");
        }

        var accessToken = GetString(root, "access_token");
        if (string.IsNullOrEmpty(accessToken))
            throw new InvalidOperationException("Dropbox returned no access token.");
        var expiresIn = root.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var seconds) ? seconds : 3600;
        return (new DropboxTokens(accessToken, GetString(root, "refresh_token"), DateTime.UtcNow.AddSeconds(expiresIn)), GetString(root, "scope"));
    }
}
