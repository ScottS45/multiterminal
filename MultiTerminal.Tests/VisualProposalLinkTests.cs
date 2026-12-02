using MultiTerminal.FilePreviewPanel;
using MultiTerminal.MCPServer.Models;

namespace MultiTerminal.Tests;

public sealed class VisualProposalLinkTests
{
    [Fact]
    public void ReadsLocalAlternativesAndImagesFromPersistedTaskEvidence()
    {
        var task = new KanbanTask
        {
            ProjectId = "fixture",
            Description = "[Order entry](<designs/order entry.html>)",
            ImplementationSummary = """
                [Alternative](designs/alternative.htm "Alternative title")
                ![Screenshot](designs/current.png)
                [Repeated link](<designs/order entry.html>)
                [External website](https://example.invalid/design.html)
                [Script](javascript:preview.html)
                [PDF](designs/report.pdf)
                """
        };

        Assert.Equal(new[]
        {
            new VisualProposalLink("Order entry", "designs/order entry.html"),
            new VisualProposalLink("Alternative", "designs/alternative.htm"),
            new VisualProposalLink("Screenshot", "designs/current.png")
        }, VisualProposalLink.FromTask(task));
    }

    [Fact]
    public void TasksWithoutProjectsCannotOfferNativeArtifactLinks()
    {
        var task = new KanbanTask { Description = "[Layout](proposal.html)" };
        Assert.Empty(VisualProposalLink.FromTask(task));
    }
}

