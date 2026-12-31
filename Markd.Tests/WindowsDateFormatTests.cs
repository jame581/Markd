using Markd.Core.Localization;
using Markd.Services;
using Xunit;

namespace Markd.Tests;

[Collection(nameof(GlobalCultureCollection))]
public class WindowsDateFormatTests
{
    [Theory]
    [InlineData("en", "{day.integer} {month.abbreviated} {year.full}")]
    [InlineData("cs", "{day.integer}. {month.integer}. {year.full}")]
    [InlineData("de", "{day.integer}. {month.abbreviated} {year.full}")]
    [InlineData("fr", "{day.integer} {month.abbreviated} {year.full}")]
    [InlineData("zh-Hans", "{year.full}年{month.integer}月{day.integer}日")]
    public void FromNet_KeepsTheTextBetweenTheParts_InEveryLanguage(string language, string expected)
    {
        using var _ = new CultureScope(language);

        Assert.Equal(expected, WindowsDateFormat.FromNet(Strings.Format_PickerDate));
    }
}
