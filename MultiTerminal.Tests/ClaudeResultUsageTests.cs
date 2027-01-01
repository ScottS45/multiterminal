using System.Text.Json;
using MultiTerminal.Conversation;

public sealed class ClaudeResultUsageTests
{
    [Fact]
    public void AdjacentResultsDoNotCarryUsageOrLineageAcrossPackets()
    {
        var session = new ConversationSession { Id = "conversation", ProjectId = "project", TaskId = "card" };
        var packets = new[] {
            "{\"type\":\"result\",\"session_id\":\"s1\",\"uuid\":\"r1\",\"modelUsage\":{\"model-a\":{\"inputTokens\":2,\"outputTokens\":3,\"cacheReadInputTokens\":4,\"cacheCreationInputTokens\":5}},\"usage\":{\"input_tokens\":2}}",
            "{\"type\":\"result\",\"is_error\":true,\"session_id\":\"s2\",\"uuid\":\"r2\",\"modelUsage\":{\"model-b\":{\"inputTokens\":1,\"outputTokens\":0,\"cacheReadInputTokens\":0,\"cacheCreationInputTokens\":0}}}",
            "{\"type\":\"result\",\"session_id\":\"s3\"}",
            "{\"type\":\"result\",\"session_id\":\"s4\",\"modelUsage\":{\"model-c\":{\"inputTokens\":-1,\"outputTokens\":0,\"cacheReadInputTokens\":0,\"cacheCreationInputTokens\":0}}}"
        };
        var results = packets.Select((packet, i) => {
            using var doc = JsonDocument.Parse(packet);
            return ClaudeResultUsage.FromResult(doc.RootElement, session, "message-" + i);
        }).ToArray();
        Assert.Equal(new[] { "available", "available", "missing", "invalid" }, results.Select(x => x.ModelUsageStatus));
        Assert.Equal("card", results[0].TaskId);
        Assert.Equal("r2", results[1].ResultId);
        Assert.Equal("s3", results[2].NativeSessionId);
        Assert.Equal(2, results[0].Models["model-a"].GetProperty("inputTokens").GetInt32());
        Assert.True(results[1].IsError);
        Assert.Empty(results[2].Models);
        Assert.Empty(results[3].Models);
        Assert.Null(results[2].IsError);
        Assert.ThrowsAny<JsonException>(() => JsonDocument.Parse("{malformed"));
    }
}
