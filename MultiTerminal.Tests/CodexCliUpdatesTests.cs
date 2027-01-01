using MultiTerminal.Services;

namespace MultiTerminal.Tests;

public class CodexCliUpdatesTests
{
    [Fact]
    public void ExternalUpgradeInvalidatesAvailablePromptWithinDailyWindow()
    {
        var now = DateTimeOffset.UtcNow;
        var saved = CodexCliStatus.FromCheck("codex.exe", "0.179.0", "0.180.0", now);
        Assert.True(saved.CanReuseRelease("codex.exe", now.AddHours(1)));
        Assert.False(saved.CanReuseRelease("other.exe", now));
        Assert.False(saved.CanReuseRelease("codex.exe", now.AddDays(1)));
        var refreshed = CodexCliStatus.FromCheck("codex.exe", "0.180.0", saved.Latest, saved.CheckedAt.Value);
        Assert.Equal("current", refreshed.Kind);
        Assert.Equal(now, refreshed.CheckedAt);
    }

    [Theory]
    [InlineData("0.172.0", "0.173.0", "available", "0.172.0 \u2192 0.173.0")]
    [InlineData("0.172.0", "0.172.0", "current", "0.172.0")]
    [InlineData("0.172.0", null, "unavailable", "0.172.0")]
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
        var title = view.GetProperty("title").GetString();
        if (installed != null) Assert.Contains($"Installed {installed}", title);
        Assert.Equal(kind == "available", title.Contains("Update available"));
        if (kind == "available") Assert.Contains("Update now", view.GetProperty("title").GetString());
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
