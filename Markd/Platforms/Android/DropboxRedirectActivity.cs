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

        var catalog = IPlatformApplication.Current?.Services.GetService<ICloudProviderCatalog>();
        if (catalog?.AuthFor(DropboxProvider.ProviderId) is DropboxAuthService auth)
            _ = auth.HandleRedirectAsync(Intent?.DataString); // never throws
    }
}
