using System.Xml.Linq;
using Xunit;

namespace Markd.Tests;

public class AndroidManifestTests
{
    private static readonly XNamespace Android = "http://schemas.android.com/apk/res/android";

    // Debug builds get INTERNET added automatically, so a missing entry only shows up in release builds, where every
    // sign-in and sync request fails.
    [Theory]
    [InlineData("android.permission.INTERNET")]
    [InlineData("android.permission.ACCESS_NETWORK_STATE")]
    public void Manifest_declares_the_permissions_cloud_sync_needs(string permission)
    {
        var manifest = XDocument.Load(Path.Combine(AppDirectory(), "Platforms", "Android", "AndroidManifest.xml"));

        var declared = manifest.Root!.Elements("uses-permission").Select(e => (string?)e.Attribute(Android + "name"));

        Assert.Contains(permission, declared);
    }

    private static string AppDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Markd.slnx")))
            dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("Repo root not found."), "Markd");
    }
}
