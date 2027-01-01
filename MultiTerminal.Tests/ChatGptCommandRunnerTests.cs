using System.Text.Json;
using MultiTerminal.Conversation;
using MultiTerminal.Services;

namespace MultiTerminal.Tests;

public sealed class ChatGptCommandRunnerTests
{
    private static JsonElement Settings(bool enabled = false, string mode = "unelevated", bool extraWrite = false)
    {
        var fs = new Dictionary<string, object> { [":root"] = "read", [@"C:\Project"] = "write", [@"C:\Project\Originals"] = "read", ["glob_scan_max_depth"] = null };
        if (extraWrite) fs[@"C:\Other"] = "write";
        return JsonSerializer.SerializeToElement(new { config = new {
            windows = new { sandbox = mode }, default_permissions = ProjectFolderAccess.CodexProfile,
            permissions = new Dictionary<string, object> { [ProjectFolderAccess.CodexProfile] = new {
                filesystem = fs, network = new { enabled }, extends = (string)null, workspace_roots = (string)null, credentials = (string)null
            } }
        } });
    }
    private static readonly ProjectFolderAccess[] Folders = [new(@"C:\Project", true, ""), new(@"C:\Project\Originals", false, "")];

    [Fact]
    public void AcceptsOnlyExactProfileWithSandboxAndNoNetwork()
    {
        ChatGptCommandRunner.ValidateConfiguration(Settings(), Folders);
        Assert.Throws<InvalidOperationException>(() => ChatGptCommandRunner.ValidateConfiguration(Settings(enabled: true), Folders));
        Assert.Throws<InvalidOperationException>(() => ChatGptCommandRunner.ValidateConfiguration(Settings(mode: "disabled"), Folders));
        Assert.Throws<InvalidOperationException>(() => ChatGptCommandRunner.ValidateConfiguration(Settings(extraWrite: true), Folders));
        Assert.Throws<InvalidOperationException>(() => ChatGptCommandRunner.ValidateConfiguration(Settings(), []));
    }

    [Fact]
    public void ResultIncludesExitAndBothStreamsAndRejectsMalformedResponse()
    {
        var result = ChatGptCommandRunner.ParseResult(JsonSerializer.SerializeToElement(new { exitCode = 7, stdout = "out", stderr = "err" }));
        Assert.Equal(7, result.ExitCode);
        Assert.Equal("out", result.Output);
        Assert.Equal("err", result.Error);
        Assert.False(result.Truncated);
        Assert.Throws<InvalidOperationException>(() => ChatGptCommandRunner.ParseResult(JsonSerializer.SerializeToElement(new { stdout = "out" })));
    }
}
