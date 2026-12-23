using Android.App;
using Android.Content;
using Android.Content.Res;
using Android.Text.Format;
using Android.Views;
using Markd.Core.Localization;
using Markd.Services;
using Microsoft.Maui.Handlers;
using Microsoft.Maui.Platform;

namespace Markd.Platforms.Android;

/// <summary>
/// The system's date and time dialogs take their language, first day of the week and clock from the context that opens
/// them. These handlers open them with a context in Markd's language, which can differ from the device's.
/// </summary>
public class LocalizedDatePickerHandler : DatePickerHandler
{
    private DatePickerDialog? _current;

    protected override DatePickerDialog CreateDatePickerDialog(int year, int month, int day)
    {
        var context = PickerContext.Create(Context);
        var dialog = new DatePickerDialog(context, (_, e) =>
        {
            if (VirtualView is { } view)
                view.Date = e.Date;
        }, year, month, day);

        // The header ("Wed, 23 Dec") starts in the device's language whatever the context says, and follows the
        // context only when told that the configuration changed.
        dialog.DatePicker.DispatchConfigurationChanged(context.Resources!.Configuration);

        // On rotation MAUI closes the dialog and opens a new one. The old one's dismissal arrives after that and must
        // not close the new one.
        _current = dialog;
        dialog.DismissEvent += (_, _) =>
        {
            if (_current == dialog && VirtualView is { } view)
                view.IsOpen = false;
        };
        return dialog;
    }
}

/// <inheritdoc cref="LocalizedDatePickerHandler"/>
public class LocalizedTimePickerHandler : TimePickerHandler
{
    private TimePickerDialog? _current;

    protected override TimePickerDialog CreateTimePickerDialog(int hour, int minute)
    {
        var context = PickerContext.Create(Context);
        var dialog = new TimePickerDialog(context, (_, e) =>
        {
            if (VirtualView is not { } view)
                return;
            view.Time = new TimeSpan(e.HourOfDay, e.Minute, 0);
            view.IsFocused = false;
        }, hour, minute, DateFormat.Is24HourFormat(context)); // the device's own 12/24 hour choice, else the language's

        _current = dialog;
        dialog.DismissEvent += (_, _) =>
        {
            if (_current == dialog && VirtualView is { } view)
                view.IsOpen = false;
        };
        return dialog;
    }
}

/// <summary>MAUI gives the list dialog the system's Cancel text, in the device's language. This puts Markd's own there.</summary>
public class LocalizedPickerHandler : PickerHandler
{
    protected override void ConnectHandler(MauiPicker platformView)
    {
        base.ConnectHandler(platformView);
        // After the base class has added its own handler, which opens the dialog: the button exists only then.
        platformView.Click += OnOpened;
    }

    protected override void DisconnectHandler(MauiPicker platformView)
    {
        platformView.Click -= OnOpened;
        base.DisconnectHandler(platformView);
    }

    private void OnOpened(object? sender, EventArgs e)
    {
        if (_dialog?.GetButton((int)DialogButtonType.Negative) is { } cancel)
            cancel.Text = Strings.Common_Cancel;
    }
}

internal static class PickerContext
{
    public static Context Create(Context context)
    {
        var culture = LocalizationManager.Instance.Culture;

        // Same language as the device: keep its locale, which can carry the user's own first day of the week.
        if (culture.Equals(LanguageService.DeviceCulture))
            return context;

        // The activity's whole configuration, so dark mode and font size stay as they are.
        var configuration = new Configuration(context.Resources!.Configuration);
        configuration.SetLocale(Java.Util.Locale.ForLanguageTag(culture.Name));

        // A wrapper around the activity, not CreateConfigurationContext: the dialog needs the activity's window and theme.
        // The theme is the one MAUI gives the activity. Copying the activity's Theme object instead loses system colours,
        // and the time dialog crashes.
        var wrapper = new ContextThemeWrapper(context, Resource.Style.Maui_MainTheme_NoActionBar);
        wrapper.ApplyOverrideConfiguration(configuration);
        return wrapper;
    }
}
