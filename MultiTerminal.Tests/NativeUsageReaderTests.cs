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
        public void UsageActivityDeduplicatesAndInvalidatesAfterAppend()
        {
            string dir = Path.Combine(Path.GetTempPath(), "mt_usage_activity_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string id = Guid.NewGuid().ToString("D");
            string path = Path.Combine(dir, "rollout-fixture.jsonl");
            string Json(object item) => JsonSerializer.Serialize(item);
            string Call(string call) => Json(new { type = "response_item", payload = new { type = "function_call", call_id = call, name = "wait", arguments = "{\"cell_id\":\"fixture\"}" } });
            string Return(string call, string text) => Json(new { type = "response_item", payload = new { type = "function_call_output", call_id = call, output = text } });
            try
            {
                const string pending = "Script running with cell ID fixture";
                File.WriteAllLines(path, new[]
                {
                    Json(new { type = "session_meta", payload = new { id } }),
                    Call("one"), Return("one", pending), Call("two"), Return("two", pending),
                    Call("three"), Return("three", "Script completed ✓"),
                    Json(new { type = "event_msg", payload = new { type = "item_completed", thread_id = id, item = new { type = "ContextCompaction", id = "compaction" } } }),
                    Json(new { type = "event_msg", payload = new { type = "task_complete", turn_id = "turn", duration_ms = 160 } })
                });
                var before = NativeUsageReader.Read(id, new[] { dir });
                var activity = Assert.Single(before.Threads).Activity;
                Assert.Equal((3, 3, 2), (activity.ToolCalls, activity.ToolReturns, activity.RepeatedCalls));
                Assert.Equal((1, 1, 1), (activity.UnchangedWaits, activity.ProgressWaits, activity.CompletedWaits));
                Assert.Equal((1, 1, 160L), (activity.Compactions, activity.CompletedTurns, activity.CompletedTurnMs));
                Assert.Equal(path, activity.Largest[0].Path);
                Assert.Same(before, NativeUsageReader.Read(id, new[] { dir }, previous: before));

                File.AppendAllLines(path, new[] { Call("four"), Return("four", "Script completed") });
                var after = NativeUsageReader.Read(id, new[] { dir }, previous: before);
                Assert.NotSame(before, after);
                Assert.Equal(4, Assert.Single(after.Threads).Activity.ToolCalls);
                File.Delete(path);
                Assert.False(NativeUsageReader.Read(id, new[] { dir }, previous: after).RootFound);
            }
            finally { Directory.Delete(dir, true); }
        }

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

        [Fact]
        public void AuditKeepsExplicitTierAndExcludesCopiedAndConflictingOwnership()
        {
            string directory = Path.Combine(Path.GetTempPath(), "mt_usage_audit_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string lead = Guid.NewGuid().ToString("D"), fork = Guid.NewGuid().ToString("D"), review = Guid.NewGuid().ToString("D");
            const string time = "2026-12-02T00:00:00Z";
            object Receipt(string id, string owner, int count, string at = time) => new
            {
                timestamp = at, type = "token_usage_record",
                payload = new { thread_id = owner, turn_id = "turn", root_turn_id = "root-turn", response_id = id,
                    usage = new { input_tokens = count, cached_input_tokens = 2, output_tokens = 4, reasoning_output_tokens = 1 } },
            };
            object Counter(int total) => new { timestamp = time, type = "event_msg", payload = new { type = "token_count", info = new
            {
                total_token_usage = new { input_tokens = total, cached_input_tokens = 2, output_tokens = 4, reasoning_output_tokens = 1 },
                last_token_usage = new { input_tokens = 6, cached_input_tokens = 2, output_tokens = 4, reasoning_output_tokens = 1 },
            } } };
            void Write(string path, params object[] rows) => File.WriteAllLines(Path.Combine(directory, $"rollout-{path}.jsonl"),
                rows.Select(row => JsonSerializer.Serialize(row)));
            try
            {
                var leadHead = new { type = "session_meta", payload = new { id = lead, timestamp = time } };
                Write("1", leadHead, new { timestamp = time, type = "event_msg", payload = new
                {
                    type = "thread_settings_applied", thread_id = lead, thread_settings = new { model = "lead", service_tier = "priority" },
                } }, Receipt("repeat", lead, 6), Receipt("repeat", lead, 7, "2026-12-02T00:00:01Z"),
                    Receipt("conflict", lead, 8), Receipt("future", lead, 99, "2026-12-03T00:00:01Z"), Counter(6), Counter(12));
                Write("2", leadHead, Receipt("repeat", lead, 6), Counter(6), Counter(12), Receipt("split", lead, 9));
                Write("3", new { type = "session_meta", payload = new { id = fork, forked_from_id = lead, timestamp = time } },
                    Receipt("repeat", lead, 7), Receipt("conflict", fork, 8), Receipt("fork-only", fork, 11));
                Write("4", new { type = "session_meta", payload = new { id = review, parent_thread_id = lead, thread_source = "guardian_review", timestamp = time } },
                    new { timestamp = time, type = "event_msg", payload = new { type = "item_completed", thread_id = review, turn_id = "turn", item = new
                    {
                        type = "UserMessage", id = "approval-request", content = new[] { new { text = "{\"tool\":\"exec_command\",\"command\":[\"example\"]}" } },
                    } } },
                    Receipt("review-only", review, 10));

                var result = NativeUsageReader.ReadAudit(new[] { directory }, DateTimeOffset.Parse("2026-12-02T00:00:02Z"));
                Assert.Equal(4, result.Receipts.Length);
                Assert.Equal(1, result.ConflictingOwners);
                Assert.Equal(1, result.Corrections);
                var corrected = Assert.Single(result.Receipts, receipt => receipt.Response == "repeat");
                Assert.Equal((7, "priority", "root-turn"), ((int)corrected.Usage.Input, corrected.Tier, corrected.RootTurn));
                Assert.Null(Assert.Single(result.Receipts, receipt => receipt.Response == "split").Tier);
                Assert.Equal(1, Assert.Single(result.Threads, row => row.Id == fork).Inherited);
                Assert.Equal(2, result.Counters.Length);
                Assert.Equal("Shell command", Assert.Single(result.ReviewOperations).Operation);
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void AuditRecognizesConfirmedBoardUpdatesInTheirOwnedTurns()
        {
            string directory = Path.Combine(Path.GetTempPath(), "mt_usage_board_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            string lead = Guid.NewGuid().ToString("D");
            const string time = "2026-12-08T11:00:00Z";
            object BoardUpdate(string id, string tool, string taskId, string message, string status = null,
                bool error = false, string owner = null) => new
            {
                timestamp = time, type = "event_msg", payload = new
                {
                    type = "item_completed", thread_id = owner ?? lead, turn_id = "turn", item = new
                    {
                        type = "McpToolCall", id, tool, server = "multiterminal", status = "completed",
                        arguments = new { taskId, status, projectId = "project" },
                        result = new { isError = error, content = new[] { new { text = message } } },
                    },
                },
            };
            try
            {
                File.WriteAllLines(Path.Combine(directory, "rollout-board.jsonl"), new[]
                {
                    (object)new { type = "session_meta", payload = new { id = lead, timestamp = time } },
                    BoardUpdate("summary", "update_task_summary", "first", "✅ Summary/results updated for task first"),
                    BoardUpdate("continuation", "update_task_continuation", "first", "✅ Continuation notes updated for task first"),
                    BoardUpdate("resume", "update_task_status", "second", "✅ Task second status updated to: in_progress", "in_progress"),
                    BoardUpdate("activate", "set_task_active", "second", "✅ Task second set as active.\nAuto-paused 1 task(s): example"),
                    BoardUpdate("failed", "update_task_summary", "third", "✅ Summary/results updated for task third", error: true),
                    BoardUpdate("partial", "update_task_summary", "thir", "✅ Summary/results updated for task third"),
                    BoardUpdate("foreign", "update_task_summary", "third", "✅ Summary/results updated for task third", owner: Guid.NewGuid().ToString("D")),
                    BoardUpdate("todo", "update_task_status", "third", "✅ Task third status updated to: todo", "todo"),
                }.Select(row => JsonSerializer.Serialize(row)));
                var snapshot = NativeUsageReader.ReadAudit(new[] { directory }, DateTimeOffset.Parse(time));
                Assert.Equal(4, snapshot.TaskLinks.Length);
                Assert.All(snapshot.TaskLinks, link => Assert.Equal((lead, "turn", "project"), (link.Thread, link.Turn, link.Project)));
                Assert.Equal(new[] { "first", "second" }, snapshot.TaskLinks.Select(link => link.Task).Distinct().OrderBy(id => id));
            }
            finally { Directory.Delete(directory, true); }
        }
    }
}
