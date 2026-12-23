using System.Globalization;

namespace Markd.Core.Localization;

/// <summary>The stored language setting and how it maps to a culture.</summary>
public static class LanguageSetting
{
    public const string System = "system";
    public const string English = "en";
    public const string Czech = "cs";
    public const string German = "de";
    public const string French = "fr";
    public const string SimplifiedChinese = "zh-Hans";

    public static bool IsValid(string? value) => value is System or English or Czech or German or French or SimplifiedChinese;

    /// <summary>
    /// "system" follows the device (English unless the device uses one of the app's other languages).
    /// Traditional Chinese devices get English: their readers use a different script.
    /// The device's own regional culture is kept when its language matches and it isn't neutral, so an en-US phone
    /// keeps US formats; otherwise the language's default regional culture (en-GB / cs-CZ / de-DE / fr-FR / zh-CN).
    /// </summary>
    public static CultureInfo Resolve(string? setting, CultureInfo deviceCulture)
    {
        var deviceLanguage = LanguageOf(deviceCulture);
        var language = setting switch
        {
            English => English,
            Czech => Czech,
            German => German,
            French => French,
            SimplifiedChinese => SimplifiedChinese,
            _ => deviceLanguage ?? English
        };

        if (deviceLanguage == language && !deviceCulture.IsNeutralCulture)
            return deviceCulture;

        return CultureInfo.GetCultureInfo(language switch
        {
            Czech => "cs-CZ",
            German => "de-DE",
            French => "fr-FR",
            SimplifiedChinese => "zh-CN",
            _ => "en-GB"
        });
    }

    /// <summary>The app language a culture belongs to, or null when the app is not translated into it.</summary>
    public static string? LanguageOf(CultureInfo culture) => culture.TwoLetterISOLanguageName switch
    {
        English => English,
        Czech => Czech,
        German => German,
        French => French,
        "zh" when IsSimplifiedChinese(culture) => SimplifiedChinese,
        _ => null
    };

    // zh-CN, zh-SG and zh-Hans-* have zh-Hans as an ancestor, which is also what finds the zh-Hans texts.
    private static bool IsSimplifiedChinese(CultureInfo culture)
    {
        for (var c = culture; c.Name.Length > 0; c = c.Parent)
        {
            if (c.Name == SimplifiedChinese)
                return true;
        }

        return false;
    }
}
