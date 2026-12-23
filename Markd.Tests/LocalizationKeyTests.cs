using System.Globalization;
using System.Text.RegularExpressions;
using Markd.Core.Localization;
using Xunit;

namespace Markd.Tests;

public partial class LocalizationKeyTests
{
    [GeneratedRegex(@"\{loc:Tr\s+(?:Key=)?([A-Za-z0-9_]+)")]
    private static partial Regex XamlKey();

    [GeneratedRegex(@"Tr\.Bind\(""([A-Za-z0-9_]+)""")]
    private static partial Regex CodeKey();

    [GeneratedRegex(@"Plural\.Format\(\s*""([A-Za-z0-9_]+)""")]
    private static partial Regex PluralFormatKey();

    [GeneratedRegex(@"PluralWord\(\s*""([A-Za-z0-9_]+)""")]
    private static partial Regex PluralWordKey();

    [GeneratedRegex(@"\$""([A-Za-z][A-Za-z0-9_]*)_\{")]
    private static partial Regex InterpolatedPluralKey();

    // $"{titleKey}_{Plural.Select(...)}": the prefix is a variable, so its keys are the literals assigned to it.
    [GeneratedRegex(@"\$""\{([A-Za-z_][A-Za-z0-9_]*)\}_\{Plural\.Select")]
    private static partial Regex VariablePluralPrefix();

    [GeneratedRegex(@"""([A-Za-z][A-Za-z0-9_]*)""")]
    private static partial Regex StringLiteral();

    [GeneratedRegex(@"new ThemeOption\(\s*""[^""]*""\s*,\s*""([A-Za-z0-9_]+)""\s*,\s*""([A-Za-z0-9_]+)""")]
    private static partial Regex ThemeOptionKeys();

    private static string AppDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Markd.slnx")))
            dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("Repo root not found."), "Markd");
    }

    [Fact]
    public void EveryKeyUsedInXamlAndCode_ExistsInStrings()
    {
        var used = Directory.EnumerateFiles(AppDirectory(), "*.xaml", SearchOption.AllDirectories)
            .SelectMany(f => XamlKey().Matches(File.ReadAllText(f)).Select(m => (File: f, Key: m.Groups[1].Value)))
            .Concat(Directory.EnumerateFiles(AppDirectory(), "*.cs", SearchOption.AllDirectories)
                .SelectMany(f => CodeKey().Matches(File.ReadAllText(f)).Select(m => (File: f, Key: m.Groups[1].Value))))
            .ToList();

        Assert.NotEmpty(used);
        var missing = used
            .Where(u => Strings.ResourceManager.GetString(u.Key, CultureInfo.InvariantCulture) is null)
            .Select(u => $"{Path.GetFileName(u.File)}: {u.Key}")
            .ToList();
        Assert.Empty(missing);
    }

    [Fact]
    public void EveryPluralBaseKeyUsedInCode_HasOneFewAndManyVariants()
    {
        var files = Directory.EnumerateFiles(AppDirectory(), "*.cs", SearchOption.AllDirectories).ToList();
        var baseKeys = files
            .SelectMany(f => PluralFormatKey().Matches(File.ReadAllText(f)).Select(m => (File: f, Key: m.Groups[1].Value)))
            .Concat(files.SelectMany(f => PluralWordKey().Matches(File.ReadAllText(f)).Select(m => (File: f, Key: m.Groups[1].Value))))
            .Concat(files.SelectMany(f => InterpolatedPluralKey().Matches(File.ReadAllText(f)).Select(m => (File: f, Key: m.Groups[1].Value))))
            .ToList();

        Assert.NotEmpty(baseKeys);
        var missing = baseKeys
            .SelectMany(u => new[] { "One", "Few", "Many" }
                .Where(suffix => Strings.ResourceManager.GetString($"{u.Key}_{suffix}", CultureInfo.InvariantCulture) is null)
                .Select(suffix => $"{Path.GetFileName(u.File)}: {u.Key}_{suffix}"))
            .Distinct()
            .ToList();
        Assert.Empty(missing);
    }

    [Fact]
    public void EveryPluralPrefixHeldInAVariable_HasOneFewAndManyVariants()
    {
        var bases = new List<(string File, string Key)>();
        foreach (var file in Directory.EnumerateFiles(AppDirectory(), "*.cs", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            foreach (var variable in VariablePluralPrefix().Matches(text).Select(m => m.Groups[1].Value).Distinct())
            {
                // A parameter (OccasionMath.PluralWord) has no assignment here: its callers pass literals, which the
                // PluralWord scan checks.
                var assignments = Regex.Matches(text, $@"\b{variable}\s*=\s*([^;]+);");
                bases.AddRange(assignments
                    .SelectMany(a => StringLiteral().Matches(a.Groups[1].Value))
                    .Select(m => (Path.GetFileName(file), m.Groups[1].Value)));
            }
        }

        // The scan has to find the known families, or it would pass by finding nothing.
        Assert.Contains(bases, b => b.Key == "Notification_TitleSince");
        Assert.Contains(bases, b => b.Key == "Milestone_Sentence_Until");
        Assert.Contains(bases, b => b.Key == "Share_DaysUntil");

        // English is the neutral resource; no fallback, so a key missing in one language is reported.
        CultureInfo[] cultures = [CultureInfo.InvariantCulture, new("cs"), new("de"), new("fr"), new("zh-Hans")];
        var missing = bases
            .SelectMany(b => new[] { "One", "Few", "Many" }.SelectMany(suffix => cultures
                .Where(c => Strings.ResourceManager.GetResourceSet(c, true, false)?.GetString($"{b.Key}_{suffix}") is null)
                .Select(c => $"{b.File}: {b.Key}_{suffix} ({(c.Name.Length == 0 ? "en" : c.Name)})")))
            .Distinct()
            .ToList();
        Assert.Empty(missing);
    }

    [Fact]
    public void EveryThemeOptionKey_ExistsInStrings()
    {
        var used = Directory.EnumerateFiles(AppDirectory(), "*.cs", SearchOption.AllDirectories)
            .SelectMany(f => ThemeOptionKeys().Matches(File.ReadAllText(f))
                .SelectMany(m => new[] { (File: f, Key: m.Groups[1].Value), (File: f, Key: m.Groups[2].Value) }))
            .ToList();

        Assert.NotEmpty(used);
        var missing = used
            .Where(u => Strings.ResourceManager.GetString(u.Key, CultureInfo.InvariantCulture) is null)
            .Select(u => $"{Path.GetFileName(u.File)}: {u.Key}")
            .ToList();
        Assert.Empty(missing);
    }
}
