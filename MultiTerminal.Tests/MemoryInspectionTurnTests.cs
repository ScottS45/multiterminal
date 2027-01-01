using System.Text.Json;
using MultiTerminal.Conversation;

namespace MultiTerminal.Tests;

public sealed class MemoryInspectionTurnTests
{
    private const string Session = "2fda0d51-870e-44fc-ae20-848427088c4c";
    private const string Turn = "4ee7c824-c9a0-4afb-aec1-3d23ad3ae36b";

    [Theory]
    [InlineData(Session, @"C:\ExampleWork\Project\folder\..", null, null, true)]
    [InlineData(Session, @"C:\ExampleWork\Project Other", null, null, false)]
    [InlineData(Session, @"\\machine\share\Project", null, null, false)]
    [InlineData(Session, @"C:\ExampleWork\Project", Turn, null, false)]
    [InlineData(Session, @"C:\ExampleWork\Project", null, "guardian_review", false)]
    [InlineData(Turn, @"C:\ExampleWork\Project", null, null, false)]
    public void WorkspaceRequiresThePaneNativeThread(string nativeId, string cwd, string parent, string source, bool allowed)
    {
        var thread = JsonSerializer.SerializeToElement(new { id = nativeId, cwd, parentThreadId = parent, threadSource = source });
        Assert.Equal(allowed, MemoryInspectionTurn.VerifiedWorkspace(thread, Session, @"C:\ExampleWork\Project\") != null);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(Turn, true)]
    [InlineData(Session, false)]
    public void NativePageCannotSubstituteAnOldTurnForTheActiveTurn(string activeTurn, bool allowed)
    {
        var page = JsonSerializer.SerializeToElement(new { data = new[] { new { id = Turn, status = "inProgress" } } });
        var picked = MemoryInspectionTurn.LatestTurn(page, activeTurn);
        Assert.Equal(allowed ? Turn : null, picked.Id);
        Assert.Equal(allowed ? "inProgress" : null, picked.Status);
    }

    [Fact]
    public void MissingPageAndMismatchedServiceEvidenceAreUnavailable()
    {
        Assert.Null(MemoryInspectionTurn.LatestTurn(JsonSerializer.SerializeToElement(new { data = Array.Empty<object>() }), null).Id);
        var binding = new MemoryInspectionTurn(@"C:\Project", @"C:\Project", Session, Turn, "completed");
        Assert.False(binding.MatchesEvidence(JsonSerializer.SerializeToElement(new { project = "project" })));
        Assert.False(binding.MatchesEvidence(JsonSerializer.SerializeToElement(new { project = "project", turn_inspection = new { session = Turn, turn = Turn } })));
        var response = JsonSerializer.SerializeToElement(new { project = "project", turn_inspection = new { session = Session, turn = Turn } });
        Assert.True(binding.MatchesEvidence(response));
        Assert.False((binding with { Scope = "other" }).MatchesEvidence(response));
    }
}
