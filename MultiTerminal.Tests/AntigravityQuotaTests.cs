using System;
using System.IO;
using System.Linq;
using MultiTerminal.Conversation;
using Xunit;

public class AntigravityQuotaTests
{
    [Fact]
    public void UsageObservationRoundTripsAssignmentBindingAndUnknownBilling()
    {
        const string legacy = """{"TaskId":"card","PoolChanges":[]}""";
        Assert.Null(System.Text.Json.JsonSerializer.Deserialize<AntigravityTaskObservation>(legacy).BillableUsageStatus);
        var bound = new AntigravityTaskObservation("card", "model", "low", "end_turn", 2, true,
            DateTimeOffset.UnixEpoch, null)
        {
            ProjectId = "project", ConversationId = "conversation", ProviderSessionId = "provider-session",
            Provider = "antigravity", BillableUsageStatus = "unavailable"
        };
        Assert.Equal(bound, System.Text.Json.JsonSerializer.Deserialize<AntigravityTaskObservation>(
            System.Text.Json.JsonSerializer.Serialize(bound)));
    }

    [Fact]
    public void ParsesOfficialNestedUsageFixture()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "evaluations", "antigravity-cli-20261211", "account-qualification.json"))) directory = directory.Parent;
        Assert.NotNull(directory);
        var snapshot = AntigravityQuota.Parse(File.ReadAllText(Path.Combine(directory.FullName, "evaluations", "antigravity-cli-20261211", "account-qualification.json")));
        Assert.Equal(2, snapshot.Groups.Length);
        Assert.All(snapshot.Groups, group => Assert.Equal(new[] { "5h", "weekly" }, group.Buckets.Select(bucket => bucket.Window).OrderBy(window => window).ToArray()));
        Assert.All(snapshot.Groups.SelectMany(group => group.Buckets), bucket => Assert.NotNull(bucket.ResetTime));
    }

    [Fact]
    public void RejectsFailedOrUnrecognizedResponse()
    {
        Assert.Throws<InvalidDataException>(() => AntigravityQuota.Parse("{\"status\":\"ERROR\"}"));
        Assert.Throws<InvalidDataException>(() => AntigravityQuota.Parse("{\"status\":\"SUCCESS\",\"command\":{\"name\":\"usage\",\"data\":{\"groups\":[]}}}"));
    }
}
