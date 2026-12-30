using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Markd.Core.Sync;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static Markd.Services.Sync.Cloud.CloudHttp;

namespace Markd.Services.Sync.Cloud;

/// <summary>
/// Sync through <c>markd-sync.markd</c> in the Dropbox app folder. The revision is <c>&lt;file id&gt;:&lt;rev&gt;</c>:
/// Dropbox only promises that a rev is unique for one file. Every upload sends <c>strict_conflict=true</c>: without it
/// Dropbox creates a file again that another device deleted, and answers success for identical content whatever the rev.
/// Transport failures and HttpClient timeouts become <see cref="SyncOfflineException"/>, a refused token (after one
/// forced refresh) <see cref="SyncAuthException"/>, and the caller's cancellation passes through as
/// OperationCanceledException.
/// </summary>
public sealed class DropboxProvider(
    HttpClient http, IAccessTokenSource tokens, ILogger<DropboxProvider>? logger = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null) : ICloudSyncProvider
{
    private readonly ILogger _logger = logger ?? NullLogger<DropboxProvider>.Instance;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    private const string FilePath = "/markd-sync.markd";
    private const string MetadataUrl = "https://api.dropboxapi.com/2/files/get_metadata";
    private const string DeleteUrl = "https://api.dropboxapi.com/2/files/delete_v2";
    private const string DownloadUrl = "https://content.dropboxapi.com/2/files/download";
    private const string UploadUrl = "https://content.dropboxapi.com/2/files/upload";

    /// <summary>Dropbox's documented limit for an upload in one request.</summary>
    private const int MaxUploadBytes = 150 * 1024 * 1024;

    /// <summary>A rate limit is waited out this many times, and only when Dropbox asks for a short pause.</summary>
    private const int MaxRateLimitRetries = 2;
    private static readonly TimeSpan MaxRateLimitPause = TimeSpan.FromSeconds(10);

    public const string ProviderId = "dropbox";

    public string Id => ProviderId;

    public string? AccountName => tokens.Account?.Id;

    public string? AccountLabel => tokens.Account?.Email;

    public async Task<RemoteInfo?> GetInfoAsync(CancellationToken ct)
    {
        var response = await SendAsync(() => RpcRequest(MetadataUrl), ct);
        if (IsError(response, "path/not_found"))
            return null;
        if (!IsSuccess(response.Status))
            throw Unexpected("Reading the sync file metadata", response);

        var root = Parse(response.Body);
        if (!root.TryGetProperty("server_modified", out var modified) || !modified.TryGetDateTimeOffset(out var modifiedAt))
            throw new InvalidOperationException("Dropbox returned incomplete file metadata.");
        return new RemoteInfo(RevisionOf(root), modifiedAt.UtcDateTime);
    }

    public async Task<RemoteFile?> DownloadAsync(CancellationToken ct)
    {
        var response = await SendAsync(() => ContentRequest(DownloadUrl, new { path = FilePath }, []), ct);
        if (IsError(response, "path/not_found"))
            return null;
        if (!IsSuccess(response.Status))
            throw Unexpected("Downloading the sync file", response);

        // The header describes exactly the bytes in this answer, so label and content cannot be from two versions.
        return new RemoteFile(response.Body, RevisionOf(Parse(Encoding.UTF8.GetBytes(response.DropboxResult ?? ""))));
    }

    public async Task<string> UploadAsync(byte[] data, string? expectedRevision, CancellationToken ct)
    {
        if (data.Length > MaxUploadBytes)
            throw new InvalidOperationException("The sync file is too large for a Dropbox upload.");

        object mode = "add";
        if (expectedRevision is not null)
        {
            // The id contains a colon itself ("id:..."), a rev never does.
            var rev = expectedRevision[(expectedRevision.LastIndexOf(':') + 1)..];
            if (!expectedRevision.StartsWith("id:", StringComparison.Ordinal) || rev.Length < 9 || !rev.All(char.IsAsciiHexDigitLower))
                throw new RevisionConflictException(); // not a revision of this provider
            mode = new Dictionary<string, string> { [".tag"] = "update", ["update"] = rev };
        }

        var arg = new { path = FilePath, mode, autorename = false, mute = true, strict_conflict = true };
        var response = await SendAsync(() => ContentRequest(UploadUrl, arg, data), ct);
        if (IsError(response, "path/conflict"))
            throw new RevisionConflictException();
        if (!IsSuccess(response.Status))
            throw Unexpected(expectedRevision is null ? "Creating the sync file" : "Updating the sync file", response);
        return RevisionOf(Parse(response.Body));
    }

    public async Task DeleteAsync(CancellationToken ct)
    {
        var response = await SendAsync(() => RpcRequest(DeleteUrl), ct);
        if (!IsSuccess(response.Status) && !IsError(response, "path_lookup/not_found"))
            throw Unexpected("Deleting the sync file", response);
    }

    private static HttpRequestMessage RpcRequest(string url) => new(HttpMethod.Post, url)
    {
        Content = new StringContent(JsonSerializer.Serialize(new { path = FilePath }), Encoding.UTF8, "application/json"),
    };

    private static HttpRequestMessage ContentRequest(string url, object arg, byte[] data)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.TryAddWithoutValidation("Dropbox-API-Arg", JsonSerializer.Serialize(arg));
        // Also for a download, which has no body: some HTTP stacks add a form type to a POST without one.
        request.Content = new ByteArrayContent(data) { Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") } };
        return request;
    }

    private static string RevisionOf(JsonElement file)
    {
        var id = GetString(file, "id");
        var rev = GetString(file, "rev");
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(rev))
            throw new InvalidOperationException("Dropbox returned no file id or rev.");
        return id + ":" + rev;
    }

    /// <summary>
    /// Sends with a bearer token, retrying once with a forced refresh after a 401 and a few times after a rate limit
    /// that asks for a short pause. The request is built anew for each attempt, so it carries the same rev and body.
    /// </summary>
    private async Task<CloudResponse> SendAsync(Func<HttpRequestMessage> build, CancellationToken ct)
    {
        var refreshed = false;
        var rateLimited = 0;
        while (true)
        {
            var token = await tokens.GetAccessTokenAsync(forceRefresh: refreshed, ct);
            var request = build();
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var response = await CloudHttp.SendAsync(http, request, ct);

            if (response.Status == HttpStatusCode.Unauthorized)
            {
                if (refreshed)
                    throw new SyncAuthException("Dropbox refused the access token.");
                _logger.LogDebug("Dropbox refused the access token, retrying with a refreshed one");
                refreshed = true;
                continue;
            }

            if (response.Status == HttpStatusCode.TooManyRequests && rateLimited < MaxRateLimitRetries)
            {
                var pause = response.RetryAfter ?? TimeSpan.FromSeconds(1);
                if (pause <= MaxRateLimitPause)
                {
                    rateLimited++;
                    _logger.LogInformation("Dropbox limits the request rate, waiting {Seconds} s", pause.TotalSeconds);
                    await _delay(pause, ct);
                    continue;
                }
            }

            return response;
        }
    }

    /// <summary>
    /// Endpoint errors are HTTP 409 with an error_summary such as "path/conflict/file/..", whose end is not stable.
    /// </summary>
    private static bool IsError(CloudResponse response, string code) =>
        response.Status == HttpStatusCode.Conflict
        && ErrorSummary(response) is { } summary
        && (summary == code || summary.StartsWith(code + "/", StringComparison.Ordinal));

    /// <summary>Only the status and Dropbox's error code, never the text a plain error answer carries.</summary>
    private static InvalidOperationException Unexpected(string action, CloudResponse response) =>
        new($"{action} failed with HTTP {(int)response.Status} ({ErrorSummary(response)?.TrimEnd('.', '/') ?? "no code"}).");

    private static string? ErrorSummary(CloudResponse response) => GetString(Parse(response.Body), "error_summary");
}
