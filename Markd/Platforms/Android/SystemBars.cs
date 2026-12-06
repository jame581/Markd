using AndroidX.Core.View;
using AndroidX.Fragment.App;
using Markd.Controls;
using Android.Views;
using AView = Android.Views.View;
using AWindow = Android.Views.Window;
using DialogFragment = AndroidX.Fragment.App.DialogFragment;

namespace Markd.Platforms.Android;

/// <summary>
/// Keeps every window edge to edge, as Android 15+ requires: the system bars are transparent (Resources/values/styles.xml)
/// and the page behind them shows through, so pages decide their own insets with SafeAreaEdges. MAUI already does this
/// for the activity window; modal pages live in dialog windows, which this sets up as they start. The bar icons follow
/// the app theme.
/// </summary>
public static class SystemBars
{
    private static bool _followsTheme;

    public static void Attach(FragmentActivity activity)
    {
        activity.SupportFragmentManager?.RegisterFragmentLifecycleCallbacks(new DialogCallbacks(), true);
        Apply(activity);

        // RequestedThemeChanged is a weak event, so the handler is a static method: a capturing lambda would be
        // collected and silently unsubscribed.
        if (!_followsTheme && Microsoft.Maui.Controls.Application.Current is { } app)
        {
            _followsTheme = true;
            app.RequestedThemeChanged += OnRequestedThemeChanged;
        }
    }

    private static void OnRequestedThemeChanged(object? sender, AppThemeChangedEventArgs e) =>
        Microsoft.Maui.Controls.Application.Current?.Dispatcher.Dispatch(() =>
        {
            if (Platform.CurrentActivity is FragmentActivity activity)
                Apply(activity);
        });

    private static void Apply(FragmentActivity activity)
    {
        if (activity.Window is { } window)
            SetIcons(window);

        if (activity.SupportFragmentManager is { } manager)
            ApplyToDialogs(manager);
    }

    // Recursive like the lifecycle callbacks: a modal can be hosted by a child fragment manager.
    private static void ApplyToDialogs(FragmentManager manager)
    {
        foreach (var fragment in manager.Fragments ?? [])
        {
            if (fragment is DialogFragment { Dialog.Window: { } dialogWindow })
                SetIcons(dialogWindow);
            if (fragment is { IsAdded: true, ChildFragmentManager: { } children })
                ApplyToDialogs(children);
        }
    }

    private static void SetIcons(AWindow window)
    {
        var dark = ThemeColors.IsDark;
        if (WindowCompat.GetInsetsController(window, window.DecorView) is not { } controller)
            return;
        controller.AppearanceLightStatusBars = !dark;
        controller.AppearanceLightNavigationBars = !dark;
    }

    private sealed class DialogCallbacks : FragmentManager.FragmentLifecycleCallbacks
    {
        public override void OnFragmentStarted(FragmentManager? fm, Fragment? f)
        {
            base.OnFragmentStarted(fm, f);
            if (f is not DialogFragment { Dialog.Window: { } window })
                return;

            try
            {
                WindowCompat.SetDecorFitsSystemWindows(window, false);
                // An edge-to-edge window is not resized for the keyboard; it gets the keyboard as an inset instead.
                window.SetSoftInputMode(SoftInput.AdjustResize);
                if (window.DecorView.FindViewById(global::Android.Resource.Id.Content) is { } content)
                    ViewCompat.SetOnApplyWindowInsetsListener(content, new KeyboardInsets());
                SetIcons(window);
            }
            catch (Exception ex)
            {
                // Only the bars around the dialog and its layout with the keyboard open are affected.
                System.Diagnostics.Debug.WriteLine($"Making the dialog window edge to edge failed: {ex}");
            }
        }
    }

    /// <summary>
    /// MAUI keeps modal pages clear of the system bars but not of the keyboard, which it handles only in the activity
    /// window. This shrinks the dialog's content above the keyboard, so a layout with SafeAreaEdges keeps its buttons
    /// in view. The padding is the whole keyboard: MAUI drops the page's own navigation bar inset once the page no
    /// longer reaches the bar, and the keyboard is taken out of the insets passed on.
    /// </summary>
    private sealed class KeyboardInsets : Java.Lang.Object, IOnApplyWindowInsetsListener
    {
        public WindowInsetsCompat? OnApplyWindowInsets(AView? view, WindowInsetsCompat? insets)
        {
            if (view is null || insets is null)
                return insets;

            var keyboard = insets.GetInsets(WindowInsetsCompat.Type.Ime())?.Bottom ?? 0;
            view.SetPadding(0, 0, 0, keyboard);
            return new WindowInsetsCompat.Builder(insets).SetInsets(WindowInsetsCompat.Type.Ime(), AndroidX.Core.Graphics.Insets.None!)?.Build() ?? insets;
        }
    }
}