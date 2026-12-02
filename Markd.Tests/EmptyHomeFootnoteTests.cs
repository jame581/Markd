using Markd.Core.Localization;
using Markd.ViewModels;
using Xunit;

namespace Markd.Tests;

public class EmptyHomeFootnoteTests
{
    [Theory]
    [InlineData(false, true, "Home_EmptyFootnote")]
    [InlineData(false, false, "Home_EmptyFootnoteNoSync")]
    [InlineData(true, true, "Home_EmptyFootnoteDesktop")]
    [InlineData(true, false, "Home_EmptyFootnoteDesktopNoSync")]
    public void Mentions_sync_only_where_this_build_can_sync(bool desktop, bool syncAvailable, string key)
    {
        Assert.Equal(LocalizationManager.Instance[key], EmptyHomeFootnote.For(desktop, syncAvailable));
    }
}
