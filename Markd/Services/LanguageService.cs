using System.Globalization;
using Markd.Core.Localization;

namespace Markd.Services;

/// <summary>Applies the stored language and remembers it for start-up code that runs before the database opens.</summary>
public static class LanguageService
{
    private const string SavedKey = "markd.language";

    // Captured before Markd first changes the culture, which replaces CurrentUICulture for the whole process.
    private static readonly CultureInfo StartupCulture = CultureInfo.CurrentUICulture;

    /// <summary>
    /// The device's language now. Android can switch it while Markd runs (the activity is recreated and the setting
    /// applied again) and keeps the Java default locale current; elsewhere a switch needs a new session anyway.
    /// </summary>
    public static CultureInfo DeviceCulture
    {
        get
        {
#if ANDROID
            try
            {
                // Language, Chinese script and region only: a tag can carry extensions (first day of week) .NET does not take.
                var locale = Java.Util.Locale.Default;
                var language = locale.Language;
                // Chinese also needs the script: "简体中文 (香港)" is zh-Hans-HK, while zh-HK alone means Traditional.
                if (language == "zh" && !string.IsNullOrEmpty(locale.Script))
                    language = $"{language}-{locale.Script}";
                var name = string.IsNullOrEmpty(locale.Country) ? language : $"{language}-{locale.Country}";
                if (!string.IsNullOrEmpty(name))
                    return CultureInfo.GetCultureInfo(name);
            }
            catch (CultureNotFoundException)
            {
            }
#endif
            return StartupCulture;
        }
    }

    /// <summary>The language setting last applied ("system" before the first), for the notification buttons at start-up.</summary>
    public static string SavedSetting
    {
        get
        {
#if ANDROID || IOS
            try
            {
                var saved = Preferences.Default.Get(SavedKey, LanguageSetting.System);
                return LanguageSetting.IsValid(saved) ? saved : LanguageSetting.System;
            }
            catch (Exception)
            {
                return LanguageSetting.System;
            }
#else
            return LanguageSetting.System;
#endif
        }
    }

    /// <summary>Returns true when the culture actually changed.</summary>
    public static bool Apply(string? setting)
    {
        var culture = LanguageSetting.Resolve(setting, DeviceCulture);
        var changed = !Equals(LocalizationManager.Instance.Culture, culture);

        // Always call SetCulture: on an English-UI Windows with Czech regional format the UI culture already matches
        // but CurrentCulture does not, and dates would come out Czech. SetCulture itself no-ops when all match.
        LocalizationManager.Instance.SetCulture(culture);
        Remember(setting);
        return changed;
    }

    // Only phones show the plugin's notification buttons; Windows builds its own toasts in the current language.
    private static void Remember(string? setting)
    {
#if ANDROID || IOS
        try
        {
            Preferences.Default.Set(SavedKey, LanguageSetting.IsValid(setting) ? setting! : LanguageSetting.System);
        }
        catch (Exception ex)
        {
            // Only the notification buttons of the next start are affected: they fall back to the device language.
            System.Diagnostics.Debug.WriteLine($"Remembering the language failed: {ex}");
        }
#endif
    }
}
