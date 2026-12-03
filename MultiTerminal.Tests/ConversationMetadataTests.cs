using System;
using System.IO;
using MultiTerminal.Conversation;
using Xunit;

namespace MultiTerminal.Tests
{
    public sealed class ConversationMetadataTests
    {
        [Fact]
        public void ChooserReadsMetadataAndOpenReadsAuthoritativeHistory()
        {
            string root = Path.Combine(Path.GetTempPath(), "mt_metadata_" + Guid.NewGuid().ToString("N"));
            var store = new ConversationStore(root);
            try
            {
                var saved = new ConversationSession { ProjectId = "fixture", Title = "Original", TaskId = "task", WorkingDirectory = root };
                saved.Messages.Add(new ConversationMessage { Role = "user", Text = new string('z', 300_000) });
                saved.TokenUsage["fixture"] = System.Text.Json.JsonSerializer.SerializeToElement(new { modelContextWindow = 100 });
                store.Save(saved);
                var entry = Assert.Single(store.ListMetadata("fixture"));
                Assert.Empty(entry.Messages);
                Assert.Single(entry.TokenUsage);
                Assert.Equal("task", entry.TaskId);
                Assert.Equal(root, store.LoadMetadata(saved.Id, "fixture").WorkingDirectory);
                Assert.Throws<InvalidOperationException>(() => store.LoadMetadata(saved.Id, "other-project"));
                Assert.Empty(store.ListMetadata("other-project"));

                entry.Title = "Temporary UI label";
                Assert.Equal("Original", Assert.Single(new ConversationStore(root).ListMetadata("fixture")).Title);
                Assert.Equal(saved.Messages[0].Text, Assert.Single(store.Load(entry.Id, "fixture").Messages).Text);

                saved.Title = "Saved elsewhere";
                new ConversationStore(root).Save(saved);
                Assert.Equal(saved.Title, Assert.Single(store.ListMetadata("fixture")).Title);
                File.Delete(Path.Combine(root, saved.Id + ".json"));
                Assert.Empty(store.ListMetadata("fixture"));
            }
            finally { Directory.Delete(root, true); }
        }
    }
}
