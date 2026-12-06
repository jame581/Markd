using System.Globalization;
using Markd.Core.Localization;
using Plugin.LocalNotification.Core.Models;

namespace Markd.Services;

/// <summary>
/// The Open and Snooze buttons of milestone notifications. The plugin builds every notification from the actions
/// registered at start-up and keeps that first registration, so these two actions stay registered and are retitled
/// when the language changes. At start-up the database is not open yet: they take the language Markd last applied.
/// </summary>
public static class NotificationActions
{
    private static bool _following;

    public static NotificationAction Open { get; } =
        new(NotificationService.OpenActionId) { Android = { LaunchAppWhenTapped = true } };

    public static NotificationAction Snooze { get; } = new(NotificationService.SnoozeActionId);

    public static void FollowLanguage(CultureInfo startupCulture)
    {
        Retitle(startupCulture);
        if (_following)
            return;

        _following = true;
        LocalizationManager.Instance.CultureChanged += (_, _) => Retitle(LocalizationManager.Instance.Culture);
    }

    private static void Retitle(CultureInfo culture)
    {
        Open.Title = Strings.ResourceManager.GetString("Notification_Open", culture) ?? "Open";
        Snooze.Title = Strings.ResourceManager.GetString("Notification_Snooze", culture) ?? "Snooze";
    }
}
