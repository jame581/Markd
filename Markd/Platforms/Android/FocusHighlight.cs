using AndroidX.RecyclerView.Widget;
using AndroidX.ViewPager2.Widget;
using AActivity = Android.App.Activity;

namespace Markd.Platforms.Android;

/// <summary>
/// Stops Android from tinting the whole app grey after typing on a hardware keyboard. Closing a modal page then moves
/// the focus to the list inside Shell's ViewPager2, which fills the screen, and Android draws its default focus
/// highlight over it until the app restarts. Other views keep their highlight, which keyboard users need.
/// </summary>
public static class FocusHighlight
{
    public static void Attach(AActivity activity)
    {
        if (activity.Window?.DecorView.ViewTreeObserver is not { } observer)
            return;

        // Raised before the view that gains the focus creates its highlight.
        observer.GlobalFocusChange += (_, e) =>
        {
            if (e.NewFocus is RecyclerView { Parent: ViewPager2 } pager)
                pager.DefaultFocusHighlightEnabled = false;
        };
    }
}
