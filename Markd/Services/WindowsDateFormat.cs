namespace Markd.Services;

/// <summary>Turns a .NET date format into the template the Windows date field takes.</summary>
public static class WindowsDateFormat
{
    /// <summary>
    /// Covers the parts used in Format_PickerDate: d, M, MMM and yyyy, with any text between them. MAUI's own conversion
    /// loses that text: "yyyy年M月d日" keeps only the day.
    /// </summary>
    public static string FromNet(string format) =>
        System.Text.RegularExpressions.Regex.Replace(format, "yyyy|MMM|M|d", part => part.Value switch
        {
            "yyyy" => "{year.full}",
            "MMM" => "{month.abbreviated}",
            "M" => "{month.integer}",
            _ => "{day.integer}"
        });
}
