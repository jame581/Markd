using System.Net;
using System.Text;
using Markd.Core.Sync;
using Markd.Services.Sync;
using Markd.Services.Sync.Cloud;
using Xunit;

namespace Markd.Tests;

public class DropboxOAuthClientTests
{
    private const string Scope = "account_info.read files.content.read files.content.write files.metadata.read";
    private readonly FakeHttpHandler _http = new();
    private readonly DropboxOAuthClient _client;

    public DropboxOAuthClientTests() => _client = new DropboxOAuthClient(new HttpClient(_http), "app-key");

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Tokens(string scope = Scope, string refresh = "refresh-1") =>
        $$"""{"access_token":"access-1","expires_in":14400,"refresh_token":"{{refresh}}","scope":"{{scope}}","account_id":"dbid:a"}""";

    private Dictionary<string, string> Form(int request = 0) => Encoding.UTF8.GetString(_http.Requests[request].Body)
        .Split('&').Select(p => p.Split('=')).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));

    [Fact]
    public void AuthorizationUrl_AsksForACodeWithPkceAndOfflineAccess()
    {
        var url = _client.BuildAuthorizationUrl("db-app-key://2/token", "challenge", "state-1");

        Assert.Equal("https://www.dropbox.com/oauth2/authorize?client_id=app-key&redirect_uri=db-app-key%3A%2F%2F2%2Ftoken"
            + "&response_type=code&code_challenge=challenge&code_challenge_method=S256&state=state-1&token_access_type=offline&force_reapprove=true", url);
    }

    [Fact]
    public async Task Exchange_PostsTheVerifierAndNoSecret()
    {
        _http.Respond(HttpStatusCode.OK, Tokens());

        var tokens = await _client.ExchangeCodeAsync("code-1", "verifier-1", "http://127.0.0.1:53682/", Ct);

        Assert.Equal("access-1", tokens.AccessToken);
        Assert.Equal("refresh-1", tokens.RefreshToken);
        Assert.InRange(tokens.ExpiresUtc, DateTime.UtcNow.AddHours(3.9), DateTime.UtcNow.AddHours(4));
        Assert.Equal("https://api.dropboxapi.com/oauth2/token", _http.Requests[0].Url);
        Assert.Equal(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = "code-1",
            ["code_verifier"] = "verifier-1",
            ["redirect_uri"] = "http://127.0.0.1:53682/",
            ["client_id"] = "app-key",
        }, Form());
    }

    [Fact]
    public async Task Exchange_WithoutAllPermissions_ThrowsMissingPermission()
    {
        _http.Respond(HttpStatusCode.OK, Tokens("account_info.read files.content.read files.metadata.read"));

        await Assert.ThrowsAsync<SignInMissingPermissionException>(() => _client.ExchangeCodeAsync("c", "v", "r", Ct));
    }

    [Fact]
    public async Task Exchange_WithoutRefreshToken_ThrowsSyncAuthException()
    {
        _http.Respond(HttpStatusCode.OK, Tokens(refresh: ""));

        await Assert.ThrowsAsync<SyncAuthException>(() => _client.ExchangeCodeAsync("c", "v", "r", Ct));
    }

    [Fact]
    public async Task Refresh_NeedsOnlyTheAppKey()
    {
        _http.Respond(HttpStatusCode.OK, """{"access_token":"access-2","expires_in":14400}""");

        var tokens = await _client.RefreshAsync("refresh-1", Ct);

        Assert.Equal("access-2", tokens.AccessToken);
        Assert.Null(tokens.RefreshToken);
        Assert.Equal(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = "refresh-1",
            ["client_id"] = "app-key",
        }, Form());
    }

    [Fact]
    public async Task Refresh_Revoked_ThrowsSyncAuthException()
    {
        _http.Respond(HttpStatusCode.BadRequest, """{"error":"invalid_grant","error_description":"secret detail"}""");

        await Assert.ThrowsAsync<SyncAuthException>(() => _client.RefreshAsync("r", Ct));
    }

    [Fact]
    public async Task Refresh_ServerError_IsNoSignInProblem()
    {
        _http.Respond(HttpStatusCode.ServiceUnavailable);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _client.RefreshAsync("r", Ct));
        Assert.Equal("The Dropbox token request failed with HTTP 503 (no error code).", ex.Message);
    }

    [Fact]
    public async Task Refresh_NetworkFailure_ThrowsSyncOfflineException()
    {
        _http.Throw(new HttpRequestException());

        await Assert.ThrowsAsync<SyncOfflineException>(() => _client.RefreshAsync("r", Ct));
    }

    [Fact]
    public async Task GetAccount_ReadsIdAndEmail()
    {
        _http.Respond(HttpStatusCode.OK, """{"account_id":"dbid:a","email":"me@example.com"}""");

        Assert.Equal(new CloudAccount("dbid:a", "me@example.com"), await _client.GetAccountAsync("access-1", Ct));

        Assert.Equal("Bearer access-1", _http.Requests[0].Authorization);
        Assert.Equal("null", Encoding.UTF8.GetString(_http.Requests[0].Body));
    }
}
