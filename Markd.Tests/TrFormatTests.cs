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
}
