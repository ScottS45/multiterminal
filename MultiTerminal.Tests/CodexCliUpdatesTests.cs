using MultiTerminal.Services;

namespace MultiTerminal.Tests;

public class CodexCliUpdatesTests
{
    [Theory]
    [InlineData("0.172.0", "0.173.0", "available", "Update available")]
    [InlineData("0.172.0", "0.172.0", "current", "Up to date")]
    [InlineData("0.172.0", null, "unavailable", "Check unavailable")]
    [InlineData(null, null, "unavailable", "Check unavailable")]
    public void StatusSurvivesRestartAndPublishesTheSameLabelToBothHeaders(
        string installed, string latest, string kind, string label)
    {
        var status = CodexCliStatus.FromCheck("codex.exe", installed, latest, DateTimeOffset.UtcNow);
        string json = System.Text.Json.JsonSerializer.Serialize(status);
        var restored = System.Text.Json.JsonSerializer.Deserialize<CodexCliStatus>(json);
        Assert.Equal(status, restored);
        Assert.Equal(kind, restored.Kind);
        var view = System.Text.Json.JsonSerializer.SerializeToElement(restored.ToView());
        Assert.Equal(label, view.GetProperty("label").GetString());
        Assert.False(view.GetProperty("busy").GetBoolean());
    }

    [Fact]
    public void ChecksAreThrottledAcrossRestarts()
    {
        var now = DateTimeOffset.Parse("2026-11-29T16:00:00Z");
        Assert.True(CodexCliUpdates.CheckIsDue(null, now));
        Assert.False(CodexCliUpdates.CheckIsDue(now.AddHours(-23).ToString("O"), now));
        Assert.True(CodexCliUpdates.CheckIsDue(now.AddDays(-1).ToString("O"), now));
    }

    [Theory]
    [InlineData("0.172.0", "0.173.0", true)]
    [InlineData("0.172.0", "0.172.0", false)]
    [InlineData("0.172.0-alpha.2", "0.172.0", true)]
    [InlineData("0.174.0-alpha.2", "0.173.0", false)]
    public void ComparesCodexVersions(string installed, string latest, bool newer)
    {
        Assert.Equal(installed, CodexCliUpdates.ParseVersionOutput($"codex-cli {installed}\r\n"));
        Assert.Equal(newer, CodexCliUpdates.IsNewer(installed, latest));
    }

    [Theory]
    [InlineData("rust-v0.173.0", false, false, "0.173.0")]
    [InlineData("rust-v0.173.0-alpha.1", false, true, null)]
    [InlineData("rust-v0.173.0", true, false, null)]
    [InlineData("0.173.0", false, false, null)]
    public void OffersOnlyStableOfficialTags(string tag, bool draft, bool prerelease, string version)
    {
        var response = System.Text.Json.JsonSerializer.Serialize(new { tag_name = tag, draft, prerelease });
        Assert.Equal(version, CodexCliUpdates.ParseStableRelease(response));
    }
}
