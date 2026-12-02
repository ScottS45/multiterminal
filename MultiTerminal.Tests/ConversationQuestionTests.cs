using System.Text.Json;
using MultiTerminal.Conversation;

namespace MultiTerminal.Tests;

public sealed class ConversationQuestionTests
{
    private const string Questions = """
        {"questions":[
            {"id":"kind","header":"Work","options":[{"label":"Continue"},{"label":"Pause"}]},
            {"id":"detail","header":"Detail","isOther":true,"options":[{"label":"Standard"}]},
            {"id":"note","header":"Note","options":null}
        ]}
        """;

    [Fact]
    public void ValidAnswersUseNativeIdsAndPreserveUserText()
    {
        using var parameters = JsonDocument.Parse(Questions);
        using var answers = JsonDocument.Parse("""
            {"kind":{"answers":["Continue"]},"detail":{"answers":["Custom value"]},"note":{"answers":["  Exact text  "]}}
            """);
        var response = ConversationDocument.ValidateQuestionAnswers(parameters.RootElement, answers.RootElement);
        var result = JsonSerializer.SerializeToElement(response);
        Assert.Equal("Continue", result.GetProperty("kind").GetProperty("answers")[0].GetString());
        Assert.Equal("Custom value", result.GetProperty("detail").GetProperty("answers")[0].GetString());
        Assert.Equal("  Exact text  ", result.GetProperty("note").GetProperty("answers")[0].GetString());
    }

    [Theory]
    [InlineData("""{"kind":{"answers":["Custom"]},"detail":{"answers":["Standard"]},"note":{"answers":["note"]}}""")]
    [InlineData("""{"kind":{"answers":["Continue"]},"detail":{"answers":["Standard"]}}""")]
    [InlineData("""{"kind":{"answers":["Continue"]},"detail":{"answers":["Standard"]},"note":{"answers":["  "]}}""")]
    [InlineData("""{"kind":{"answers":["Continue","Pause"]},"detail":{"answers":["Standard"]},"note":{"answers":["note"]}}""")]
    [InlineData("""{"kind":{"answers":["Continue"]},"detail":{"answers":["Standard"]},"note":{"answers":["note"]},"extra":{"answers":["extra"]}}""")]
    public void InvalidOrIncompleteAnswersAreRejected(string answer)
    {
        using var parameters = JsonDocument.Parse(Questions);
        using var answers = JsonDocument.Parse(answer);
        Assert.Throws<InvalidOperationException>(() =>
            ConversationDocument.ValidateQuestionAnswers(parameters.RootElement, answers.RootElement));
    }
}
