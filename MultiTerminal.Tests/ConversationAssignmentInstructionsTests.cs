using System.Reflection;
using MultiTerminal.Conversation;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Models;
using MultiTerminal.Services;
using MultiTerminal.Terminal;

namespace MultiTerminal.Tests;

public sealed class ConversationAssignmentInstructionsTests
{
    [Fact]
    public void AssignedTurnAndProfileGuidanceAgreeOnBoardLifecycle()
    {
        const string message = "Continue the assignment.";
        Assert.Equal(message, ConversationDocument.WithTaskCloseout(message, null));

        string assigned = ConversationDocument.WithTaskCloseout(message, "task-1");
        Assert.StartsWith(message + "\n\nTask Board guidance for card task-1.", assigned);
        Assert.Contains(CodexPromptService.TaskLifecycleGuidance, assigned);
        Assert.Contains(CodexPromptService.TaskLifecycleGuidance, CodexPromptService.BoardGuidance);
        Assert.Contains(CodexPromptService.TaskLifecycleGuidance, CodexPromptService.TaskCleanupGuidance);
        Assert.Contains("Retain your claim across turns", assigned);
        Assert.Contains("status paused to retain ownership", assigned);
        Assert.Contains("Resume with set_task_active", assigned);
        Assert.Contains("Return an unfinished card to To Do only when genuinely releasing it", assigned);
        Assert.Contains("Update checklist items only for real changes", assigned);
        Assert.Contains("verify the requested output against its sources and criteria", assigned);
        Assert.Contains("Keep required measurement and other outstanding requirements visible", assigned);
        Assert.Contains("requirementsVerified true, the current owner and fresh expectedUpdatedAt", assigned);
    }

    [Fact]
    public async Task RenderedInstructionsIncludeFocusedHandoffAndRetainRoleBoundaries()
    {
        string state = Path.Combine(Path.GetTempPath(), "mt-assignment-instructions-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(state);
        string previous = Environment.GetEnvironmentVariable("MULTITERMINAL_CODEX_STATE");
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = new Thread(() =>
        {
            try
            {
                Environment.SetEnvironmentVariable("MULTITERMINAL_CODEX_STATE", state);
                using var broker = new MessageBroker();
                var project = Project.Create("Fixture", state);
                using var view = new ConversationDocument(broker, project, TerminalKind.Codex);
                var method = typeof(ConversationDocument).GetMethod("Instructions", BindingFlags.Instance | BindingFlags.NonPublic);
                string Render(bool native) => (string)method.Invoke(view, new object[] { Array.Empty<ProjectFolderAccess>(), native });
                string native = Render(true);
                string other = Render(false);
                string capture = Environment.GetEnvironmentVariable("MT_PROMPT_CAPTURE");
                if (!string.IsNullOrEmpty(capture))
                {
                    File.WriteAllText(capture + "-native.txt", native);
                    File.WriteAllText(capture + "-managed.txt", other);
                }
                foreach (string prompt in new[] { native, other })
                {
                    Assert.Contains("Proactive delegation is a lead responsibility", prompt);
                    Assert.Contains("dispatch eligible helpers early", prompt);
                    Assert.Contains("Reconsider as new work becomes ready", prompt);
                    Assert.Contains("low reasoning effort where suitable, including eligible Luna and Gemini", prompt);
                    Assert.Contains("Gemini for everyday guided coding, debugging, testing, research, analysis and verification", prompt);
                    Assert.Contains("before seeing the lead's proposal", prompt);
                    Assert.Contains("Compare correctness, simplicity, maintainability, efficiency, implementation effort and architectural fit", prompt);
                    Assert.Contains("consider assigning its implementation to Gemini", prompt);
                    Assert.Contains("preserving justified safeguards", prompt);
                    Assert.Contains("project eligibility, tools and verification", prompt);
                    Assert.Contains("native collaboration for bounded in-session work where available", prompt);
                    Assert.Contains("managed delegation for eligible cross-provider work", prompt);
                    Assert.Contains("existing detached receipt route", prompt);
                    Assert.Contains("sequence dependencies", prompt);
                    Assert.Contains("verified findings and evidence pointers", prompt);
                    Assert.Contains("changed files, checks, evidence and uncertainty", prompt);
                    Assert.Contains("Work only within the user's task authorization", prompt);
                    Assert.Contains("scope, approval and write boundaries", prompt);
                    Assert.Contains("evaluate results against acceptance criteria and verify integration", prompt);
                    Assert.Contains("get_team_roster", prompt);
                    Assert.Contains("Check project data-sharing authorization", prompt);
                    Assert.Contains("leave the lead's proposed solution out of the card", prompt);
                    Assert.Contains(@"C:\Sample\AI Tools\policies\ASSIGNMENT-COMPLETION.md", prompt);
                    Assert.Contains(CodexPromptService.HiddenDesktopTestingGuidance, prompt);
                    Assert.Equal(1, prompt.Split("Request results, changed files, checks, evidence and uncertainty.").Length - 1);
                }
                Assert.Contains("Select an available mt_* role by fit", native);
                Assert.Contains("fork_turns=\"none\"", native);
                Assert.DoesNotContain("fork_turns=\"none\"", other);
                Assert.DoesNotContain("Select an available mt_* role by fit", other);
                result.SetResult();
            }
            catch (Exception error) { result.SetException(error); }
            finally { Environment.SetEnvironmentVariable("MULTITERMINAL_CODEX_STATE", previous); }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        await result.Task.WaitAsync(TimeSpan.FromSeconds(20));
        ui.Join();
    }
}
