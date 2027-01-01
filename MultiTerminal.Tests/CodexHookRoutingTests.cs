using System.Collections.Generic;
using System.Diagnostics;
using MultiTerminal.Conversation;

namespace MultiTerminal.Tests;

public class CodexHookRoutingTests
{
    [Fact]
    public void HookEnvironmentContainsOnlyExplicitRoutingIdentity()
    {
        var start = new ProcessStartInfo();
        start.Environment["MULTITERMINAL_LAUNCH_NONCE"] = "inherited-secret";
        start.Environment["MULTITERMINAL_PROJECT_ID"] = "stale-project";
        var identity = new Dictionary<string, string>
        {
            ["MULTITERMINAL_NAME"] = "registered-owner",
            ["MULTITERMINAL_DOC_ID"] = "0123456789abcdef0123456789abcdef",
            ["MULTITERMINAL_LAUNCH_NONCE"] = "secret",
            ["ARBITRARY_IDENTITY_FIELD"] = "must-not-be-forwarded"
        };
        start.Environment.Remove("ARBITRARY_IDENTITY_FIELD");

        CodexConversationClient.SetHookRoutingEnvironment(start, identity);

        Assert.Equal("registered-owner", start.Environment["MULTITERMINAL_NAME"]);
        Assert.Equal("0123456789abcdef0123456789abcdef", start.Environment["MULTITERMINAL_DOC_ID"]);
        Assert.False(start.Environment.ContainsKey("MULTITERMINAL_PROJECT_ID"));
        Assert.False(start.Environment.ContainsKey("MULTITERMINAL_LAUNCH_NONCE"));
        Assert.False(start.Environment.ContainsKey("ARBITRARY_IDENTITY_FIELD"));
        identity["MULTITERMINAL_PROJECT_ID"] = "project-id";
        CodexConversationClient.SetHookRoutingEnvironment(start, identity);
        Assert.Equal("project-id", start.Environment["MULTITERMINAL_PROJECT_ID"]);
    }
}
