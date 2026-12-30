using System.Net;
using System.Text.Json;
using Markd.Core.Sync;

namespace Markd.Services.Sync.Cloud;

/// <summary>A cloud API response, read in full.</summary>
internal sealed record CloudResponse(HttpStatusCode Status, byte[] Body, string? ETag, Uri? Location)
{
    /// <summary>How long a rate-limited caller should wait, when the server gave a number of seconds.</summary>
    public TimeSpan? RetryAfter { get; init; }

    /// <summary>Dropbox's Dropbox-API-Result header: the file's metadata as JSON beside a content download.</summary>
    public string? DropboxResult { get; init; }
}

/// <summary>HTTP and JSON plumbing shared by the cloud sync providers.</summary>
internal static class CloudHttp
{
    /// <summary>
    /// Sends the request as is (disposing it) and reads the whole response. Never adds a token. Transport failures (see
    /// <see cref="IsTransportFailure"/>) and HttpClient's own timeout become <see cref="SyncOfflineException"/>; the caller's cancellation passes through.
    /// </summary>
    public static async Task<CloudResponse> SendAsync(HttpClient http, HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            using (request)
            {
                using var response = await http.SendAsync(request, ct);
                var body = await response.Content.ReadAsByteArrayAsync(ct);
                var etag = response.Headers.TryGetValues("ETag", out var values) ? values.FirstOrDefault() : null;
                var dropboxResult = response.Headers.TryGetValues("Dropbox-API-Result", out var results) ? results.FirstOrDefault() : null;
                return new CloudResponse(response.StatusCode, body, etag, response.Headers.Location)
                {
                    RetryAfter = response.Headers.RetryAfter?.Delta,
                    DropboxResult = dropboxResult,
                };
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            // HttpClient's own timeout, not the caller.
            throw new SyncOfflineException(null, ex);
        }
        catch (Exception ex) when (IsTransportFailure(ex) && ct.IsCancellationRequested)
        {
            // AndroidMessageHandler can report the caller's cancellation as a WebException.
            throw new OperationCanceledException(null, ex, ct);
        }
        catch (Exception ex) when (IsTransportFailure(ex))
        {
            throw new SyncOfflineException(null, ex);
        }
    }

    /// <summary>
    /// A request that never reached the server or got no answer. SocketsHttpHandler reports that as
    /// <see cref="HttpRequestException"/>; Android's default AndroidMessageHandler as <see cref="WebException"/> (for
    /// example NameResolutionFailure wrapping Java's UnknownHostException when the device is offline).
    /// A failure after the caller cancelled is that cancellation, not offline.
    /// </summary>
    public static bool IsTransportFailure(Exception ex) => ex is HttpRequestException or WebException;

    public static bool IsSuccess(HttpStatusCode status) => (int)status is >= 200 and <= 299;

    /// <summary>The JSON object in the body, or an empty object when there is none or it is not JSON.</summary>
    public static JsonElement Parse(byte[] body)
    {
        try
        {
            using var document = JsonDocument.Parse(body.Length == 0 ? "{}"u8.ToArray() : body);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
                return document.RootElement.Clone();
        }
        catch (JsonException)
        {
        }

        using var empty = JsonDocument.Parse("{}");
        return empty.RootElement.Clone();
    }

    public static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
