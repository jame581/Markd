using Android.Views;
using AndroidX.Fragment.App;

namespace Markd.Platforms.Android;

/// <summary>
/// MAUI shows a modal page in its own dialog window, which pans for the keyboard: only the focused field is kept in
/// view, so the buttons under it end up behind the keyboard. Switched to resize, the window reports the keyboard as
/// an inset and a layout with <c>SafeAreaEdges="All"</c> shrinks above it.
/// </summary>
public static class KeyboardAwareDialog
{
    public static void Attach(Page page) => page.Loaded += (_, _) => Apply(page);

    private static void Apply(Page page)
    {
        try
        {
            if (page.Handler?.PlatformView is not global::Android.Views.View view
                || Platform.CurrentActivity is not FragmentActivity activity)
                return;

            foreach (var fragment in activity.SupportFragmentManager.Fragments)
            {
                if (fragment is DialogFragment { Dialog.Window: { } window } && window.DecorView.Equals(view.RootView))
                {
                    window.SetSoftInputMode(SoftInput.AdjustResize);
                    return;
                }
            }
        }
        catch (Exception ex)
        {
            // Only the layout with the keyboard open is affected: the prompt still works, as before.
            System.Diagnostics.Debug.WriteLine($"Making the dialog resize for the keyboard failed: {ex}");
        }
    }
}
