using Android.App;
using Android.Content;
using Android.OS;
using Markd.Services.Sync;
using Markd.Services.Sync.Cloud;

namespace Markd.Platforms.Android;

/// <summary>
/// Receives the Dropbox sign-in redirect (<c>db-{app key}://2/token</c>) from the browser tab, brings Markd back to the
/// front (closing the tab) and hands the address on. Dropbox accepts this address without registering it. Any app can
/// open it, so the sign-in service checks that the answer is the one it waits for.
/// </summary>
[Activity(Exported = true, NoHistory = true, ExcludeFromRecents = true, Theme = "@android:style/Theme.NoDisplay")]
[IntentFilter(
    [Intent.ActionView],
    Categories = [Intent.CategoryBrowsable, Intent.CategoryDefault],
    DataScheme = Scheme,
    DataHost = "2",
    DataPath = "/token")]
public class DropboxRedirectActivity : Activity
{
    private const string Scheme = "db-" + CloudConfig.DropboxAppKey;

    public const string RedirectUri = Scheme + "://2/token";

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);

        var main = new Intent(this, typeof(MainActivity));
        main.AddFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop | ActivityFlags.SingleTop);
        StartActivity(main);
        Finish();

        if (IPlatformApplication.Current?.Services is { } services)
            _ = HandleAsync(services, Intent?.DataString);
    }

    /// <summary>
    /// After a sign-in finished here, a linked device syncs at once: its start-up sync may already have ended with
    /// "Sign in again", which holds back the automatic ones. A device that is not linked ignores it. Never throws.
    /// </summary>
    private static async Task HandleAsync(IServiceProvider services, string? address)
    {
        if (services.GetService<ICloudProviderCatalog>()?.AuthFor(DropboxProvider.ProviderId) is DropboxAuthService auth
            && await auth.HandleRedirectAsync(address)
            && services.GetService<SyncCoordinator>() is { } coordinator)
            await coordinator.SyncNowAsync(SyncTrigger.Start);
    }
}
