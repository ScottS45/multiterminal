using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using MultiTerminal.Conversation;
using Xunit;

namespace MultiTerminal.Tests
{
    public sealed class NativeUsageReaderTests
    {
        [Fact]
        public void SeparatesReviewAndDeduplicatesInheritedResponses()
        {
            string dir = Path.Combine(Path.GetTempPath(), "mt_usage_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string root = Guid.NewGuid().ToString("D"), child = Guid.NewGuid().ToString("D"), review = Guid.NewGuid().ToString("D"), fork = Guid.NewGuid().ToString("D"), unrelated = Guid.NewGuid().ToString("D");
            object Usage(string id, string owner, int input) => new { type = "token_usage_record", payload = new { thread_id = owner, response_id = id, usage = new { input_tokens = input, cached_input_tokens = 10, output_tokens = 5, reasoning_output_tokens = 1 } } };
            void Write(string id, object meta, params object[] rows) => File.WriteAllLines(Path.Combine(dir, "rollout-" + id + ".jsonl"), new[] { meta }.Concat(rows).Select(item => JsonSerializer.Serialize(item)));
            try
            {
                Write(root, new { type = "session_meta", payload = new { id = root, timestamp = "2026-01-01T00:00:00Z" } },
                    new { type = "event_msg", payload = new { type = "thread_settings_applied", thread_settings = new { model = "model-a", reasoning_effort = "medium", service_tier = "default" } } }, Usage("a", root, 100),
                    new { type = "event_msg", payload = new { type = "thread_settings_applied", thread_settings = new { service_tier = (string)null } } }, Usage("e", root, 20));
                File.WriteAllLines(Path.Combine(dir, "rollout-z-" + root + ".jsonl"), new[]
                {
                    JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = root, timestamp = "2026-01-02T00:00:00Z" } }),
                    JsonSerializer.Serialize(Usage("a", root, 100)), JsonSerializer.Serialize(Usage("split", root, 40))
                });
                Write(child, new { type = "session_meta", payload = new { id = child, timestamp = "2026-01-01T00:01:00Z", source = new { subagent = new { thread_spawn = new { parent_thread_id = root, agent_nickname = "Worker" } } } } },
                    Usage("a", root, 100), Usage("b", child, 50), Usage("b", child, 60), Usage(null, child, 50), Usage("unknown-owner", null, 50),
                    new { type = "token_usage_record", payload = new { thread_id = child, response_id = "invalid", usage = new { input_tokens = 12 } } });
                Write(review, new { type = "session_meta", payload = new { id = review, timestamp = "2026-01-01T00:02:00Z", parent_thread_id = root, thread_source = "guardian_review", source = new { subagent = new { other = "guardian" } } } },
                    new { type = "event_msg", payload = new { type = "token_count", info = new { total_token_usage = new { total_tokens = 9000 } } } }, Usage("c", review, 30));
                Write(fork, new { type = "session_meta", payload = new { id = fork, timestamp = "2026-01-01T00:03:00Z", forked_from_id = root } }, Usage("a", root, 100), Usage("d", fork, 40));
                Write(unrelated, new { type = "session_meta", payload = new { id = unrelated } }, Usage("unrelated", unrelated, 999));
                var snapshot = NativeUsageReader.Read(root, new[] { dir });
                Assert.True(snapshot.RootFound);
                Assert.Equal(4, snapshot.Threads.Count);
                var lead = Assert.Single(snapshot.Threads, x => x.Id == root);
                Assert.Equal((160L, 30L, 15L, 3L, 3), (lead.Input, lead.Cached, lead.Output, lead.Reasoning, lead.Responses));
                Assert.Null(lead.Tier);
                Assert.Equal(1, lead.Duplicates);
                Assert.Contains(lead.Groups, group => group.Tier == "default" && group.Input == 100);
                Assert.Contains(lead.Groups, group => group.Tier == null && group.Input == 20);
                Assert.Contains(lead.Groups, group => group.Tier == null && group.Input == 40);
                var helper = Assert.Single(snapshot.Threads, x => x.Id == child);
                Assert.Equal("subagent", helper.Kind);
                Assert.Equal((60L, 1, 1, 2), (helper.Input, helper.Inherited, helper.Duplicates, helper.MissingIds));
                Assert.Equal(1, helper.InvalidRecords);
                var guardian = Assert.Single(snapshot.Threads, x => x.Id == review);
                Assert.Equal("safety-review", guardian.Kind);
                Assert.Equal(30, guardian.Input);
                Assert.Equal(1, guardian.Responses);
                var forked = Assert.Single(snapshot.Threads, x => x.Id == fork);
                Assert.Equal("fork", forked.Kind);
                Assert.Equal((40L, 1, 1), (forked.Input, forked.Responses, forked.Inherited));
                Assert.Equal(4, NativeUsageReader.Read(root, new[] { dir }).Threads.Count);
            }
            finally { Directory.Delete(dir, true); }
        }
    }
}
