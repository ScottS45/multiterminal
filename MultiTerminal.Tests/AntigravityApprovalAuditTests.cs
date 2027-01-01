using System.Text.Json;
using MultiTerminal.Conversation;
using MultiTerminal.Services;

namespace MultiTerminal.Tests;

public class AntigravityApprovalAuditTests
{
    [Fact]
    public void UserSettingSelectsOnlyOfferedOneTimeApproval()
    {
        using var request = JsonDocument.Parse("""
            {"options":[{"kind":"allow_always","optionId":"always"},
                        {"kind":"allow_once","optionId":"once"}]}
            """);
        Assert.Null(AntigravityHelperPermissions.UserAutomaticOption(request.RootElement, false));
        Assert.Equal("once", AntigravityHelperPermissions.UserAutomaticOption(request.RootElement, true));
        using var noOnce = JsonDocument.Parse("""{"options":[{"kind":"allow_always","optionId":"always"}]}""");
        Assert.Null(AntigravityHelperPermissions.UserAutomaticOption(noOnce.RootElement, true));
    }

    [Fact]
    public void AuditContainsNoRequestArgumentsOrTitleAndKeepsSource()
    {
        string directory = Path.Combine(Path.GetTempPath(), "mt-audit-" + Guid.NewGuid().ToString("N"));
        string path = Path.Combine(directory, "audit.jsonl");
        try
        {
            using var request = JsonDocument.Parse("""
                {"toolCall":{"name":"run_command","title":"secret title","rawInput":{"command":"secret argument"}}}
                """);
            Assert.True(AntigravityApprovalAudit.TryRecordAt(path, request.RootElement, "project", "conversation", "agent", "user_setting"));
            string log = File.ReadAllText(path);
            Assert.DoesNotContain("secret", log);
            var record = JsonSerializer.Deserialize<AntigravityApprovalAuditEntry>(log);
            Assert.Equal("run_command", record.Tool);
            Assert.Equal("user_setting", record.Source);
            Assert.Equal("allow_once", record.Decision);
            Assert.NotEqual(default, record.TimestampUtc);
            using var mcp = JsonDocument.Parse("""
                {"toolCall":{"name":"call_mcp_tool","rawInput":{"ToolName":"query_knowledge","Arguments":{"query":"secret query"}}}}
                """);
            Assert.True(AntigravityApprovalAudit.TryRecordAt(path, mcp.RootElement, "project", "conversation", "agent", "scoped_policy"));
            string[] lines = File.ReadAllLines(path);
            Assert.DoesNotContain("secret", lines[1]);
            Assert.Equal("mcp_query_knowledge", JsonSerializer.Deserialize<AntigravityApprovalAuditEntry>(lines[1]).Tool);
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
    }
}
