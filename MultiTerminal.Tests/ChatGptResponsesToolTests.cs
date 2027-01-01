using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using MultiTerminal.Conversation;
using MultiTerminal.Services;

namespace MultiTerminal.Tests;

public sealed class ChatGptResponsesToolTests
{
    [Fact]
    public async Task SendsAllFunctionResultsAndRetainsOutputForStatelessFollowup()
    {
        using var handler = new FakeHandler();
        handler.Responses.Enqueue("data: {\"type\":\"response.completed\",\"response\":{\"output\":[{\"type\":\"reasoning\",\"id\":\"r1\"},{\"type\":\"function_call\",\"namespace\":\"multiterminal\",\"call_id\":\"c1\",\"name\":\"read\",\"arguments\":\"{}\"},{\"type\":\"function_call\",\"namespace\":\"multiterminal\",\"call_id\":\"c2\",\"name\":\"bad\",\"arguments\":\"{}\"}]}}\n\n");
        handler.Responses.Enqueue("data: {\"type\":\"response.output_text.delta\",\"delta\":\"done\"}\n\ndata: {\"type\":\"response.completed\",\"response\":{\"output\":[]}}\n\n");
        using var http = new HttpClient(handler);
        var client = new ChatGptResponsesClient(_ => Task.FromResult("token"), http);
        var text = new StringBuilder();
        await client.StreamWithToolsAsync("model", new[] { new { role = "user", content = "hello" } }, "instructions", new object[] { new { type = "function", name = "read" } },
            (name, args, ct) => name == "bad" ? throw new InvalidOperationException("denied") : Task.FromResult("file"), delta => text.Append(delta));
        Assert.Equal("done", text.ToString());
        Assert.Equal(2, handler.Requests.Count);
        using var document = JsonDocument.Parse(handler.Requests[1]);
        var root = document.RootElement;
        Assert.False(root.GetProperty("store").GetBoolean());
        var namespaceTool = Assert.Single(root.GetProperty("tools").EnumerateArray());
        Assert.Equal("namespace", namespaceTool.GetProperty("type").GetString());
        Assert.Equal("multiterminal", namespaceTool.GetProperty("name").GetString());
        Assert.Equal("read", Assert.Single(namespaceTool.GetProperty("tools").EnumerateArray()).GetProperty("name").GetString());
        var items = root.GetProperty("input");
        Assert.Equal("reasoning", items[1].GetProperty("type").GetString());
        Assert.Equal("c1", items[4].GetProperty("call_id").GetString());
        Assert.Equal("file", items[4].GetProperty("output").GetString());
        Assert.Equal("c2", items[5].GetProperty("call_id").GetString());
        Assert.Contains("denied", items[5].GetProperty("output").GetString());
    }

    [Fact]
    public async Task CancellationStopsBeforeToolExecution()
    {
        using var handler = new FakeHandler();
        handler.Responses.Enqueue("data: {\"type\":\"response.completed\",\"response\":{\"output\":[{\"type\":\"function_call\",\"namespace\":\"multiterminal\",\"call_id\":\"c1\",\"name\":\"read\",\"arguments\":\"{}\"}]}}\n\n");
        using var cancel = new CancellationTokenSource();
        using var http = new HttpClient(handler);
        var client = new ChatGptResponsesClient(_ => Task.FromResult("token"), http);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.StreamWithToolsAsync("m", "hello", "", new object[] { new { type = "function", name = "read" } },
            (name, args, ct) => { cancel.Cancel(); ct.ThrowIfCancellationRequested(); return Task.FromResult(""); }, null, cancel.Token));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task UnknownNamespaceCannotInvokeLocalTool()
    {
        using var handler = new FakeHandler();
        handler.Responses.Enqueue("data: {\"type\":\"response.completed\",\"response\":{\"output\":[{\"type\":\"function_call\",\"namespace\":\"other\",\"call_id\":\"c1\",\"name\":\"read\",\"arguments\":\"{}\"}]}}\n\n");
        handler.Responses.Enqueue("data: {\"type\":\"response.completed\",\"response\":{\"output\":[]}}\n\n");
        using var http = new HttpClient(handler);
        var client = new ChatGptResponsesClient(_ => Task.FromResult("token"), http);
        bool invoked = false;
        await client.StreamWithToolsAsync("m", "hello", "", new object[] { new { type = "function", name = "read" } },
            (name, args, ct) => { invoked = true; return Task.FromResult(""); }, null);
        Assert.False(invoked);
        using var followup = JsonDocument.Parse(handler.Requests[1]);
        Assert.Contains("Unknown tool namespace", followup.RootElement.GetProperty("input")[2].GetProperty("output").GetString());
    }

    [Fact]
    public async Task ResponsesRoundTripExecutesActualProjectFileRead()
    {
        string root = Path.Combine(Path.GetTempPath(), "chatgpt-responses-" + Guid.NewGuid().ToString("N"));
        string workspace = Directory.CreateDirectory(Path.Combine(root, "workspace")).FullName;
        string project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        string readOnly = Directory.CreateDirectory(Path.Combine(root, "evidence")).FullName;
        string file = Path.Combine(readOnly, "fixture.txt");
        await File.WriteAllTextAsync(file, "fixture evidence");
        var folders = new[] { new ProjectFolderAccess(workspace, true, ""), new ProjectFolderAccess(readOnly, false, "") };
        try
        {
            using var handler = new FakeHandler();
            string arguments = JsonSerializer.Serialize(new { path = file });
            string call = JsonSerializer.Serialize(new { type = "response.completed", response = new { output = new[] {
                new { type = "function_call", @namespace = "multiterminal", call_id = "file-call", name = "read_project_file", arguments }
            } } });
            handler.Responses.Enqueue("data: " + call + "\n\n");
            handler.Responses.Enqueue("data: {\"type\":\"response.output_text.delta\",\"delta\":\"file reviewed\"}\n\ndata: {\"type\":\"response.completed\",\"response\":{\"output\":[]}}\n\n");
            using var http = new HttpClient(handler);
            var client = new ChatGptResponsesClient(_ => Task.FromResult("token"), http);
            var text = new StringBuilder();
            await client.StreamWithToolsAsync("model", "Read the file", "", ChatGptProjectFiles.Schemas,
                async (name, args, token) =>
                {
                    using var parsed = JsonDocument.Parse(args);
                    return await ChatGptProjectFiles.ExecuteAsync(name, parsed.RootElement, project, workspace, folders, token);
                }, delta => text.Append(delta));
            Assert.Equal("file reviewed", text.ToString());
            Assert.Equal(2, handler.Requests.Count);
            using var followup = JsonDocument.Parse(handler.Requests[1]);
            var result = followup.RootElement.GetProperty("input")[2];
            Assert.Equal("function_call_output", result.GetProperty("type").GetString());
            Assert.Equal("file-call", result.GetProperty("call_id").GetString());
            using var output = JsonDocument.Parse(result.GetProperty("output").GetString());
            Assert.Equal(file, output.RootElement.GetProperty("path").GetString());
            Assert.Equal("fixture evidence", output.RootElement.GetProperty("content").GetString());
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class FakeHandler : HttpMessageHandler
    {
        public Queue<string> Responses { get; } = new();
        public List<string> Requests { get; } = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Responses.Dequeue(), Encoding.UTF8, "text/event-stream") };
        }
    }
}
