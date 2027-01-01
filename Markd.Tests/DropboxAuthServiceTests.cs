using System.Net;
using Markd.Core.Sync;
using Markd.Services.Sync;
using Markd.Services.Sync.Cloud;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Markd.Tests;

public class DropboxAuthServiceTests
{
    private const string Redirect = "db-key://2/token";
    private const string Exchanged = """{"access_token":"access-1","expires_in":14400,"refresh_token":"refresh-1","scope":"account_info.read files.content.read files.content.write files.metadata.read"}""";
    private const string Refreshed = """{"access_token":"access-2","expires_in":14400}""";
    private const string StoredMe = """{"RefreshToken":"refresh-0","AccountId":"dbid:me","Email":"me@example.com"}""";

    private readonly FakeHttpHandler _http = new();
    private readonly FakeSecretText _store = new();
    private readonly FakeSecretText _pending = new();
    private string _url = "";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A new service over the same stores, as after a restart.</summary>
    private DropboxAuthService Service() => new(
        new DropboxOAuthClient(new HttpClient(_http), "key"),
        new AppRedirectBrowser(Redirect, url => { _url = url; return Task.CompletedTask; }, _pending, TimeProvider.System, NullLogger.Instance),
        _store, NullLogger<DropboxAuthService>.Instance);

    private string Answer(string rest) => $"{Redirect}?state={_url.Split("state=")[1].Split('&')[0]}&{rest}";

    private static string Account(string id = "dbid:me", string email = "me@example.com") => $$"""{"account_id":"{{id}}","email":"{{email}}"}""";

    [Fact]
    public async Task SignIn_StoresTheAccount_AndARestartFindsIt()
    {
        var service = Service();
        _http.Respond(HttpStatusCode.OK, Exchanged).Respond(HttpStatusCode.OK, Account());
        var signIn = service.SignInAsync(null, Ct);
        await service.HandleRedirectAsync(Answer("code=c"));

        Assert.Equal(new CloudAccount("dbid:me", "me@example.com"), await signIn);
        Assert.Equal("access-1", await service.GetAccessTokenAsync(false, Ct));

        var restarted = Service();
        await restarted.LoadAsync();
        Assert.Equal(new CloudAccount("dbid:me", "me@example.com"), restarted.Account);
    }

    [Fact]
    public async Task SignIn_AccountReadFails_StoresNothing()
    {
        var service = Service();
        _http.Respond(HttpStatusCode.OK, Exchanged).Throw(new HttpRequestException());
        var signIn = service.SignInAsync(null, Ct);
        await service.HandleRedirectAsync(Answer("code=c"));

        await Assert.ThrowsAsync<SyncOfflineException>(() => signIn);
        Assert.Null(service.Account);
        Assert.Null(_store.Value);
    }

    [Fact]
    public async Task SignIn_Cancelled_IsNullAndStoresNothing()
    {
        using var cts = new CancellationTokenSource();
        var service = Service();
        var signIn = service.SignInAsync(null, cts.Token);
        await cts.CancelAsync();

        Assert.Null(await signIn);
        await service.HandleRedirectAsync(Answer("code=late"));
        Assert.Null(service.Account);
        Assert.Empty(_http.Requests);
    }

    [Fact]
    public async Task ClosedDuringSignIn_TheRedirectFinishesIt()
    {
        _ = Service().SignInAsync(null, Ct);
        _http.Respond(HttpStatusCode.OK, Exchanged).Respond(HttpStatusCode.OK, Account());
        var restarted = Service();

        Assert.True(await restarted.HandleRedirectAsync(Answer("code=c")));

        Assert.Equal("dbid:me", restarted.Account!.Id);
        Assert.NotNull(_store.Value);
        Assert.Null(_pending.Value);
    }

    // Nobody confirmed the other account, and the next sync would merge this device into it.
    [Theory]
    [InlineData("me@example.com", null)]
    [InlineData(null, StoredMe)]
    public async Task ClosedDuringSignIn_AnotherAccountIsNotKept(string? loginHint, string? stored)
    {
        _store.Value = stored;
        _ = Service().SignInAsync(loginHint, Ct);
        _http.Respond(HttpStatusCode.OK, Exchanged).Respond(HttpStatusCode.OK, Account("dbid:other", "other@example.com"));
        var restarted = Service();

        Assert.False(await restarted.HandleRedirectAsync(Answer("code=c")));

        Assert.Equal(stored, _store.Value);
        Assert.Equal(stored is null ? null : "dbid:me", restarted.Account?.Id);
    }

    [Fact]
    public async Task ClosedDuringSignIn_AFailedExchangeDoesNotThrow()
    {
        _ = Service().SignInAsync(null, Ct);
        _http.Throw(new HttpRequestException());
        var restarted = Service();

        Assert.False(await restarted.HandleRedirectAsync(Answer("code=c")));

        Assert.Null(restarted.Account);
    }

    [Fact]
    public async Task ClosedDuringSignIn_SignedOutWhileFinishing_StaysSignedOut()
    {
        _ = Service().SignInAsync(null, Ct);
        var restarted = Service();
        _http.Respond(HttpStatusCode.OK, Exchanged).Respond((_, _) =>
        {
            restarted.SignOutAsync().GetAwaiter().GetResult(); // the fake store completes at once
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Account()) };
        });

        Assert.False(await restarted.HandleRedirectAsync(Answer("code=c")));

        Assert.Null(restarted.Account);
        Assert.Null(_store.Value);
    }

    [Fact]
    public async Task AccessToken_IsCachedUntilARefreshIsForced()
    {
        _store.Value = StoredMe;
        var service = Service();
        _http.Respond(HttpStatusCode.OK, Refreshed).Respond(HttpStatusCode.OK, Refreshed);

        await service.GetAccessTokenAsync(false, Ct);
        await service.GetAccessTokenAsync(false, Ct);
        Assert.Single(_http.Requests);

        await service.GetAccessTokenAsync(true, Ct);
        Assert.Equal(2, _http.Requests.Count);
    }

    [Fact]
    public async Task AccessToken_CloseToItsEnd_IsRefreshed()
    {
        _store.Value = StoredMe;
        var service = Service();
        _http.Respond(HttpStatusCode.OK, """{"access_token":"short","expires_in":30}""").Respond(HttpStatusCode.OK, Refreshed);

        await service.GetAccessTokenAsync(false, Ct);

        Assert.Equal("access-2", await service.GetAccessTokenAsync(false, Ct));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("""{"RefreshToken":"","AccountId":"dbid:me"}""")]
    public async Task NothingUsableStored_IsSignedOut(string? stored)
    {
        _store.Value = stored;
        var service = Service();
        await service.LoadAsync();

        Assert.Null(service.Account);
        await Assert.ThrowsAsync<SyncAuthException>(() => service.GetAccessTokenAsync(false, Ct));
    }

    [Fact]
    public async Task UnreadableStore_IsSignedOut()
    {
        _store.Broken = true;
        var service = Service();
        await service.LoadAsync();

        Assert.Null(service.Account);
    }

    [Fact]
    public async Task SignOut_ForgetsWithoutACallToDropbox()
    {
        _store.Value = StoredMe;
        var service = Service();
        await service.LoadAsync();
        await service.SignOutAsync();

        Assert.Null(service.Account);
        Assert.Null(_store.Value);
        Assert.Empty(_http.Requests);
    }
}
