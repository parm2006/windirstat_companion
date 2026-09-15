using DiskAssistant.Setup;
using Spectre.Console;

namespace DiskAssistant.Tests;

public sealed class SetupMarkupTests
{
    [Fact]
    public void Installed_recommendation_is_valid_Spectre_markup()
    {
        string displayText = Program.BuildRecommendedModelDisplayText(
            "qwen3:1.7b",
            "about 1.4 GB",
            "Balanced default",
            isInstalled: true);

        Exception? exception = Record.Exception(() => new Markup(displayText));

        Assert.Null(exception);
    }

    [Fact]
    public void Installed_custom_model_is_valid_Spectre_markup()
    {
        string displayText = Program.BuildInstalledModelDisplayText(
            "local/model:[test]");

        Exception? exception = Record.Exception(() => new Markup(displayText));

        Assert.Null(exception);
    }
}
