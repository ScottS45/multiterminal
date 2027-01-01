using MultiTerminal.API.Controllers;
using MultiTerminal.Conversation;

namespace MultiTerminal.Tests;

public sealed class DesktopCodexSettingsTests
{
    private static readonly CodexConversationClient.RuntimeModel[] Catalog =
    [
        new("baseline", "Baseline", ["low", "high"], "low", true, true),
        new("alternate", "Alternate", ["low", "medium"], "medium", true, false),
        new("hidden", "Hidden", ["low"], "low", false, false)
    ];

    [Theory]
    [InlineData(null, null, "baseline", "low")]
    [InlineData("alternate", null, "alternate", "low")]
    [InlineData(null, "high", "baseline", "high")]
    [InlineData("alternate", "medium", "alternate", "medium")]
    public void TurnOverridesAreIndependentOfTheBaseline(string model, string effort, string expectedModel, string expectedEffort)
    {
        var settings = ConversationDocument.SelectDesktopSettings(Command(model, effort), Catalog,
            "baseline", "low", "alternate", "medium");
        Assert.Equal(("baseline", "low"), settings.Baseline);
        Assert.Equal((expectedModel, expectedEffort), settings.Turn);
    }

    [Theory]
    [InlineData("unavailable", null, "low")]
    [InlineData("hidden", null, "low")]
    [InlineData("alternate", "high", "low")]
    [InlineData("alternate", null, "high")]
    public void AnUnsupportedCombinationIsRejected(string model, string effort, string configuredEffort)
    {
        Assert.Throws<ConversationDocument.DesktopModelSelectionException>(() =>
            ConversationDocument.SelectDesktopSettings(Command(model, effort), Catalog, "baseline", configuredEffort, null, null));
    }

    [Fact]
    public void MissingConversationAndProfileSettingsUseTheRuntime()
    {
        var settings = ConversationDocument.SelectDesktopSettings(Command(null, null), Catalog, null, null, "alternate", null);
        Assert.Equal(("alternate", "medium"), settings.Turn);
        settings = ConversationDocument.SelectDesktopSettings(Command(null, null), Catalog, null, null, null, null);
        Assert.Equal(("baseline", "low"), settings.Turn);
    }

    private static DesktopCodexController.Command Command(string model, string effort) =>
        new("send", null, null, "test", null, null, model, effort);
}
