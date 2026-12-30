using System.Text.Json;
using Markd.Core.Sync;
using Microsoft.Extensions.Logging;

namespace Markd.Services.Sync.Cloud;

/// <summary>
/// Android: a browser tab whose redirect comes back through the app's own address (<c>scheme://host/path</c>). The
/// platform hands every such address to <see cref="HandleAsync"/>. Any app can send one, so only the answer that carries
/// this sign-in's state counts. The running sign-in is also stored, because Android may close Markd while the
/// browser is in front: the redirect then starts Markd again and <see cref="HandleAsync"/> returns the sign-in to finish.
/// </summary>
public sealed class AppRedirectBrowser(
    string redirectUri, Func<string, Task> openBrowser, ISecretText pendingStore, TimeProvider time, ILogger logger)
    : ICodeFlowBrowser
{
    /// <summary>How long a stored sign-in can still be finished after Markd was closed.</summary>
    private static readonly TimeSpan ResumeWindow = TimeSpan.FromMinutes(15);

    private readonly object _lock = new();
    private Running? _running;

    public async Task<CloudAccount?> RunAsync(
        Func<string, CodeFlowRequest> create,
        Func<CodeFlowRequest, string, CancellationToken, Task<CloudAccount>> complete,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return null;

        var running = new Running(create(redirectUri), new(TaskCreationOptions.RunContinuationsAsynchronously));
        lock (_lock)
            _running = running;
        try
        {
            await StoreAsync(running.Request);
            await openBrowser(running.Request.Url);
            var answer = await running.Answer.Task.WaitAsync(ct);

            if (answer.GetValueOrDefault("error") is { } error)
            {
                if (error == "access_denied")
                    return null;
                throw new SyncAuthException("The provider refused the sign-in.");
            }

            if (answer.GetValueOrDefault("code") is not { Length: > 0 } code)
                throw new SyncAuthException("The provider returned no authorization code.");
            return await complete(running.Request, code, ct);
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            var last = false;
            lock (_lock)
            {
                if (_running == running)
                {
                    _running = null;
                    last = true;
                }
            }

            if (last)
                await ClearStoredAsync();
        }
    }

    /// <summary>
    /// Takes an address that opened the app. Completes the running sign-in it answers, or returns the stored one it
    /// answers when Markd was closed meanwhile (once). Anything else is ignored. Never throws.
    /// </summary>
    public async Task<(CodeFlowRequest Request, string Code)?> HandleAsync(string? address)
    {
        if (address is null || !address.StartsWith(redirectUri + "?", StringComparison.Ordinal))
            return null;
        var answer = ParseQuery(address[(redirectUri.Length + 1)..]);
        var state = answer.GetValueOrDefault("state");

        lock (_lock)
        {
            if (_running is { } running)
            {
                if (running.Request.Matches(state))
                    running.Answer.TrySetResult(answer);
                else
                    logger.LogInformation("Ignored a redirect from another sign-in attempt");
                return null;
            }
        }

        if (await ReadStoredAsync() is not { } stored || !stored.Request.Matches(state))
        {
            logger.LogInformation("Ignored a redirect without a sign-in");
            return null;
        }

        await ClearStoredAsync();
        var age = time.GetUtcNow() - stored.StartedUtc;
        if (age < TimeSpan.Zero || age > ResumeWindow || answer.GetValueOrDefault("code") is not { Length: > 0 } code)
            return null;
        return (stored.Request, code);
    }

    private async Task StoreAsync(CodeFlowRequest request)
    {
        try
        {
            // The address is not needed again, and it is the longest part.
            await pendingStore.WriteAsync(JsonSerializer.Serialize(new Stored(request with { Url = "" }, time.GetUtcNow())));
        }
        catch (Exception ex)
        {
            // The sign-in still works as long as Markd stays open.
            logger.LogWarning("Storing the running sign-in failed: {Error}", ex.GetType().Name);
        }
    }

    private async Task<Stored?> ReadStoredAsync()
    {
        try
        {
            return await pendingStore.ReadAsync() is { } json
                && JsonSerializer.Deserialize<Stored>(json) is { Request: { State.Length: > 0, Verifier.Length: > 0 } } stored ? stored : null;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Reading the stored sign-in failed: {Error}", ex.GetType().Name);
            return null;
        }
    }

    private async Task ClearStoredAsync()
    {
        try
        {
            await pendingStore.ClearAsync();
        }
        catch (Exception ex)
        {
            logger.LogWarning("Clearing the stored sign-in failed: {Error}", ex.GetType().Name);
        }
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var values = new Dictionary<string, string>();
        foreach (var part in query.Split('#')[0].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            values.TryAdd(Uri.UnescapeDataString(pair[0]), pair.Length == 2 ? Uri.UnescapeDataString(pair[1].Replace('+', ' ')) : "");
        }

        return values;
    }

    private sealed record Running(CodeFlowRequest Request, TaskCompletionSource<Dictionary<string, string>> Answer);

    private sealed record Stored(CodeFlowRequest Request, DateTimeOffset StartedUtc);
}
