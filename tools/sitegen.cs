// Markd website generator: site/template.html + site/strings/<lang>.json -> docs/index.html, docs/<lang>/index.html.
// Usage (from anywhere in the repo):
//   dotnet run tools/sitegen.cs                 generate the language pages into docs/
//   dotnet run tools/sitegen.cs -- --check      fail if docs/ differs from what would be generated
//   dotnet run tools/sitegen.cs -- --self-test  run the generator's own tests

using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

return Cli.Run(args);

/// <summary>site/site.json, plus each language's native name (from its strings file) for the language switcher.</summary>
record SiteConfig(string BaseUrl, string DefaultLanguage, string[] Languages, IReadOnlyDictionary<string, string>? Names = null)
{
    public string NameOf(string lang) => Names != null && Names.TryGetValue(lang, out var name) ? name : lang;

    /// <summary>The page's folder relative to docs/: "" for the default language, "cs/" for Czech.</summary>
    public string FolderOf(string lang) => lang == DefaultLanguage ? "" : lang + "/";
}

/// <summary>One error: the file (or language) it is about, the key path, and what is wrong.</summary>
record SiteError(string File, string Key, string Message)
{
    public override string ToString() => $"{File}: {Key}: {Message}";
}

static class SiteGen
{
    static readonly Regex EachBlock = new(@"\{\{#each ([\w.]+)\}\}(.*?)\{\{/each\}\}", RegexOptions.Singleline);
    static readonly Regex Placeholder = new(@"\{\{([^{}]+)\}\}");

    public static string Render(string template, JsonElement strings, string lang, SiteConfig config, List<SiteError> errors)
    {
        var withBlocks = EachBlock.Replace(template, block =>
        {
            var path = block.Groups[1].Value;
            if (!TryResolve(strings, path, out var list) || list.ValueKind != JsonValueKind.Array)
            {
                errors.Add(new(lang, path, "#each needs an array"));
                return "";
            }

            var sb = new StringBuilder();
            foreach (var item in list.EnumerateArray())
                sb.Append(Fill(block.Groups[2].Value, strings, item, lang, config, errors));
            return sb.ToString();
        });
        var html = Fill(withBlocks, strings, null, lang, config, errors);
        // A "{{" left after rendering is a placeholder or block the template never closed. CSS has "}}" but never "{{".
        var stray = html.IndexOf("{{", StringComparison.Ordinal);
        if (stray >= 0)
            errors.Add(new(lang, html.Substring(stray, Math.Min(30, html.Length - stray)), "unclosed {{ in the template"));
        return html;
    }

    static string Fill(string text, JsonElement strings, JsonElement? item, string lang, SiteConfig config, List<SiteError> errors)
        => Placeholder.Replace(text, m =>
        {
            var key = m.Groups[1].Value.Trim();
            if (BuiltIn(key, strings, lang, config) is { } builtIn)
                return builtIn;

            JsonElement value = default;
            var found = key.StartsWith("item.", StringComparison.Ordinal)
                ? item is { } current && TryResolve(current, key["item.".Length..], out value)
                : TryResolve(strings, key, out value);
            if (!found)
            {
                errors.Add(new(lang, key, item is null && key.StartsWith("item.", StringComparison.Ordinal)
                    ? "item. used outside #each"
                    : "no such string"));
                return "";
            }

            if (value.ValueKind != JsonValueKind.String)
            {
                errors.Add(new(lang, key, "is not a string"));
                return "";
            }

            return Html(value.GetString());
        });

    static string? BuiltIn(string key, JsonElement strings, string lang, SiteConfig config)
    {
        var root = lang == config.DefaultLanguage ? "" : "../";
        return key switch
        {
            "lang" => Html(lang),
            "root" => root,
            "baseUrl" => Html(config.BaseUrl),
            "pageUrl" => Html(PageUrl(lang, config)),
            "alternates" => Alternates(config),
            "languageSwitcher" => Switcher(strings, lang, root, config),
            _ => null,
        };
    }

    /// <summary>Escapes only what HTML needs, so accented text stays readable in the committed pages.</summary>
    static string Html(string? s) => (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    static string PageUrl(string lang, SiteConfig config) => config.BaseUrl + config.FolderOf(lang);

    static string Alternates(SiteConfig config)
    {
        var lines = config.Languages
            .Select(l => $"<link rel=\"alternate\" hreflang=\"{l}\" href=\"{Html(PageUrl(l, config))}\">")
            .Append($"<link rel=\"alternate\" hreflang=\"x-default\" href=\"{Html(PageUrl(config.DefaultLanguage, config))}\">");
        return string.Join("\n", lines);
    }

    static string Switcher(JsonElement strings, string lang, string root, SiteConfig config)
    {
        var label = TryResolve(strings, "languageSwitcherLabel", out var l) && l.ValueKind == JsonValueKind.String
            ? l.GetString()!
            : "Language";
        var sb = new StringBuilder($"<nav class=\"lang-switcher\" aria-label=\"{Html(label)}\">");
        foreach (var code in config.Languages)
        {
            var href = root + config.FolderOf(code);
            var current = code == lang ? " aria-current=\"page\"" : "";
            sb.Append($"<a href=\"{(href.Length == 0 ? "./" : href)}\" hreflang=\"{code}\" lang=\"{code}\"{current}>")
              .Append(Html(config.NameOf(code)))
              .Append("</a>");
        }
        return sb.Append("</nav>").ToString();
    }

    static bool TryResolve(JsonElement element, string path, out JsonElement value)
    {
        value = element;
        foreach (var part in path.Split('.'))
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(part, out value))
                return false;
        }
        return true;
    }

    /// <summary>Checks every language file against the default one, and every string for banned characters.</summary>
    public static List<SiteError> ValidateStrings(IReadOnlyDictionary<string, JsonElement> byLanguage, SiteConfig config)
    {
        var errors = new List<SiteError>();
        if (!byLanguage.TryGetValue(config.DefaultLanguage, out var reference))
        {
            errors.Add(new(config.DefaultLanguage, "", "the default language has no strings file"));
            return errors;
        }

        foreach (var (lang, strings) in byLanguage)
        {
            foreach (var required in new[] { "lang", "languageName" })
            {
                if (!strings.TryGetProperty(required, out var v) || v.ValueKind != JsonValueKind.String)
                    errors.Add(new(lang, required, "missing"));
            }
            if (strings.TryGetProperty("lang", out var code) && code.ValueKind == JsonValueKind.String && code.GetString() != lang)
                errors.Add(new(lang, "lang", $"is \"{code.GetString()}\" in the {lang} file"));

            if (lang != config.DefaultLanguage)
                CompareShape(reference, strings, "", lang, errors);
            CheckText(strings, "", lang, errors);
        }
        return errors;
    }

    static void CompareShape(JsonElement expected, JsonElement actual, string path, string lang, List<SiteError> errors)
    {
        if (expected.ValueKind != actual.ValueKind)
        {
            errors.Add(new(lang, path, $"is {actual.ValueKind}, the default language has {expected.ValueKind}"));
            return;
        }

        if (expected.ValueKind == JsonValueKind.Object)
        {
            var expectedKeys = expected.EnumerateObject().Select(p => p.Name).ToHashSet();
            var actualKeys = actual.EnumerateObject().Select(p => p.Name).ToHashSet();
            foreach (var missing in expectedKeys.Except(actualKeys))
                errors.Add(new(lang, Join(path, missing), "missing"));
            foreach (var extra in actualKeys.Except(expectedKeys))
                errors.Add(new(lang, Join(path, extra), "not in the default language"));
            foreach (var key in expectedKeys.Intersect(actualKeys))
                CompareShape(expected.GetProperty(key), actual.GetProperty(key), Join(path, key), lang, errors);
        }
        else if (expected.ValueKind == JsonValueKind.Array)
        {
            var e = expected.EnumerateArray().ToList();
            var a = actual.EnumerateArray().ToList();
            if (e.Count != a.Count)
            {
                errors.Add(new(lang, path, $"has {a.Count} items, the default language has {e.Count}"));
                return;
            }
            for (var i = 0; i < e.Count; i++)
                CompareShape(e[i], a[i], $"{path}[{i}]", lang, errors);
        }
    }

    static void CheckText(JsonElement element, string path, string lang, List<SiteError> errors)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in element.EnumerateObject())
                    CheckText(p.Value, Join(path, p.Name), lang, errors);
                break;
            case JsonValueKind.Array:
                var i = 0;
                foreach (var a in element.EnumerateArray())
                    CheckText(a, $"{path}[{i++}]", lang, errors);
                break;
            case JsonValueKind.String:
                var s = element.GetString()!;
                if (s.Contains('\u2014'))
                    errors.Add(new(lang, path, "contains an em dash"));
                if (s.Contains(" \u2013 ", StringComparison.Ordinal))
                    errors.Add(new(lang, path, "contains a spaced en dash"));
                if (lang == "cs" && s.Contains(';'))
                    errors.Add(new(lang, path, "Czech text contains a semicolon"));
                break;
        }
    }

    static string Join(string path, string key) => path.Length == 0 ? key : path + "." + key;

    static readonly (Regex Pattern, string What)[] External =
    [
        (new(@"<script\b[^>]*\bsrc\s*=", RegexOptions.IgnoreCase), "loads a script file"),
        (new(@"\b(?:src|srcset|poster|data)\s*=\s*[""']?[^""'>]*?(?:https?:)?//", RegexOptions.IgnoreCase), "loads a resource from another server"),
        (new(@"url\(\s*[""']?\s*(?:https?:)?//", RegexOptions.IgnoreCase), "loads a CSS resource from another server"),
        (new(@"@import\b", RegexOptions.IgnoreCase), "uses @import"),
    ];

    static readonly Regex LinkTag = new(@"<link\b[^>]*>", RegexOptions.IgnoreCase);
    static readonly Regex LinkRel = new(@"\brel\s*=\s*[""']?([^""'>]+)", RegexOptions.IgnoreCase);
    static readonly Regex LinkHref = new(@"\bhref\s*=\s*[""']?\s*(?:https?:)?//", RegexOptions.IgnoreCase);

    /// <summary>Checks a rendered page for anything that would make the browser contact another server.</summary>
    public static List<SiteError> ValidateOutput(string html, string file)
    {
        var errors = new List<SiteError>();
        foreach (var (pattern, what) in External)
        {
            foreach (Match m in pattern.Matches(html))
                errors.Add(new(file, Snippet(m.Value), what));
        }

        foreach (Match tag in LinkTag.Matches(html))
        {
            var rel = LinkRel.Match(tag.Value) is { Success: true } r ? r.Groups[1].Value.Trim().ToLowerInvariant() : "";
            if (rel is not ("canonical" or "alternate") && LinkHref.IsMatch(tag.Value))
                errors.Add(new(file, Snippet(tag.Value), "links a resource from another server"));
        }
        return errors;
    }

    static string Snippet(string s) => s.Length <= 80 ? s : s[..80] + "...";

    /// <summary>The bytes written to disk: LF line endings, UTF-8 without a BOM.</summary>
    public static byte[] Encode(string html)
        => new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(html.Replace("\r\n", "\n").Replace('\r', '\n'));
}

static class Cli
{
    public static int Run(string[] args)
    {
        if (args.Contains("--self-test"))
            return SelfTest.RunAll();

        var check = args.Contains("--check");
        var root = FindRepoRoot();
        var site = Path.Combine(root, "site");
        var docs = Path.Combine(root, "docs");

        var configJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(site, "site.json"))).RootElement;
        var languages = configJson.GetProperty("languages").EnumerateArray().Select(l => l.GetString()!).ToArray();
        var errors = new List<SiteError>();
        var strings = new Dictionary<string, JsonElement>();
        foreach (var lang in languages)
        {
            var path = Path.Combine(site, "strings", lang + ".json");
            if (!File.Exists(path))
            {
                errors.Add(new($"site/strings/{lang}.json", "", "missing"));
                continue;
            }
            strings[lang] = JsonDocument.Parse(File.ReadAllText(path)).RootElement;
        }

        var names = strings.ToDictionary(
            s => s.Key,
            s => s.Value.TryGetProperty("languageName", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : s.Key);
        var config = new SiteConfig(
            configJson.GetProperty("baseUrl").GetString()!,
            configJson.GetProperty("defaultLanguage").GetString()!,
            languages,
            names);

        errors.AddRange(SiteGen.ValidateStrings(strings, config));
        var template = File.ReadAllText(Path.Combine(site, "template.html"));
        var pages = new Dictionary<string, byte[]>();
        foreach (var (lang, json) in strings)
        {
            var relative = $"docs/{config.FolderOf(lang)}index.html";
            var html = SiteGen.Render(template, json, lang, config, errors);
            errors.AddRange(SiteGen.ValidateOutput(html, relative));
            pages[relative] = SiteGen.Encode(html);
        }

        if (errors.Count > 0)
        {
            foreach (var e in errors)
                Console.Error.WriteLine(e);
            Console.Error.WriteLine($"{errors.Count} error(s), nothing written.");
            return 1;
        }

        var stale = new List<string>();
        foreach (var (relative, bytes) in pages)
        {
            var path = Path.Combine(root, relative);
            var onDisk = File.Exists(path) ? Normalize(File.ReadAllBytes(path)) : null;
            if (onDisk != null && onDisk.AsSpan().SequenceEqual(bytes))
                continue;

            if (check)
            {
                stale.Add(relative);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            Console.WriteLine($"wrote {relative}");
        }

        if (check && stale.Count > 0)
        {
            foreach (var s in stale)
                Console.Error.WriteLine($"{s}: out of date or edited by hand. Run: dotnet run tools/sitegen.cs");
            return 1;
        }

        Console.WriteLine(check ? $"{pages.Count} page(s) up to date." : $"{pages.Count} page(s) generated.");
        return 0;
    }

    /// <summary>A Windows checkout may hold CRLF; compare as LF so the check matches the committed bytes.</summary>
    static byte[] Normalize(byte[] bytes) => SiteGen.Encode(new UTF8Encoding(false).GetString(bytes).TrimStart('﻿'));

    static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(Directory.GetCurrentDirectory()); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Markd.slnx")) || Directory.Exists(Path.Combine(dir.FullName, ".git")))
                return dir.FullName;
        }
        throw new InvalidOperationException("Run this from inside the Markd repository.");
    }
}

static class SelfTest
{
    static readonly SiteConfig Config = new("https://jame581.github.io/Markd/", "en", ["en", "cs", "de", "fr"]);

    static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    static string Render(string template, string json, string lang = "en")
    {
        var errors = new List<SiteError>();
        var html = SiteGen.Render(template, Json(json), lang, Config, errors);
        if (errors.Count > 0)
            throw new Exception("unexpected errors: " + string.Join("; ", errors));
        return html;
    }

    static void Equal(string expected, string actual)
    {
        if (expected != actual)
            throw new Exception($"expected <{expected}> but got <{actual}>");
    }

    static void Contains(string needle, string haystack)
    {
        if (!haystack.Contains(needle, StringComparison.Ordinal))
            throw new Exception($"expected to find <{needle}> in <{haystack}>");
    }

    static void HasError(IEnumerable<SiteError> errors, params string[] parts)
    {
        if (!errors.Any(e => parts.All(p => e.ToString().Contains(p, StringComparison.Ordinal))))
            throw new Exception($"expected an error mentioning {string.Join(", ", parts)}, got: {string.Join("; ", errors)}");
    }

    static void NoErrors(IEnumerable<SiteError> errors)
    {
        if (errors.Any())
            throw new Exception("expected no errors, got: " + string.Join("; ", errors));
    }

    static Dictionary<string, JsonElement> Languages(params (string Lang, string Json)[] files)
        => files.ToDictionary(f => f.Lang, f => Json(f.Json));

    const string Base = """{"lang":"en","languageName":"English","hero":{"title":"Hi"}}""";

    static void RendersEscapedStringAtPath()
        => Equal("<h1>A &amp; B</h1>", Render("<h1>{{hero.title}}</h1>", """{"hero":{"title":"A & B"}}"""));

    static void RepeatsEachBlock()
        => Equal("<ul><li>One</li><li>Two</li></ul>",
            Render("<ul>{{#each features}}<li>{{item.title}}</li>{{/each}}</ul>",
                """{"features":[{"title":"One"},{"title":"Two"}]}"""));

    static void NonRootPagesUseParentRelativeAssets()
    {
        Equal("../assets/x.png", Render("{{root}}assets/x.png", "{}", "cs"));
        Equal("assets/x.png", Render("{{root}}assets/x.png", "{}", "en"));
    }

    static void AlternatesListEveryLanguageAndDefault()
    {
        var html = Render("{{alternates}}", "{}", "cs");
        Contains("hreflang=\"en\" href=\"https://jame581.github.io/Markd/\"", html);
        Contains("hreflang=\"cs\" href=\"https://jame581.github.io/Markd/cs/\"", html);
        Contains("hreflang=\"x-default\" href=\"https://jame581.github.io/Markd/\"", html);
        Contains("https://jame581.github.io/Markd/cs/", Render("{{pageUrl}}", "{}", "cs"));
    }

    static void LanguageSwitcherMarksTheCurrentPage()
    {
        var html = Render("{{languageSwitcher}}", "{}", "de");
        Contains("href=\"../cs/\"", html);
        Contains("href=\"../\"", html);
        Contains("aria-current=\"page\"", html);
    }

    static void KeyParity()
    {
        var de = """{"lang":"de","languageName":"Deutsch","hero":{}}""";
        HasError(SiteGen.ValidateStrings(Languages(("en", Base), ("de", de)), Config), "de", "hero.title");

        var extra = """{"lang":"de","languageName":"Deutsch","hero":{"title":"Hallo","x":"y"}}""";
        HasError(SiteGen.ValidateStrings(Languages(("en", Base), ("de", extra)), Config), "de", "hero.x");

        var en = """{"lang":"en","languageName":"English","f":[{"t":"a"},{"t":"b"}]}""";
        var shortList = """{"lang":"de","languageName":"Deutsch","f":[{"t":"a"}]}""";
        HasError(SiteGen.ValidateStrings(Languages(("en", en), ("de", shortList)), Config), "de", "f");

        var ok = """{"lang":"de","languageName":"Deutsch","hero":{"title":"Hallo"}}""";
        NoErrors(SiteGen.ValidateStrings(Languages(("en", Base), ("de", ok)), Config));
    }

    static void UnknownPlaceholderFails()
    {
        var errors = new List<SiteError>();
        SiteGen.Render("{{nope}}", Json("{}"), "fr", Config, errors);
        HasError(errors, "fr", "nope");
    }

    static void NoDashes()
    {
        var em = """{"lang":"de","languageName":"Deutsch","hero":{"title":"a \u2014 b"}}""";
        HasError(SiteGen.ValidateStrings(Languages(("en", Base), ("de", em)), Config), "de", "hero.title");
        var en = """{"lang":"de","languageName":"Deutsch","hero":{"title":"a \u2013 b"}}""";
        HasError(SiteGen.ValidateStrings(Languages(("en", Base), ("de", en)), Config), "de", "hero.title");
    }

    static void NoCzechSemicolons()
    {
        var cs = """{"lang":"cs","languageName":"Čeština","hero":{"title":"a; b"}}""";
        HasError(SiteGen.ValidateStrings(Languages(("en", Base), ("cs", cs)), Config), "cs", "hero.title");
    }

    static void UnbalancedSyntaxFails()
    {
        foreach (var template in new[] { "<p>{{hero.title</p>", "{{#each features}}<li>{{item.title}}</li>{{/eac}}" })
        {
            var errors = new List<SiteError>();
            SiteGen.Render(template, Json("""{"hero":{"title":"x"},"features":[{"title":"a"}]}"""), "de", Config, errors);
            HasError(errors, "de");
        }
    }

    static void NoExternalResources()
    {
        string[] bad =
        [
            "<script src=\"https://x.example/a.js\"></script>",
            "<link rel=\"stylesheet\" href=\"https://fonts.example/css\">",
            "<img src=\"http://x.example/a.png\">",
            "<img srcset=\"https://x.example/a.png 2x\">",
            "<div style=\"background:url(https://x.example/a.png)\"></div>",
            "<style>@import 'x.css';</style>",
        ];
        foreach (var html in bad)
            HasError(SiteGen.ValidateOutput(html, "docs/index.html"), "docs/index.html");

        NoErrors(SiteGen.ValidateOutput(
            """
            <a href="https://play.google.com/store/apps/details?id=x">Play</a>
            <link rel="canonical" href="https://jame581.github.io/Markd/">
            <link rel="alternate" hreflang="cs" href="https://jame581.github.io/Markd/cs/">
            <meta property="og:image" content="https://jame581.github.io/Markd/assets/og.png">
            <img src="assets/a.png">
            """, "docs/index.html"));
    }

    static void OutputIsLfUtf8NoBom()
    {
        var bytes = SiteGen.Encode("a\r\nb\rč\n");
        if (bytes.Contains((byte)'\r'))
            throw new Exception("found CR");
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            throw new Exception("found BOM");
        Equal("a\nb\nč\n", Encoding.UTF8.GetString(bytes));
    }

    public static int RunAll()
    {
        (string Name, Action Test)[] tests =
        [
            (nameof(RendersEscapedStringAtPath), RendersEscapedStringAtPath),
            (nameof(RepeatsEachBlock), RepeatsEachBlock),
            (nameof(NonRootPagesUseParentRelativeAssets), NonRootPagesUseParentRelativeAssets),
            (nameof(AlternatesListEveryLanguageAndDefault), AlternatesListEveryLanguageAndDefault),
            (nameof(LanguageSwitcherMarksTheCurrentPage), LanguageSwitcherMarksTheCurrentPage),
            (nameof(KeyParity), KeyParity),
            (nameof(UnknownPlaceholderFails), UnknownPlaceholderFails),
            (nameof(UnbalancedSyntaxFails), UnbalancedSyntaxFails),
            (nameof(NoDashes), NoDashes),
            (nameof(NoCzechSemicolons), NoCzechSemicolons),
            (nameof(NoExternalResources), NoExternalResources),
            (nameof(OutputIsLfUtf8NoBom), OutputIsLfUtf8NoBom),
        ];
        var failed = 0;
        foreach (var (name, test) in tests)
        {
            try
            {
                test();
                Console.WriteLine($"PASS {name}");
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"FAIL {name}: {ex.GetType().Name}: {ex.Message}");
            }
        }
        Console.WriteLine($"{tests.Length - failed}/{tests.Length} passed");
        return failed == 0 ? 0 : 1;
    }
}
