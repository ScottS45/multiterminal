using System.Text.Json;
using MultiTerminal.Conversation;

namespace MultiTerminal.Tests;

public class CodexRateLimitsTests
{
    [Fact]
    public void AccountReadUsesKeyedWindowsWhenPresentAndSupportsTheLegacySnapshot()
    {
        string id = Guid.NewGuid().ToString("N");
        string legacy = Guid.NewGuid().ToString("N");
        CodexRateLimits.UpdateFromRead(JsonSerializer.SerializeToElement(new
        {
            rateLimits = new { limitId = legacy, primary = new { usedPercent = 0 } },
            rateLimitsByLimitId = new Dictionary<string, object> { [id] = new { secondary = new { usedPercent = 42 } } }
        }));
        Assert.DoesNotContain(CodexRateLimits.Current(), row => row.GetProperty("limitId").GetString() == legacy);
        var snapshot = CodexRateLimits.Current().Single(row => row.GetProperty("limitId").GetString() == id);
        Assert.Equal(42, snapshot.GetProperty("secondary").GetProperty("usedPercent").GetInt32());

        CodexRateLimits.UpdateFromRead(JsonSerializer.SerializeToElement(new
        {
            rateLimits = new { limitId = legacy, primary = new { usedPercent = 0 } },
            rateLimitsByLimitId = (object)null
        }));
        Assert.Contains(CodexRateLimits.Current(), row => row.GetProperty("limitId").GetString() == legacy);
    }

    [Fact]
    public void MissingAllowanceResponseKeepsLastReportedAccountWindow()
    {
        string id = Guid.NewGuid().ToString("N");
        CodexRateLimits.Update(JsonSerializer.SerializeToElement(new
        {
            limitId = id, primary = new { usedPercent = 23, resetsAt = 1700000000 }
        }));
        Assert.Equal("reported", CodexRateLimits.ReadStatus);

        CodexRateLimits.UpdateFromRead(JsonSerializer.SerializeToElement(new { rateLimits = (object)null }));
        Assert.Equal("unavailable", CodexRateLimits.ReadStatus);
        Assert.Contains(CodexRateLimits.Current(), item => item.GetProperty("limitId").GetString() == id);
    }

    [Fact]
    public void SparseNotificationsPreservePreviouslyReportedWindowDetails()
    {
        string id = Guid.NewGuid().ToString("N");
        CodexRateLimits.Update(JsonSerializer.SerializeToElement(new { limitId = id, limitName = "Fixture",
            primary = new { usedPercent = 20, windowDurationMins = 300, resetsAt = 1700000000 } }));
        CodexRateLimits.Update(JsonSerializer.SerializeToElement(new { limitId = id, limitName = (string)null,
            primary = new { usedPercent = 25, windowDurationMins = (int?)null, resetsAt = (int?)null } }));
        var result = CodexRateLimits.Current().Single(item => item.GetProperty("limitId").GetString() == id);
        Assert.Equal("Fixture", result.GetProperty("limitName").GetString());
        var primary = result.GetProperty("primary");
        Assert.Equal(25, primary.GetProperty("usedPercent").GetInt32());
        Assert.Equal(300, primary.GetProperty("windowDurationMins").GetInt32());
        Assert.Equal(1700000000, primary.GetProperty("resetsAt").GetInt32());
    }
}
