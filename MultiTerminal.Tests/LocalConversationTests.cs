using System;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.Conversation;
using MultiTerminal.Models;
using Xunit;

namespace MultiTerminal.Tests
{
    public sealed class LocalConversationTests
    {
        [Fact]
        public async Task LocalBridgeRejectsUnknownRootsAndRespectsCancellation()
        {
            using var client = new ConversationDocument.LocalClient();
            var request = new { folder = Path.GetTempPath(), text = "test" };
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => client.SendAsync(request, CancellationToken.None));
            Assert.StartsWith("Local AI invalid.", error.Message);
            Assert.Contains("registered Local AI project", error.Message);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.SendAsync(request, new CancellationToken(true)));
        }

        [Fact]
        public void LocalReceiptShowsActualModelAndFallbackWithoutInferringCacheReuse()
        {
            var receipt = JsonSerializer.SerializeToElement(new {
                role = "deep", provider = "ollama", model = "qwen3.8:27b", think = false,
                fallback = "MemoryError", queue_ms = 0, model_load_ms = 12.5, job_id = "receipt"
            });

            string display = ConversationDocument.LocalClient.FormatLocalReceipt(receipt);
            Assert.Equal("Local advisory | deep | ollama | qwen3.8:27b | Thinking off | Fallback: MemoryError | Queue 0 ms | Load 12.5 ms | receipt", display);
            var actual = JsonSerializer.SerializeToElement(new {
                actual_worker = "local-primary", actual_engine = "tandem", actual_model = "qwen4:35b-a3b-q4_K_M",
                actual_think = true, provider = "ollama", model = "other", think = false, warm = true, num_predict = 1024, resources_start = new { gpu_name = "RTX fixture", ram_free_mib = 40000, vram_free_mib = 11000 }
            });
            Assert.Equal("Local advisory | local-primary | tandem | qwen4:35b-a3b-q4_K_M | RTX fixture | RAM free at start 40000 MiB | VRAM free at start 11000 MiB | Output budget 1024 tokens | Thinking on | Resident model reused",
                ConversationDocument.LocalClient.FormatLocalReceipt(actual));
        }

        [Fact]
        public void SelectorEvidenceRequiresExplicitRequestAndConsistentResult()
        {
            var request = JsonSerializer.SerializeToElement(new { text = "/agent --test choose_tool" });
            string hash = new string('a', 64);
            JsonElement Result(string status, int passed) => JsonSerializer.SerializeToElement(new {
                status, tool_step = new { tool = "choose_tool_regression", model_selected = false },
                verification = new { passed, total = 7, source_sha256 = hash }
            });
            Assert.Contains("passed | 7/7", ConversationDocument.LocalClient.FormatSelectorRegression(Result("passed", 7), request));
            Assert.Contains(hash, ConversationDocument.LocalClient.FormatSelectorRegression(Result("failed", 6), request));
            Assert.Null(ConversationDocument.LocalClient.FormatSelectorRegression(Result("failed", 7), request));
            Assert.Null(ConversationDocument.LocalClient.FormatSelectorRegression(Result("invalid", 0), request));
            Assert.Null(ConversationDocument.LocalClient.FormatSelectorRegression(Result("passed", 7), JsonSerializer.SerializeToElement(new { text = "other" })));
        }

        [Fact]
        public void LinkedChatRetainsHistoryWithoutTakingTheCodexTaskLock()
        {
            string root = Path.Combine(Path.GetTempPath(), "mt_chatgpt_" + Guid.NewGuid().ToString("N"));
            var store = new ConversationStore(root);
            try
            {
                var codex = new ConversationSession { ProjectId = "project", TaskId = "card", Provider = "codex" };
                var chat = new ConversationSession { ProjectId = "project", LinkedTaskId = "card", Provider = "local" };
                chat.Messages.Add(new ConversationMessage { Role = "assistant", Text = "Review result" });
                store.Save(codex);
                store.Save(chat);
                var codexLocks = store.AcquireOwnership(codex);
                var chatLocks = store.AcquireOwnership(chat);
                try
                {
                    Assert.Equal("card", store.LoadMetadata(chat.Id, "project").LinkedTaskId);
                    Assert.Equal("Review result", Assert.Single(store.Load(chat.Id, "project").Messages).Text);
                    Assert.Equal(TerminalKind.Local, TerminalKindHelper.ParseOrDefault("local"));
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
