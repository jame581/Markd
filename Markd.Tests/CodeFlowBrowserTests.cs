using System.Net;
using System.Net.Sockets;
using Markd.Core.Sync;
using Markd.Services.Sync;
using Markd.Services.Sync.Cloud;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Markd.Tests;

/// <summary>An in-memory secret that survives the objects using it, like the real store survives the app.</summary>
public sealed class FakeSecretText : ISecretText
{
    public string? Value { get; set; }

    public bool Broken { get; set; }

    public Task<string?> ReadAsync() => Broken ? throw new InvalidOperationException() : Task.FromResult(Value);

    public Task WriteAsync(string value)
    {
        if (Broken)
            throw new InvalidOperationException();
        Value = value;
        return Task.CompletedTask;
    }

    public Task ClearAsync()
    {
        Value = null;
        return Task.CompletedTask;
    }
}

public class LoopbackBrowserTests
{
    private static readonly CloudAccount Me = new("id-1", "me@example.com");
    private readonly TaskCompletionSource<CodeFlowRequest> _opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HttpClient _tab = new() { Timeout = TimeSpan.FromSeconds(10) };
    private CodeFlowRequest? _request;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private LoopbackBrowser Browser(int? port = null) =>
        new("Test", _ => _opened.TrySetResult(_request!), NullLogger.Instance, port);

    private Task<CloudAccount?> Run(LoopbackBrowser browser, Func<CodeFlowRequest, string, Task<CloudAccount>>? complete = null, CancellationToken? ct = null) =>
        browser.RunAsync(
            redirect => _request = CodeFlowRequest.Create(redirect, null, (challenge, state) => "https://example.com/?" + challenge + state),
            (request, code, _) => complete is null ? Task.FromResult(Me) : complete(request, code), ct ?? Ct);

    private async Task<HttpStatusCode> Visit(string pathAndQuery)
    {
        var request = await _opened.Task.WaitAsync(Ct);
        return (await _tab.GetAsync(request.RedirectUri + pathAndQuery, Ct)).StatusCode;
    }

    [Fact]
    public async Task Redirect_CompletesWithTheCode()
    {
        string? seen = null;
        var run = Run(Browser(), (_, code) => { seen = code; return Task.FromResult(Me); });

        Assert.Equal(HttpStatusCode.NotFound, await Visit("favicon.ico"));
        Assert.Equal(HttpStatusCode.BadRequest, await Visit("?state=other&code=evil"));
        Assert.False(run.IsCompleted);
        Assert.Equal(HttpStatusCode.OK, await Visit($"?state={_request!.State}&code=code-1"));

        Assert.Equal(Me, await run);
        Assert.Equal("code-1", seen);
    }

    [Fact]
    public async Task Declined_IsNull()
    {
        var run = Run(Browser());
        await Visit($"?state={(await _opened.Task).State}&error=access_denied");

        Assert.Null(await run);
    }

    [Fact]
    public async Task Refused_ThrowsSyncAuthException()
    {
        var run = Run(Browser());
        await Visit($"?state={(await _opened.Task).State}&error=server_error");

        await Assert.ThrowsAsync<SyncAuthException>(() => run);
    }

    [Fact]
    public async Task FailureWhileCompleting_PassesThrough()
    {
        var run = Run(Browser(), (_, _) => throw new SignInMissingPermissionException());
        await Visit($"?state={(await _opened.Task).State}&code=c");

        await Assert.ThrowsAsync<SignInMissingPermissionException>(() => run);
    }

    [Fact]
    public async Task Cancel_IsNullAndStopsListening()
    {
        using var cts = new CancellationTokenSource();
        var run = Run(Browser(), ct: cts.Token);
        var request = await _opened.Task.WaitAsync(Ct);

        await cts.CancelAsync();

        Assert.Null(await run);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => _tab.GetAsync(request.RedirectUri, Ct));
    }

    [Fact]
    public async Task PreferredPort_IsUsedWhenFree_AndReplacedWhenBusy()
    {
        var blocker = new TcpListener(IPAddress.Loopback, 0);
        blocker.Start();
        var port = ((IPEndPoint)blocker.LocalEndpoint).Port;
        try
        {
            var run = Run(Browser(port));
            var request = await _opened.Task.WaitAsync(Ct);
            Assert.NotEqual($"http://127.0.0.1:{port}/", request.RedirectUri);
            Assert.StartsWith("http://127.0.0.1:", request.RedirectUri);
            await Visit($"?state={request.State}&error=access_denied");
            await run;
        }
        finally
        {
            blocker.Stop();
        }

        using var cts = new CancellationTokenSource();
        var second = Run(Browser(port), ct: cts.Token);
        Assert.Equal($"http://127.0.0.1:{port}/", _request!.RedirectUri);
        await cts.CancelAsync();
        await second;
    }
}

public class AppRedirectBrowserTests
{
    private const string Redirect = "db-key://2/token";
    private static readonly CloudAccount Me = new("id-1", "me@example.com");
    private readonly FakeSecretText _store = new();
    private readonly FakeTimeProvider _time = new();
    private CodeFlowRequest? _request;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private AppRedirectBrowser Browser() => new(Redirect, _ => Task.CompletedTask, _store, _time, NullLogger.Instance);

    private Task<CloudAccount?> Run(AppRedirectBrowser browser, List<string>? codes = null, CancellationToken? ct = null) =>
        browser.RunAsync(
            redirect => _request = CodeFlowRequest.Create(redirect, "me@example.com", (challenge, state) => "https://example.com/" + challenge + state),
            (_, code, _) => { codes?.Add(code); return Task.FromResult(Me); }, ct ?? Ct);

    private string Answer(string rest) => $"{Redirect}?state={_request!.State}&{rest}";

    [Fact]
    public async Task Redirect_CompletesTheRunningSignIn_AndForgetsIt()
    {
        var browser = Browser();
        var codes = new List<string>();
        var run = Run(browser, codes);
        Assert.NotNull(_store.Value);

        Assert.Null(await browser.HandleAsync(Answer("code=code%2D1")));

        Assert.Equal(Me, await run);
        Assert.Equal(["code-1"], codes);
        Assert.Null(_store.Value);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("db-key://2/token")]
    [InlineData("db-key://2/token?code=evil")]
    [InlineData("db-key://2/token?code=evil&state=other")]
    [InlineData("db-other://2/token?code=evil")]
    public async Task ForeignAddress_IsIgnoredAndTheSignInGoesOn(string? address)
    {
        var browser = Browser();
        var run = Run(browser);

        Assert.Null(await browser.HandleAsync(address));
        Assert.False(run.IsCompleted);

        await browser.HandleAsync(Answer("code=c"));
        Assert.Equal(Me, await run);
    }

    [Fact]
    public async Task Declined_IsNull()
    {
        var browser = Browser();
        var run = Run(browser);
        await browser.HandleAsync(Answer("error=access_denied"));

        Assert.Null(await run);
        Assert.Null(_store.Value);
    }

    [Fact]
    public async Task Cancelled_IgnoresTheLateRedirect()
    {
        using var cts = new CancellationTokenSource();
        var browser = Browser();
        var codes = new List<string>();
        var run = Run(browser, codes, cts.Token);
        await cts.CancelAsync();
        Assert.Null(await run);

        Assert.Null(await browser.HandleAsync(Answer("code=late")));
        Assert.Empty(codes);
        Assert.Null(_store.Value);
    }

    [Fact]
    public async Task AfterARestart_TheStoredSignInIsReturnedOnce()
    {
        _ = Run(Browser());
        Assert.DoesNotContain("example.com/", _store.Value);
        _time.Advance(TimeSpan.FromMinutes(10));
        var restarted = Browser();

        var resumed = await restarted.HandleAsync(Answer("code=code-1"));

        Assert.Equal("code-1", resumed!.Value.Code);
        Assert.Equal(_request!.Verifier, resumed.Value.Request.Verifier);
        Assert.Equal(Redirect, resumed.Value.Request.RedirectUri);
        Assert.Equal("me@example.com", resumed.Value.Request.LoginHint);
        Assert.Null(await restarted.HandleAsync(Answer("code=code-1")));
    }

    [Fact]
    public async Task AfterARestart_AForeignStateIsIgnoredAndKeepsTheStoredSignIn()
    {
        _ = Run(Browser());

        Assert.Null(await Browser().HandleAsync(Redirect + "?state=other&code=evil"));

        Assert.NotNull(_store.Value);
    }

    [Fact]
    public async Task AfterARestart_AnOldOrDeclinedSignInIsDropped()
    {
        _ = Run(Browser());
        Assert.Null(await Browser().HandleAsync(Answer("error=access_denied")));
        Assert.Null(_store.Value);

        _ = Run(Browser());
        _time.Advance(TimeSpan.FromMinutes(16));
        Assert.Null(await Browser().HandleAsync(Answer("code=c")));
        Assert.Null(_store.Value);
    }

    [Fact]
    public async Task BrokenStore_DoesNotStopTheSignIn()
    {
        _store.Broken = true;
        var browser = Browser();
        var run = Run(browser);
        await browser.HandleAsync(Answer("code=c"));

        Assert.Equal(Me, await run);
        Assert.Null(await browser.HandleAsync(Answer("code=c")));
    }
}
