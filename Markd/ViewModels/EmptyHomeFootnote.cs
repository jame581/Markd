using Markd.Core.Localization;

namespace Markd.ViewModels;

/// <summary>
/// The line under the empty Home screen. It mentions sync only where this build and device can sync (iOS and Mac
/// Catalyst have no provider, nor does a build without client ids).
/// </summary>
public static class EmptyHomeFootnote
{
    public static string For(bool desktop, bool syncAvailable) => (desktop, syncAvailable) switch
    {
        (true, true) => Strings.Home_EmptyFootnoteDesktop,
        (true, false) => Strings.Home_EmptyFootnoteDesktopNoSync,
        (false, true) => Strings.Home_EmptyFootnote,
        (false, false) => Strings.Home_EmptyFootnoteNoSync,
    };
}
