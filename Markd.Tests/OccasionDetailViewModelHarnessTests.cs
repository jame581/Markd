using Xunit;

namespace Markd.Tests;

public class OccasionDetailViewModelHarnessTests
{
    [Fact]
    public async Task Runs_detail_viewmodel_harness()
    {
        await OccasionDetailViewModelTests.RunAsync();
    }
}

[Collection(nameof(GlobalCultureCollection))]
public class OccasionDetailViewModelLanguageTests
{
    [Fact]
    public Task A_language_switch_rerenders_text_whose_value_did_not_change() =>
        OccasionDetailViewModelTests.LanguageSwitch_RerendersTextWhoseValueDidNotChange();
}
