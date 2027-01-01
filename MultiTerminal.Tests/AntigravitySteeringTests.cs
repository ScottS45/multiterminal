using System.Collections.Concurrent;
using System.Text.Json;
using MultiTerminal.Conversation;

namespace MultiTerminal.Tests;

public class AntigravitySteeringTests
{
    [Fact]
    public async Task SteerSignalsSubmissionBeforeProviderTurnCompletes()
    {
        string node = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
        string directory = Path.Combine(Path.GetTempPath(), "multiterminal-steer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "acp"), AgentScript);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            using var client = new AntigravityConversationClient(directory, executable: node);
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var submitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Notification += (method, _) => { if (method == "item/agentMessage/delta") first.TrySetResult(); };
            await client.OpenAsync(directory, null, null, [], false, timeout.Token);
            var primary = client.SendAsync("original", null, [], "turn-1", timeout.Token);
            await first.Task.WaitAsync(timeout.Token);
            var steer = client.SteerAsync("session-1", "delayed", [], () => submitted.TrySetResult());
            await submitted.Task.WaitAsync(timeout.Token);
            Assert.False(steer.IsCompleted);
            File.WriteAllText(Path.Combine(directory, "release"), "");
            await steer.WaitAsync(timeout.Token);
            Assert.Equal("end_turn", await primary.WaitAsync(timeout.Token));
        }
        finally
        {
            for (int attempt = 0; ; attempt++)
            {
                try { Directory.Delete(directory, true); break; }
                catch (IOException) when (attempt < 10) { await Task.Delay(100); }
            }
        }
    }

    [Fact]
    public async Task ConcurrentPromptKeepsOriginalStreamAndSession()
    {
        string node = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
        string directory = Path.Combine(Path.GetTempPath(), "multiterminal-steer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "acp"), AgentScript);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            using var client = new AntigravityConversationClient(directory, executable: node);
            var updates = new ConcurrentQueue<(string Turn, string Text)>();
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Notification += (method, data) =>
            {
                if (method != "item/agentMessage/delta") return;
                updates.Enqueue((data.GetProperty("itemId").GetString(), data.GetProperty("delta").GetString()));
                first.TrySetResult();
            };
            await client.OpenAsync(directory, null, null, [], false, timeout.Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.SteerAsync("session-1", "early", []));
            var primary = client.SendAsync("original", null, [], "turn-1", timeout.Token);
            await first.Task.WaitAsync(timeout.Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.SteerAsync("other", "wrong", []));
            await client.SteerAsync("session-1", "guidance", []).WaitAsync(timeout.Token);
            Assert.Equal("end_turn", await primary);
            Assert.Equal(new[] { ("turn-1-1", "before"), ("turn-1-1", "after") }, updates.ToArray());
            var requests = File.ReadAllLines(Path.Combine(directory, "messages.jsonl"))
                .Select(line => JsonDocument.Parse(line).RootElement.Clone())
                .Where(m => m.TryGetProperty("method", out var method) && method.GetString() == "session/prompt").ToArray();
            Assert.Equal(2, requests.Length);
            Assert.All(requests, m => Assert.Equal("session-1", m.GetProperty("params").GetProperty("sessionId").GetString()));
            Assert.Equal("guidance", requests[1].GetProperty("params").GetProperty("prompt")[0].GetProperty("text").GetString());
            await Assert.ThrowsAsync<InvalidOperationException>(() => client.SteerAsync("session-1", "late", []));
        }
        finally
        {
            for (int attempt = 0; ; attempt++)
            {
                try { Directory.Delete(directory, true); break; }
                catch (IOException) when (attempt < 10) { await Task.Delay(100); }
            }
        }
    }

    [Theory]
    [InlineData("reject")]
    [InlineData("cancel")]
    public async Task RejectedOrCancelledSteeringReportsFailure(string instruction)
    {
        string node = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
        string directory = Path.Combine(Path.GetTempPath(), "multiterminal-steer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "acp"), AgentScript);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            using var client = new AntigravityConversationClient(directory, executable: node);
            var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            client.Notification += (method, _) => { if (method == "item/agentMessage/delta") first.TrySetResult(); };
            await client.OpenAsync(directory, null, null, [], false, timeout.Token);
            var primary = client.SendAsync("original", null, [], "turn-1", timeout.Token);
            await first.Task.WaitAsync(timeout.Token);
            await Assert.ThrowsAnyAsync<Exception>(() => client.SteerAsync("session-1", instruction, []).WaitAsync(timeout.Token));
            Assert.Equal(instruction == "cancel" ? "cancelled" : "end_turn", await primary.WaitAsync(timeout.Token));
        }
        finally
        {
            for (int attempt = 0; ; attempt++)
            {
                try { Directory.Delete(directory, true); break; }
                catch (IOException) when (attempt < 10) { await Task.Delay(100); }
            }
        }
    }

    internal const string AgentScript = """
const fs = require('fs');
const readline = require('readline');
let first;
const send = x => process.stdout.write(JSON.stringify(x) + '\n');
const reply = (id, result) => send({jsonrpc:'2.0',id,result});
const chunk = text => send({jsonrpc:'2.0',method:'session/update',params:{sessionId:'session-1',update:{sessionUpdate:'agent_message_chunk',content:{type:'text',text}}}});
readline.createInterface({input:process.stdin}).on('line', line => {
  fs.appendFileSync('messages.jsonl', line + '\n');
  const m = JSON.parse(line);
  if (m.method === 'initialize') return reply(m.id, {protocolVersion:1,agentInfo:{name:'Antigravity ACP Server',version:'1.5.29'},agentCapabilities:{}});
  if (m.method === 'session/new') return reply(m.id, {sessionId:'session-1'});
  if (m.method === 'session/prompt' && !first) { first = m.id; return chunk('before'); }
  if (m.method === 'session/prompt') {
    reply(first, {stopReason:'end_turn'});
    const finish = () => {
      const text = m.params.prompt[0].text;
      if (text === 'reject' || text === 'delayed-reject') return send({jsonrpc:'2.0',id:m.id,error:{code:-32600,message:'rejected'}});
      if (text === 'cancel') return reply(m.id, {stopReason:'cancelled'});
      chunk('after'); reply(m.id, {stopReason:'end_turn'});
    };
    if (m.params.prompt[0].text === 'delayed' || m.params.prompt[0].text === 'delayed-reject') {
      const timer = setInterval(() => { if (fs.existsSync('release')) { clearInterval(timer); finish(); } }, 20);
    } else setTimeout(finish, 100);
  }
});
""";
}
