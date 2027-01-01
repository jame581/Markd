using System.Security.Cryptography;
using System.Text;

namespace Markd.Services.Sync.Cloud;

/// <summary>
/// One authorization code sign-in: the page to open, and the secrets that prove the answer belongs to it. The login
/// hint is the account the user is expected to choose, null for a new connection.
/// </summary>
public sealed record CodeFlowRequest(string Url, string RedirectUri, string State, string Verifier, string? LoginHint)
{
    /// <param name="buildUrl">Builds the provider's consent page from the PKCE challenge and the state.</param>
    public static CodeFlowRequest Create(string redirectUri, string? loginHint, Func<string, string, string> buildUrl)
    {
        var (verifier, challenge) = GoogleOAuthClient.CreatePkce();
        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        return new CodeFlowRequest(buildUrl(challenge, state), redirectUri, state, verifier, loginHint);
    }

    public bool Matches(string? returnedState) =>
        returnedState is not null
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(returnedState), Encoding.UTF8.GetBytes(State));
}

/// <summary>Opens a sign-in page in the system browser and waits for the redirect back to Markd.</summary>
public interface ICodeFlowBrowser
{
    /// <summary>
    /// Null when the user declined, cancelled or ct fired. Throws SyncAuthException when the provider refused, and
    /// lets the exceptions of complete through.
    /// </summary>
    /// <param name="create">Builds the request for the redirect address this browser listens on.</param>
    /// <param name="complete">Exchanges the code and stores the account.</param>
    Task<CloudAccount?> RunAsync(
        Func<string, CodeFlowRequest> create,
        Func<CodeFlowRequest, string, CancellationToken, Task<CloudAccount>> complete,
        CancellationToken ct);
}
