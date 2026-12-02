using Markd.Core.Localization;

namespace Markd.Localization;

/// <summary><c>Text="{loc:Tr Settings_Language}"</c>: a one-way binding to the current language's text, updated live.</summary>
[ContentProperty(nameof(Key))]
[AcceptEmptyServiceProvider]
public sealed class TrExtension : IMarkupExtension<BindingBase>
{
    public string Key { get; set; } = string.Empty;

    public string? StringFormat { get; set; }

    /// <summary>
    /// A value for the text's <c>{0}</c>: <c>{loc:Tr Sync_ConnectProvider, Arg={Binding DisplayName}}</c> gives
    /// "Connect Google Drive", updated live with the language and the value.
    /// </summary>
    public BindingBase? Arg { get; set; }

    public BindingBase ProvideValue(IServiceProvider serviceProvider) =>
        Arg is null ? Tr.Bind(Key, StringFormat) : Tr.Format(Key, Arg);

    object IMarkupExtension.ProvideValue(IServiceProvider serviceProvider) => ProvideValue(serviceProvider);
}

/// <summary>The same binding for controls built in C#.</summary>
public static class Tr
{
    public static BindingBase Bind(string key, string? stringFormat = null) =>
        new Binding($"[{key}]", BindingMode.OneWay, source: LocalizationManager.Instance, stringFormat: stringFormat);

    /// <summary>The text for <paramref name="key"/> with <paramref name="arg"/>'s value as <c>{0}</c>.</summary>
    public static BindingBase Format(string key, BindingBase arg) =>
        new MultiBinding { Bindings = [Bind(key), arg], Converter = FormatConverter.Instance, Mode = BindingMode.OneWay };

    internal sealed class FormatConverter : IMultiValueConverter
    {
        public static readonly FormatConverter Instance = new();

        public object? Convert(object?[] values, Type targetType, object? parameter, System.Globalization.CultureInfo culture) =>
            values is [string format, .. var args]
                // An argument not resolved (yet) is left empty, never shown as an object's type name.
                ? string.Format(LocalizationManager.Instance.Culture, format,
                    args.Select(a => a is null || a == BindableProperty.UnsetValue ? string.Empty : a).ToArray())
                : null;

        public object?[] ConvertBack(object? value, Type[] targetTypes, object? parameter, System.Globalization.CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
