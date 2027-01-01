using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.Conversation;
using MultiTerminal.Models;
using Xunit;

namespace MultiTerminal.Tests
{
    public sealed class ChatGptConversationTests
    {
        [Fact]
        public async Task StreamingRequiresACompletedResponse()
        {
            var text = new StringBuilder();
            using var successful = new MemoryStream(Encoding.UTF8.GetBytes("data: {\"type\":\"response.output_text.delta\",\"delta\":\"hello\"}\n\ndata: {\"type\":\"response.completed\"}\n\n"));
            await ChatGptResponsesClient.ReadStreamAsync(successful, delta => text.Append(delta), CancellationToken.None);
            Assert.Equal("hello", text.ToString());
            using var incomplete = new MemoryStream(Encoding.UTF8.GetBytes("data: {\"type\":\"response.output_text.delta\",\"delta\":\"partial\"}\n\n"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => ChatGptResponsesClient.ReadStreamAsync(incomplete, null, CancellationToken.None));
        }

        [Fact]
        public void LinkedChatRetainsHistoryWithoutTakingTheCodexTaskLock()
        {
            string root = Path.Combine(Path.GetTempPath(), "mt_chatgpt_" + Guid.NewGuid().ToString("N"));
            var store = new ConversationStore(root);
            try
            {
                var codex = new ConversationSession { ProjectId = "project", TaskId = "card", Provider = "codex" };
                var chat = new ConversationSession { ProjectId = "project", LinkedTaskId = "card", Provider = "chatgpt" };
                chat.Messages.Add(new ConversationMessage { Role = "assistant", Text = "Review result" });
                store.Save(codex);
                store.Save(chat);
                var codexLocks = store.AcquireOwnership(codex);
                var chatLocks = store.AcquireOwnership(chat);
                try
                {
                    Assert.Equal("card", store.LoadMetadata(chat.Id, "project").LinkedTaskId);
                    Assert.Equal("Review result", Assert.Single(store.Load(chat.Id, "project").Messages).Text);
                    Assert.Equal(TerminalKind.ChatGpt, TerminalKindHelper.ParseOrDefault("chatgpt"));
                    Assert.Throws<InvalidOperationException>(() => store.AcquireOwnership(new ConversationSession { ProjectId = "project", TaskId = "card" }));
                }
                finally
                {
                    foreach (var handle in chatLocks) handle.Dispose();
                    foreach (var handle in codexLocks) handle.Dispose();
                }
            }
            finally { Directory.Delete(root, true); }
        }
    }
}
