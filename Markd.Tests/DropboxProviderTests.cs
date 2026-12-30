using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Markd.Core.Sync;
using Markd.Services.Sync;
using Markd.Services.Sync.Cloud;
using Xunit;

namespace Markd.Tests;

public class DropboxProviderTests
{
    private const string Metadata = "https://api.dropboxapi.com/2/files/get_metadata";
    private const string Delete = "https://api.dropboxapi.com/2/files/delete_v2";
    private const string Download = "https://content.dropboxapi.com/2/files/download";
    private const string Upload = "https://content.dropboxapi.com/2/files/upload";
    private const string FileId = "id:a4ayc_80_OEAAAAAAAAAXw";
    private const string Rev1 = "01663e043acfe270000000357d24c01";
    private const string Rev2 = "01663e043dae3e10000000357d24c01";

    private sealed class FakeTokens : IAccessTokenSource
    {
        public CloudAccount? Account { get; set; } = new("dbid:abc", "me@example.com");

        public List<bool> Calls { get; } = [];

        public Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken ct)
        {
            Calls.Add(forceRefresh);
            return Task.FromResult("token-" + Calls.Count);
        }
    }

    private readonly FakeHttpHandler _http = new();
    private readonly FakeTokens _tokens = new();
    private readonly List<TimeSpan> _delays = [];
    private readonly DropboxProvider _provider;

    public DropboxProviderTests() => _provider = new DropboxProvider(
        new HttpClient(_http), _tokens, delay: (d, _) => { _delays.Add(d); return Task.CompletedTask; });

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string File(string rev, string id = FileId) =>
        $$"""{".tag":"file","name":"markd-sync.markd","id":"{{id}}","rev":"{{rev}}","server_modified":"2026-12-30T20:15:00Z"}""";

    private static string Error(string summary) => $$$"""{"error_summary":"{{{summary}}}","error":{".tag":"other"}}""";

    private static Func<HttpRequestMessage, CancellationToken, HttpResponseMessage> RateLimit(int? seconds) => (_, _) =>
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent(Error("too_many_requests/..")) };
        if (seconds is { } s)
            response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(s));
        return response;
    };

    private JsonElement Arg(int request = 0) => JsonDocument.Parse(_http.Requests[request].DropboxArg!).RootElement;

    [Fact]
    public void Identity_ComesFromTheTokenSource()
    {
        Assert.Equal("dropbox", _provider.Id);
        Assert.Equal("dbid:abc", _provider.AccountName);
        Assert.Equal("me@example.com", _provider.AccountLabel);
    }

    [Fact]
    public async Task GetInfo_NoFile_ReturnsNull()
    {
        _http.Respond(HttpStatusCode.Conflict, Error("path/not_found/.."));

        Assert.Null(await _provider.GetInfoAsync(Ct));

        var request = Assert.Single(_http.Requests);
        Assert.Equal(Metadata, request.Url);
        Assert.Equal("""{"path":"/markd-sync.markd"}""", Encoding.UTF8.GetString(request.Body));
        Assert.Equal("Bearer token-1", request.Authorization);
    }

    [Fact]
    public async Task Revision_IsFileIdColonRev()
    {
        _http.Respond(HttpStatusCode.OK, File(Rev1));

        var info = await _provider.GetInfoAsync(Ct);

        Assert.Equal(FileId + ":" + Rev1, info!.Revision);
        Assert.Equal(new DateTime(2026, 12, 30, 20, 15, 0, DateTimeKind.Utc), info.ModifiedUtc);
        Assert.Equal(DateTimeKind.Utc, info.ModifiedUtc.Kind);
    }

    [Fact]
    public async Task Download_TakesContentAndRevisionFromOneAnswer()
    {
        _http.Respond((_, _) =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([9, 8, 7]) };
            response.Headers.TryAddWithoutValidation("Dropbox-API-Result", File(Rev1));
            return response;
        });

        var file = await _provider.DownloadAsync(Ct);

        Assert.Equal([9, 8, 7], file!.Data);
        Assert.Equal(FileId + ":" + Rev1, file.Revision);
        Assert.Equal(Download, Assert.Single(_http.Requests).Url);
        Assert.Equal("/markd-sync.markd", Arg().GetProperty("path").GetString());
        // Without a type of its own, Android's HTTP stack may add a form type to a POST.
        Assert.Equal("application/octet-stream", _http.Requests[0].ContentType);
        Assert.Empty(_http.Requests[0].Body);
    }

    [Fact]
    public async Task Download_NoFile_ReturnsNull()
    {
        _http.Respond(HttpStatusCode.Conflict, Error("path/not_found/."));

        Assert.Null(await _provider.DownloadAsync(Ct));
    }

    [Fact]
    public async Task Download_WithoutTheResultHeader_Fails()
    {
        _http.RespondBytes([1]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => _provider.DownloadAsync(Ct));
    }

    [Fact]
    public async Task Create_AddsStrictly()
    {
        _http.Respond(HttpStatusCode.OK, File(Rev1));

        var revision = await _provider.UploadAsync([1, 2, 3], null, Ct);

        Assert.Equal(FileId + ":" + Rev1, revision);
        var request = Assert.Single(_http.Requests);
        Assert.Equal(Upload, request.Url);
        Assert.Equal([1, 2, 3], request.Body);
        Assert.Equal("application/octet-stream", request.ContentType);
        Assert.Equal("add", Arg().GetProperty("mode").GetString());
        Assert.True(Arg().GetProperty("strict_conflict").GetBoolean());
        Assert.False(Arg().GetProperty("autorename").GetBoolean());
    }

    [Fact]
    public async Task Update_SendsTheRevStrictly()
    {
        _http.Respond(HttpStatusCode.OK, File(Rev2));

        var revision = await _provider.UploadAsync([1], FileId + ":" + Rev1, Ct);

        Assert.Equal(FileId + ":" + Rev2, revision);
        Assert.Equal("update", Arg().GetProperty("mode").GetProperty(".tag").GetString());
        Assert.Equal(Rev1, Arg().GetProperty("mode").GetProperty("update").GetString());
        Assert.True(Arg().GetProperty("strict_conflict").GetBoolean());
        Assert.False(Arg().GetProperty("autorename").GetBoolean());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(FileId + ":" + Rev1)]
    public async Task Upload_Conflict_IsRevisionConflict(string? expected)
    {
        _http.Respond(HttpStatusCode.Conflict, Error("path/conflict/file/..."));

        await Assert.ThrowsAsync<RevisionConflictException>(() => _provider.UploadAsync([1], expected, Ct));
    }

    [Theory]
    [InlineData("01ITEM:\"{1D3C4B2A},1\"")]
    [InlineData(FileId)]
    [InlineData(FileId + ":")]
    [InlineData(FileId + ":not a rev")]
    [InlineData("")]
    public async Task Update_ForeignRevision_IsRevisionConflictWithoutWriting(string expected)
    {
        await Assert.ThrowsAsync<RevisionConflictException>(() => _provider.UploadAsync([1], expected, Ct));

        Assert.Empty(_http.Requests);
    }

    [Fact]
    public async Task Upload_FullDropbox_ReportsTheCodeAndIsNoConflict()
    {
        _http.Respond(HttpStatusCode.Conflict, Error("path/insufficient_space/.."));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _provider.UploadAsync([1], null, Ct));

        Assert.Equal("Creating the sync file failed with HTTP 409 (path/insufficient_space).", ex.Message);
    }

    [Fact]
    public async Task PlainTextError_IsReportedWithoutItsText()
    {
        _http.Respond((_, _) => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("secret detail") });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _provider.GetInfoAsync(Ct));

        Assert.Equal("Reading the sync file metadata failed with HTTP 400 (no code).", ex.Message);
    }

    [Fact]
    public async Task ExpiredToken_RetriesOnceWithForcedRefreshAndTheSameRequest()
    {
        _http.Respond(HttpStatusCode.Unauthorized, Error("expired_access_token/..")).Respond(HttpStatusCode.OK, File(Rev2));

        await _provider.UploadAsync([5], FileId + ":" + Rev1, Ct);

        Assert.Equal([false, true], _tokens.Calls);
        Assert.Equal("Bearer token-2", _http.Requests[1].Authorization);
        Assert.Equal(_http.Requests[0].DropboxArg, _http.Requests[1].DropboxArg);
        Assert.Equal(_http.Requests[0].Body, _http.Requests[1].Body);
    }

    [Fact]
    public async Task Unauthorized_Twice_MapsToSyncAuthException()
    {
        _http.Respond(HttpStatusCode.Unauthorized, Error("missing_scope/..")).Respond(HttpStatusCode.Unauthorized, Error("missing_scope/.."));

        await Assert.ThrowsAsync<SyncAuthException>(() => _provider.GetInfoAsync(Ct));
        Assert.Equal(2, _http.Requests.Count);
    }

    [Theory]
    [InlineData(3, 3)]
    [InlineData(null, 1)]
    public async Task RateLimit_WaitsAsAskedThenRetries(int? retryAfter, int expectedSeconds)
    {
        _http.Respond(RateLimit(retryAfter)).Respond(HttpStatusCode.OK, File(Rev1));

        Assert.NotNull(await _provider.GetInfoAsync(Ct));

        Assert.Equal([TimeSpan.FromSeconds(expectedSeconds)], _delays);
    }

    [Fact]
    public async Task RateLimit_LongPause_FailsWithoutWaiting()
    {
        _http.Respond(RateLimit(300));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _provider.GetInfoAsync(Ct));

        Assert.Contains("HTTP 429 (too_many_requests)", ex.Message);
        Assert.Empty(_delays);
    }

    [Fact]
    public async Task RateLimit_ThatGoesOn_FailsAfterTwoRetries()
    {
        _http.Respond(RateLimit(1)).Respond(RateLimit(1)).Respond(RateLimit(1));

        await Assert.ThrowsAsync<InvalidOperationException>(() => _provider.GetInfoAsync(Ct));

        Assert.Equal(2, _delays.Count);
    }

    [Fact]
    public async Task NetworkFailure_MapsToOffline()
    {
        _http.Throw(new HttpRequestException("no network"));

        await Assert.ThrowsAsync<SyncOfflineException>(() => _provider.DownloadAsync(Ct));
    }

    [Fact]
    public async Task HttpClientTimeout_MapsToOffline()
    {
        _http.Throw(new TaskCanceledException());

        await Assert.ThrowsAsync<SyncOfflineException>(() => _provider.GetInfoAsync(CancellationToken.None));
    }

    [Fact]
    public async Task CallerCancellation_IsNotOffline()
    {
        using var cts = new CancellationTokenSource();
        _http.Respond((_, ct) => { cts.Cancel(); throw new OperationCanceledException(ct); });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _provider.GetInfoAsync(cts.Token));
    }

    [Fact]
    public async Task Delete_MissingFile_IsNotAnError()
    {
        _http.Respond(HttpStatusCode.Conflict, Error("path_lookup/not_found/.."));

        await _provider.DeleteAsync(Ct);

        Assert.Equal(Delete, Assert.Single(_http.Requests).Url);
    }

    [Fact]
    public async Task Delete_OtherError_IsReported()
    {
        _http.Respond(HttpStatusCode.Conflict, Error("too_many_write_operations/."));

        await Assert.ThrowsAsync<InvalidOperationException>(() => _provider.DeleteAsync(Ct));
    }
}
