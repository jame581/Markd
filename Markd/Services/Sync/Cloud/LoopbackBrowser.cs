using System.Net;
using System.Net.Sockets;
using System.Text;
using Markd.Core.Localization;
using Markd.Core.Sync;
using Microsoft.Extensions.Logging;

namespace Markd.Services.Sync.Cloud;

/// <summary>
/// Windows: the default browser with a redirect to a listener on 127.0.0.1, which answers with a short page in the
/// app's language. Listens on the preferred port when it is free, otherwise (or without one) on any free port.
/// </summary>
public sealed class LoopbackBrowser(string providerName, Action<string> openBrowser, ILogger logger, int? preferredPort = null)
    : ICodeFlowBrowser
{
    private const int ListenAttempts = 10;

    public async Task<CloudAccount?> RunAsync(
        Func<string, CodeFlowRequest> create,
        Func<CodeFlowRequest, string, CancellationToken, Task<CloudAccount>> complete,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return null;

        using var listener = StartListener(out var redirectUri);
        // Stopping the listener ends the pending GetContextAsync, so Cancel on the waiting panel returns at once.
        using var stop = ct.Register(() => StopQuietly(listener));
        try
        {
            var request = create(redirectUri);
            openBrowser(request.Url);

            while (true)
            {
                var context = await listener.GetContextAsync();
                var query = context.Request.QueryString;
                if (context.Request.Url?.AbsolutePath != "/" || query["state"] is not { } returnedState)
                {
                    // The browser also asks for a favicon; nothing else concerns this sign-in.
                    Respond(context, HttpStatusCode.NotFound, null);
                    continue;
                }

                if (!request.Matches(returnedState))
                {
                    // A stale tab from an earlier attempt: keep waiting for this attempt's redirect.
                    logger.LogInformation("Ignored a {Provider} redirect from another sign-in attempt", providerName);
                    Respond(context, HttpStatusCode.BadRequest, Strings.Sync_BrowserFailed);
                    continue;
                }

                if (query["error"] is { } error)
                {
                    Respond(context, HttpStatusCode.OK, Strings.Sync_BrowserFailed);
                    if (error == "access_denied")
                        return null;
                    throw new SyncAuthException($"{providerName} refused the sign-in.");
                }

                if (query["code"] is not { Length: > 0 } code)
                {
                    Respond(context, HttpStatusCode.BadRequest, Strings.Sync_BrowserFailed);
                    throw new SyncAuthException($"{providerName} returned no authorization code.");
                }

                try
                {
                    var account = await complete(request, code, ct);
                    Respond(context, HttpStatusCode.OK, Strings.Sync_BrowserDone);
                    return account;
                }
                catch
                {
                    Respond(context, HttpStatusCode.OK, Strings.Sync_BrowserFailed);
                    throw;
                }
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Cancelled (the stopped listener throws HttpListenerException or ObjectDisposedException, the token
            // calls OperationCanceledException): null, as the contract says.
            return null;
        }
        finally
        {
            StopQuietly(listener);
        }
    }

    /// <summary>Another process can take a free port before the listener does, so this tries a few.</summary>
    private HttpListener StartListener(out string redirectUri)
    {
        for (var attempt = 1; ; attempt++)
        {
            var port = attempt == 1 && preferredPort is { } preferred ? preferred : FreePort();
            redirectUri = $"http://127.0.0.1:{port}/";
            var listener = new HttpListener();
            listener.Prefixes.Add(redirectUri);
            try
            {
                listener.Start();
                return listener;
            }
            catch (HttpListenerException) when (attempt < ListenAttempts)
            {
                listener.Close();
            }
        }
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static void StopQuietly(HttpListener listener)
    {
        try
        {
            if (listener.IsListening)
                listener.Stop();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>A minimal page in the app's language, or an empty response when there is no message.</summary>
    private void Respond(HttpListenerContext context, HttpStatusCode status, string? message)
    {
        try
        {
            var response = context.Response;
            response.StatusCode = (int)status;
            if (message is not null)
            {
                var culture = LocalizationManager.Instance.Culture;
                var text = WebUtility.HtmlEncode(message);
                var html = $"<!doctype html><html lang=\"{culture.Name}\"><head><meta charset=\"utf-8\">"
                    + $"<title>Markd</title></head><body style=\"font-family:sans-serif;margin:3em;text-align:center\">"
                    + $"<p>{text}</p></body></html>";
                var bytes = Encoding.UTF8.GetBytes(html);
                response.ContentType = "text/html; charset=utf-8";
                response.ContentLength64 = bytes.Length;
                response.OutputStream.Write(bytes);
            }

            response.Close();
        }
        catch (Exception ex)
        {
            // The browser tab may be gone; the sign-in result does not depend on it.
            logger.LogInformation("Answering the browser failed: {Error}", ex.GetType().Name);
        }
    }
}
