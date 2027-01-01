using System.Diagnostics;
using System.Text;
using MultiTerminal.Conversation;

public sealed class ClaudeUsageObservationTests
{
    [Fact]
    public async Task NativeReaderRetainsOnlyTheCurrentInvocationAndStoreDeduplicatesResults()
    {
        var session = new ConversationSession { Id = Guid.NewGuid().ToString("N"), ProjectId = "project", TaskId = "task-at-start" };
        using var client = new ClaudeConversationClient();
        var failures = new List<string>();
        client.Failed += failures.Add;
        var success = await Read(client, session,
            """{"type":"result","session_id":"native","uuid":"result-a","is_error":false,"modelUsage":{"claude":{"inputTokens":2,"cacheReadInputTokens":3,"cacheCreationInputTokens":5,"outputTokens":7,"extra":"discarded"}},"usage":{"input_tokens":100}}""");
        var error = await Read(client, session,
            """{"type":"result","session_id":"native","uuid":"result-b","is_error":true,"modelUsage":{"claude":{"inputTokens":1,"cacheReadInputTokens":0,"cacheCreationInputTokens":0,"outputTokens":0}}}""");
        var missing = await Read(client, session, """{"type":"result","session_id":"native","uuid":"result-c"}""");
        var malformed = await Read(client, session, "{malformed-json");
        var empty = await Read(client, session, "");

        var started = DateTimeOffset.UtcNow;
        var duration = TimeSpan.FromMilliseconds(250);
        session.TaskId = "later-task";
        Assert.True(ClaudeUsageObservation.Record(session, "task-at-start", started, duration, success));
        Assert.False(ClaudeUsageObservation.Record(session, "later-task", started, duration, success));
        foreach (var invocation in new[] { error, missing, malformed, empty })
            Assert.True(ClaudeUsageObservation.Record(session, session.TaskId, started, duration, invocation));
        Assert.Equal(3, failures.Count);
        Assert.Equal(new[] { "available", "available", "missing", "no-result", "no-result" },
            session.ClaudeUsage.Select(row => row.Status));
        Assert.Equal("task-at-start", session.ClaudeUsage[0].TaskId);
        Assert.Equal("native", session.ClaudeUsage[0].NativeSessionId);
        Assert.Equal(250, session.ClaudeUsage[0].ElapsedMs);
        Assert.Equal(new ClaudeModelTokenCounts(2, 3, 5, 7), session.ClaudeUsage[0].Models["claude"]);
        Assert.True(session.ClaudeUsage[1].IsError);
        Assert.Empty(session.ClaudeUsage[2].Models);
        Assert.Empty(session.ClaudeUsage[4].Models);

        string directory = Directory.CreateTempSubdirectory("mt-claude-usage-").FullName;
        try
        {
            var store = new ConversationStore(directory);
            store.Save(session, indexHistory: false);
            var saved = store.Load(session.Id, session.ProjectId);
            Assert.Equal("task-at-start", saved.ClaudeUsage[0].TaskId);
            Assert.Equal(session.ClaudeUsage[0].Models["claude"], saved.ClaudeUsage[0].Models["claude"]);
            Assert.Equal("no-result", saved.ClaudeUsage[4].Status);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task<IReadOnlyList<ClaudeResultUsage>> Read(
        ClaudeConversationClient client, ConversationSession session, string packet)
    {
        var command = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand",
                     Convert.ToBase64String(Encoding.Unicode.GetBytes("[Console]::WriteLine('" + packet.Replace("'", "''") + "')")) })
            command.ArgumentList.Add(argument);
        using var process = Process.Start(command);
        return await client.ReadTurnAsync(process, session);
    }
}
