using System.Text.Json;
using MultiTerminal.Conversation;
using MultiTerminal.MCPServer.Models;
using MultiTerminal.Services;

namespace MultiTerminal.Tests;

public class LocalExtractionTests
{
    private const string Packet = "MT-EXTRACT/1\n{\"project\":\"p1\",\"field\":\"bin\",\"type\":\"integer\",\"evidence\":\"Current bin 61\"}";

    [Theory]
    [InlineData("{\"bin\":61}", true)]
    [InlineData("{\"bin\":null}", true)]
    [InlineData("{\"bin\":true}", false)]
    [InlineData("{\"bin\":1.0}", false)]
    [InlineData("{\"bin\":\"null\"}", false)]
    [InlineData("{\"bin\":0,\"bin\":61}", false)]
    [InlineData("{\"bin\":61,\"extra\":0}", false)]
    [InlineData("{\"Bin\":61}", false)]
    [InlineData("~~~json\n{\"bin\":61}\n~~~", false)]
    [InlineData("{\"bin\":61}\nLocal advisory", false)]
    [InlineData("{\"bin\":", false)]
    public void StrictShape(string answer, bool expected) =>
        Assert.Equal(expected, LocalExtraction.Parse(Packet, "p1").Matches(answer));

    [Fact]
    public void RejectWrongScopeOrMalformedPacketBeforeInference()
    {
        Assert.Null(LocalExtraction.Parse("Regular review", "p1"));
        Assert.Throws<InvalidOperationException>(() => LocalExtraction.Parse(Packet, "p2"));
        Assert.Throws<InvalidOperationException>(() => LocalExtraction.Parse(Packet.Replace("61", new string('x', 6001)), "p1"));
        Assert.Throws<InvalidOperationException>(() => LocalExtraction.Parse(Packet.Replace("p1", "p1\",\"project\":\"p1"), "p1"));
        Assert.Throws<InvalidOperationException>(() => LocalExtraction.Parse(Packet.Replace("integer", "execute"), "p1"));
        Assert.Throws<InvalidOperationException>(() => LocalExtraction.Parse(Packet.Replace("bin", "/sources"), "p1"));
    }

    [Fact]
    public void SavedResponsePreservesRawAnswerWithoutParsingTheDisplay()
    {
        var packet = LocalExtraction.Parse(Packet, "p1");
        var raw = "{\"bin\":61}";
        var capture = packet.Capture(JsonSerializer.SerializeToElement(new
        {
            answer = raw, job_id = "j1", provider = "ollama", worker_ms = 12.5, input_tokens = 100, output_tokens = 6,
        }));
        var session = new ConversationSession
        {
            ProjectId = "p1", LinkedTaskId = "t1", Provider = "local",
            Delegation = new ManagedDelegation { ParentConversationId = "parent", State = "review-needed", Extraction = capture, Result = raw + "\n\nLocal advisory" },
        };
        using var directory = new TemporaryStore();
        new ConversationStore(directory.Path).Save(session, false);
        var reopened = new ConversationStore(directory.Path);
        var saved = ManagedDelegationPolicy.FindRetry(reopened.ListMetadata("p1"), "parent", "t1");
        Assert.Equal(session.Id, saved.Id);
        Assert.Null(ManagedDelegationPolicy.FindRetry(reopened.ListMetadata("p2"), "parent", "t1"));
        var first = ManagedDelegationPolicy.Describe(saved, false);
        Assert.Equal("t1", first.TaskId);
        Assert.Equal(raw, first.Extraction.Answer);
        Assert.True(first.Extraction.SchemaValid);
        Assert.False(packet.Matches(first.Result));
        var full = reopened.Load(saved.Id, "p1");
        ConversationDocument.SaveManagedAcknowledgement(reopened, full);
        var handled = full.Delegation.HandledUtc;
        ConversationDocument.SaveManagedAcknowledgement(reopened, full);
        var after = ManagedDelegationPolicy.Describe(reopened.LoadMetadata(saved.Id, "p1"), false);
        Assert.NotNull(handled);
        Assert.Equal(handled, after.HandledUtc);
        Assert.Equal(first.Extraction, after.Extraction);
        Assert.False(first.BoardCompleted);
    }

    private sealed class TemporaryStore : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("mt-extraction-");
        public string Path => directory.FullName;
        public void Dispose() => directory.Delete(true);
    }

    [Fact]
    public void RealCardRetainsScopeAndSingleDeliveryAcrossRestart()
    {
        using var temp = new TemporaryStore();
        string db = Path.Combine(temp.Path, "board.db");
        string prior = Environment.GetEnvironmentVariable("MULTITERMINAL_TEST_DB");
        Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", db);
        try
        {
            Assert.Equal(db, TaskDatabase.GetDatabasePath());
            using var board = new TaskDatabase();
            board.SaveTask(new KanbanTask
            {
                Id = "child", Title = "Verify bin", Description = Packet, ProjectId = "p1",
                CreatedBy = "lead", Status = "todo",
            });
            var card = board.GetTask("child");
            Assert.Null(ManagedDelegationPolicy.ValidateTask(card, "p1", "lead", "local-qwen27"));
            var packet = LocalExtraction.Parse(card.Description, card.ProjectId);
            var request = JsonSerializer.SerializeToElement(packet.Request("fixture", "synthetic"));
            Assert.Empty(request.GetProperty("history").EnumerateArray());
            Assert.Equal("", request.GetProperty("card").GetString());
            Assert.StartsWith("/fast ", request.GetProperty("text").GetString());
            Assert.Contains("Current bin 61", request.GetProperty("text").GetString());
            var session = new ConversationSession
            {
                LinkedTaskId = card.Id, Provider = "local", ProjectId = card.ProjectId,
                Delegation = new ManagedDelegation
                {
                    ParentConversationId = "lead", State = "review-needed", FinishedUtc = DateTime.UtcNow,
                    Extraction = new LocalExtractionResult("{\"bin\":61}", "job", "ollama", 1, null, null, true),
                },
            };
            new ConversationStore(temp.Path).Save(session, false);
            var recovered = new ConversationStore(temp.Path).ListMetadata("p1");
            Assert.Single(recovered);
            var retry = ManagedDelegationPolicy.FindRetry(recovered, "lead", card.Id);
            Assert.Equal(session.Id, retry.Id);
            Assert.Null(ManagedDelegationPolicy.FindRetry(recovered, "other", card.Id));
            var delivery = ManagedDelegationPolicy.Describe(retry, false, board.GetTask(card.Id));
            Assert.Equal("review-needed", delivery.State);
            Assert.Equal("todo", delivery.TaskStatus);
            Assert.Equal("job", delivery.Extraction.JobId);
        }
        finally
        {
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", prior);
            System.Data.SQLite.SQLiteConnection.ClearAllPools();
        }
    }

    // Explicit opt-in keeps the ordinary suite offline and free of model work.
    [Fact]
    public async Task HeldOutLocalBridge()
    {
        string directory = Environment.GetEnvironmentVariable("MT_LOCAL_EXTRACTION_EVAL");
        if (string.IsNullOrEmpty(directory)) return;
        const string folder = @"C:\Sample\AI Tools";
        using var client = new ConversationDocument.LocalClient();
        using var output = new StreamWriter(File.Open(Path.Combine(directory, "bridge.jsonl"), FileMode.CreateNew, FileAccess.Write));
        var cases = new[]
        {
            ("bin", "integer", "Earlier bin 13. Corrected bin 61.", "61"),
            ("count", "integer", "The order lists only a delivery date. No count was recorded.", "null"),
            ("city", "string", "The approved city is Lima.", "\"Lima\""),
            ("active", "boolean", "The flag active is false.", "false"),
        };
        for (int trial = -1; trial < 3; trial++)
        {
            foreach (var (field, type, evidence, expected) in cases)
            {
                if (trial < 0 && field != "bin") continue;
                foreach (bool compact in trial < 0 ? new[] { true } : new[] { trial != 1, trial == 1 })
                {
                    var watch = System.Diagnostics.Stopwatch.StartNew();
                    var packet = LocalExtraction.Parse("MT-EXTRACT/1\n" + JsonSerializer.Serialize(new
                    {
                        project = "b45f5d9c", field, type, evidence,
                    }), "b45f5d9c");
                    string padding = compact ? "" : string.Join("\n", Enumerable.Range(1, 50).Select(n => $"Archive row {n} reference R{n}")) + "\n";
                    var request = (packet with { Evidence = padding + evidence }).Request(folder, "synthetic");
                    var (display, result) = await client.SendAsync(request, CancellationToken.None, folder, packet);
                    using var parsed = result.SchemaValid ? JsonDocument.Parse(result.Answer) : null;
                    bool ok = parsed != null && parsed.RootElement.GetProperty(field).GetRawText() == expected;
                    Assert.Contains(result.JobId, display);
                    output.WriteLine(JsonSerializer.Serialize(new
                    {
                        trial, compact, field, ok, result.JobId, result.SchemaValid, result.WorkerMs, result.InputTokens,
                        result.OutputTokens, wall_ms = watch.Elapsed.TotalMilliseconds,
                    }));
                    output.Flush();
                }
            }
        }
    }
}
