using Markd.Core.Sync;
using Xunit;

namespace Markd.Core.Tests;

/// <summary>
/// A secure store that refuses to write must not turn a finished unlink into a failure, nor a finished replace into
/// "the replace failed": the cloud and the sync state already changed.
/// </summary>
public class SyncPassphraseStoreFailureTests
{
    private static async Task<(SyncDevice Device, InMemoryCloudProvider Cloud)> LinkedAsync()
    {
        var device = new SyncDevice();
        var cloud = new InMemoryCloudProvider { AccountName = "A" };
        await device.AddOccasionAsync("One");
        Assert.Equal(SyncOutcome.Synced, (await device.Sync.SyncAsync(cloud)).Outcome);
        return (device, cloud);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disconnect_PassphraseClearFails_IsStillDisconnected(bool deleteRemote)
    {
        var (a, cloud) = await LinkedAsync();
        using var _ = a;
        a.Secrets.FailOnSet = true;

        var result = await a.Sync.DisconnectAsync(cloud, deleteRemote);

        Assert.Equal(SyncOutcome.Disconnected, result.Outcome);
        Assert.Equal(SyncResult.PassphraseNotClearedDetail, result.Detail);
        Assert.False((await a.State.LoadAsync()).IsConnected);
    }

    [Fact]
    public async Task ForgetLink_PassphraseClearFails_IsStillDisconnected()
    {
        var (a, _) = await LinkedAsync();
        using var __ = a;
        a.Secrets.FailOnSet = true;

        var result = await a.Sync.ForgetLinkAsync();

        Assert.Equal(SyncOutcome.Disconnected, result.Outcome);
        Assert.Equal(SyncResult.PassphraseNotClearedDetail, result.Detail);
        Assert.False(await a.State.HasSyncStateAsync());
    }

    [Fact]
    public async Task ReplaceRemote_PassphraseNotStored_KeepsTheNewLinkAndSaysSo()
    {
        var (a, cloud) = await LinkedAsync();
        using var _ = a;
        var before = await a.State.LoadAsync();
        a.Secrets.FailOnSet = true;

        var result = await a.Sync.ReplaceRemoteAsync(cloud, "new passphrase");

        Assert.Equal(SyncOutcome.Failed, result.Outcome);
        Assert.Equal(SyncResult.PassphraseNotStoredDetail, result.Detail);
        var after = await a.State.LoadAsync();
        Assert.True(after.IsConnected);
        Assert.NotEqual(before.Epoch, after.Epoch);   // linked to the new lineage
        Assert.Equal("pass", a.Secrets.Passphrase);   // the store kept the old one

        // The next sync must ask for the passphrase rather than upload under the old one.
        a.Secrets.FailOnSet = false;
        var uploads = cloud.Uploads;
        Assert.Equal(SyncOutcome.WrongPassphrase, (await a.Sync.SyncAsync(cloud)).Outcome);
        Assert.Equal(uploads, cloud.Uploads);
    }
}
