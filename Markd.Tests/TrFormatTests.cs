using Markd.Localization;
using Markd.Services.Sync;
using Microsoft.Maui.Controls;
using Xunit;

namespace Markd.Tests;

public class TrFormatTests
{
    [Fact]
    public void An_argument_fills_the_texts_placeholder()
    {
        var button = new Button { BindingContext = new CloudProviderOption("google", "Google Drive") };
        var binding = new TrExtension { Key = "Sync_ConnectProvider", Arg = new Binding(nameof(CloudProviderOption.DisplayName)) }
            .ProvideValue(null!);

        button.SetBinding(SemanticProperties.DescriptionProperty, binding);

        Assert.Equal("Connect Google Drive", SemanticProperties.GetDescription(button));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void An_unresolved_or_null_argument_is_left_empty(int context)
    {
        var button = new Button();
        if (context == 1)
            button.BindingContext = new object();   // no such property
        else if (context == 2)
            button.BindingContext = new CloudProviderOption("x", null!);
        var binding = new TrExtension { Key = "Sync_ConnectProvider", Arg = new Binding(nameof(CloudProviderOption.DisplayName)) }
            .ProvideValue(null!);

        button.SetBinding(SemanticProperties.DescriptionProperty, binding);

        Assert.Equal("Connect ", SemanticProperties.GetDescription(button));
    }

    [Fact]
    public void An_unset_argument_never_shows_an_object_name()
    {
        var text = Tr.FormatConverter.Instance.Convert(
            ["Connect {0}", BindableProperty.UnsetValue], typeof(string), null, System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal("Connect ", text);
    }
}
