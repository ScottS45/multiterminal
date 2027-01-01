using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.IO;
using System.Threading.Tasks;
using MultiTerminal.MCPServer.Models;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Services;
using MultiTerminal.Conversation;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>
    /// Unit tests for <see cref="TaskService"/> (ticket e7e89f4b) — the Kanban-task cache/CRUD/write-path
    /// extracted from MessageBroker. The POINT of the decomposition is that this can now be tested in
    /// isolation: a real temp-SQLite <see cref="TaskDatabase"/> + a stub <see cref="ITaskServiceHost"/>, with
    /// no MessageBroker, no REST server, no UI. The stub records event raises so we can assert the write path
    /// broadcasts; everything else it no-ops (task CRUD on non-worktree paths doesn't touch those
    /// collaborators). Proves the single write path (clone→persist→swap, from 1df2a534) survived the move.
    /// </summary>
    public sealed class TaskServiceTests : IDisposable
    {
        private readonly string _dbPath;
        private readonly StubHost _host;
        private readonly TaskDatabase _db;
        private readonly TaskService _svc;

        public TaskServiceTests()
        {
            _dbPath = Path.Combine(Path.GetTempPath(), $"mt_ts_{Guid.NewGuid():N}.db");
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", _dbPath);
            _host = new StubHost();
            _db = new TaskDatabase();
            _svc = new TaskService(_db, _host);
        }

        public void Dispose()
        {
            _db.Dispose();
            SQLiteConnection.ClearAllPools();
            foreach (var f in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" })
            {
                if (File.Exists(f)) File.Delete(f);
            }
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", null);
            GC.SuppressFinalize(this);
        }

        [Fact]
        public void ClaimTask_WithDroppedCardRevision_RejectsChangesAndClaimsCurrentCard()
        {
            var id = _svc.CreateTask("task", "description", "user", projectId: "project").TaskId;
            var stale = _svc.GetTask(id).UpdatedAt;
            Assert.True(_svc.UpdateTaskAssignee(id, "profile").Success);
            var task = _svc.GetTask(id);

            var rejected = _svc.ClaimTask(id, "conversation", allowReassign: true,
                expectedProjectId: "project", expectedTodoRevision: stale);
            Assert.False(rejected.Success);
            Assert.Equal("profile", _svc.GetTask(id).Assignee);
            Assert.Equal("todo", _svc.GetTask(id).Status);

            var claimed = _svc.ClaimTask(id, "conversation", allowReassign: true,
                expectedProjectId: "project", expectedTodoRevision: task.UpdatedAt);
            Assert.True(claimed.Success, claimed.Error);
            Assert.Equal("conversation", _svc.GetTask(id).Assignee);
            Assert.Equal("active", _svc.GetTask(id).SubStatus);
            Assert.False(_svc.ClaimTask(id, "conversation", expectedTodoRevision: task.UpdatedAt).Success);
        }

        /// <summary>
        /// Regression for task 60665c6c. AppendChecklistItems rebuilds each item from a server-side
        /// whitelist; DependsOn/Gloss were missing from it, so a planning agent could write both,
        /// receive Success, and have both silently discarded — leaving the plan graph showing the
        /// appended work as unconstrained and unexplained. This is the RECOMMENDED write path
        /// (update_checklist is documented as deprecated), so it was the likely path in practice.
        /// </summary>
        [Fact]
        public void AppendChecklistItems_PreservesDependsOnAndGloss()
        {
            var id = _svc.CreateTask("t", "d", "diana").TaskId;

            var json = "[{\"item\":\"Extract TaskService\",\"status\":\"pending\"," +
                       "\"dependsOn\":[0,2]," +
                       "\"gloss\":{\"what\":\"Moves the code into its own file.\"," +
                       "\"why\":\"Gated on the inventory.\"," +
                       "\"without\":\"You find the coupling from compiler errors mid-move.\"}}]";

            var r = _svc.AppendChecklistItems(id, json);
            Assert.True(r.Success, r.Error);

            var appended = _svc.GetTask(id).GetChecklist().Last();
            Assert.Equal(new[] { 0, 2 }, appended.DependsOn);
            Assert.NotNull(appended.Gloss);
            Assert.Equal("Moves the code into its own file.", appended.Gloss.What);
            Assert.Equal("Gated on the inventory.", appended.Gloss.Why);
            Assert.Contains("compiler errors", appended.Gloss.Without, StringComparison.Ordinal);
        }

        [Fact]
        public void AppendChecklistItems_TreatsBlankGlossAsAbsent()
        {
            var id = _svc.CreateTask("t", "d", "diana").TaskId;

            var r = _svc.AppendChecklistItems(
                id,
                "[{\"item\":\"A\",\"gloss\":{\"what\":\"  \",\"why\":null,\"without\":\"\"}}]");
            Assert.True(r.Success, r.Error);

            // "nobody wrote an explanation" and "three empty strings" must not render differently.
            Assert.Null(_svc.GetTask(id).GetChecklist().Last().Gloss);
        }

        [Fact]
        public void AppendChecklistItems_DefaultsDependsOnToEmpty_NotNull()
        {
            var id = _svc.CreateTask("t", "d", "diana").TaskId;

            var r = _svc.AppendChecklistItems(id, "[{\"item\":\"A\"}]");
            Assert.True(r.Success, r.Error);

            // Empty means "no declared dependency" — the graph draws no edge for it. It must never
            // be null, or the builder's empty-list contract would depend on normalization order.
            var appended = _svc.GetTask(id).GetChecklist().Last();
            Assert.NotNull(appended.DependsOn);
            Assert.Empty(appended.DependsOn);
        }

        [Fact]
        public void CompletionTime_PersistsThroughEditsAndResetsWhenRecompleted()
        {
            var id = _svc.CreateTask("Completion", "project", "owner").TaskId;
            Assert.Null(_svc.GetTask(id).CompletedAt);
            Assert.True(_svc.UpdateTaskStatus(id, "done").Success);

            var firstCompletion = Assert.IsType<DateTime>(_svc.GetTask(id).CompletedAt);
            Assert.Equal(DateTimeKind.Utc, firstCompletion.Kind);
            Assert.Equal(firstCompletion, _db.GetTask(id).CompletedAt);
            Assert.True(_svc.UpdateTask(id, "Edited after completion", "project").Success);
            Assert.True(_svc.UpdateTaskStatus(id, "done").Success);
            Assert.Equal(firstCompletion, _svc.GetTask(id).CompletedAt);
            Assert.Equal(firstCompletion, _db.GetTask(id).CompletedAt);

            Assert.True(_svc.UpdateTaskStatus(id, "todo").Success);
            Assert.Null(_svc.GetTask(id).CompletedAt);
            Assert.Null(_db.GetTask(id).CompletedAt);
            Assert.True(_svc.UpdateTaskStatus(id, "done").Success);
            Assert.True(_svc.GetTask(id).CompletedAt > firstCompletion);
            Assert.Equal(_svc.GetTask(id).CompletedAt, _db.GetTask(id).CompletedAt);
        }

        [Fact]
        public void CompletionTime_MigrationUsesLatestRecordedTransition()
        {
            var recorded = new DateTime(2026, 11, 15, 12, 0, 0, DateTimeKind.Utc);
            var known = _svc.CreateTask("Known", null, "owner", status: "done").TaskId;
            var unknown = _svc.CreateTask("Unknown", null, "owner", status: "done").TaskId;
            var quick = _svc.CreateQuickTask("Quick", "owner").TaskId;

            foreach (var when in new[] { recorded.AddDays(-1), recorded })
                _db.SaveTaskSummary(new TaskSummary { TaskId = known, SummaryAt = when,
                    TriggeredBy = "status_change", PreviousStatus = "in_progress", NewStatus = "done" });

            using (var connection = MultiterminalDb.Open())
            using (var command = new SQLiteCommand(@"
                ALTER TABLE tasks DROP COLUMN completed_at;
                DELETE FROM schema_migrations WHERE name = 'MigrateAddTaskCompletionTime';", connection))
                command.ExecuteNonQuery();

            using var migrated = new TaskDatabase();
            Assert.Equal(recorded, migrated.GetTask(known).CompletedAt);
            Assert.Null(migrated.GetTask(unknown).CompletedAt);
            Assert.Equal(_svc.GetTask(quick).CreatedAt, migrated.GetTask(quick).CompletedAt);
        }

        [Theory]
        [InlineData(true, "done")]
        [InlineData(false, "in_progress")]
        public void FinishedConversation_SettlesOnlyItsScopedCards(bool completed, string checkedCardStatus)
        {
            string Claim(string title, string scope, string owner)
            {
                var id = _svc.CreateTask(title, "Description", owner, projectId: scope).TaskId;
                Assert.True(_svc.ClaimTask(id, owner, expectedProjectId: scope).Success);
                return id;
            }

            var checkedCard = Claim("Checked", "scope", "worker");
            var pendingCard = Claim("Pending", "scope", "worker");
            var emptyCard = Claim("No checklist", "scope", "worker");
            var otherOwner = Claim("Other owner", "scope", "other");
            var otherProject = Claim("Other project", "elsewhere", "worker");
            const string pending = "[{\"item\":\"Verify\",\"done\":false}]";
            Assert.True(_svc.UpdateTaskImplementationChecklist(checkedCard, "[{\"item\":\"Verify\",\"done\":true}]").Success);
            Assert.True(_svc.UpdateTaskImplementationChecklist(pendingCard, pending).Success);
            Assert.True(_svc.UpdateTaskContinuation(pendingCard, "Resume at verification", "worker").Success);

            Assert.Empty(_svc.SettleConversationTasks("scope", "worker", completed));
            Assert.Equal(checkedCardStatus, _db.GetTask(checkedCard).Status);
            var returned = _db.GetTask(pendingCard);
            Assert.Equal("in_progress", returned.Status);
            Assert.Equal("worker", returned.Assignee);
            if (!completed) Assert.Equal("paused", _db.GetTask(checkedCard).SubStatus);
            Assert.Equal(pending, returned.ImplementationChecklistJson);
            Assert.Equal("Resume at verification", returned.ContinuationNotes);
            Assert.Equal("in_progress", _db.GetTask(emptyCard).Status);
            Assert.Equal("in_progress", _db.GetTask(otherOwner).Status);
            Assert.Equal("in_progress", _db.GetTask(otherProject).Status);
            Assert.Empty(_svc.SettleConversationTasks("scope", "worker", completed));
        }

        [Fact]
        public void Completion_RejectsOutstandingImplementationChecklist()
        {
            var id = _svc.CreateTask("Completion", "project", "owner").TaskId;
            Assert.True(_svc.UpdateTaskImplementationChecklist(id,
                "[{\"item\":\"Verify\",\"done\":false}]").Success);
            var result = _svc.UpdateTaskStatus(id, "done");
            Assert.False(result.Success);
            Assert.NotEqual("done", _svc.GetTask(id).Status);
            Assert.True(_svc.UpdateTaskImplementationChecklist(id,
                "[{\"item\":\"Verify\",\"done\":true}]").Success);
            Assert.True(_svc.UpdateTaskStatus(id, "done").Success);
        }

        [Fact]
        public void StaleResponse_RequiresCurrentProjectOwnerAndRevisionAndDoesNotRepeat()
        {
            var id = _svc.CreateTask("stale", "description", "owner", projectId: "project").TaskId;
            var saved = _svc.GetTask(id).Clone();
            saved.Status = "in_progress";
            saved.SubStatus = "paused";
            saved.Assignee = "owner";
            saved.PausedAt = DateTime.UtcNow.AddDays(-10);
            saved.StaleLevel = 1;
            _db.SaveTask(saved, saved.UpdatedAt);
            var service = new TaskService(_db, _host);
            service.LoadPersistedTasks();
            var snapshot = service.GetTask(id);
            Assert.False(service.RespondToStale(id, "still_relevant", "User", "other", "owner", snapshot.UpdatedAt).Success);
            Assert.False(service.RespondToStale(id, "still_relevant", "User", "project", "owner", snapshot.UpdatedAt.AddTicks(-1)).Success);
            Assert.True(service.RespondToStale(id, "still_relevant", "User", "project", "owner", snapshot.UpdatedAt).Success);
            Assert.DoesNotContain(_db.GetStaleTasks(), task => task.Id == id);
            Assert.Equal("still_relevant", _db.GetTask(id).StaleResponse);
            Assert.True(service.VerifyCacheCoherency(0).Coherent);
        }

        [Fact]
        public void StaleContinue_RejectsStaleRevisionThenRetainsOwner()
        {
            var id = _svc.CreateTask("stale", "description", "owner", projectId: "project").TaskId;
            var saved = _svc.GetTask(id).Clone();
            saved.Status = "in_progress";
            saved.SubStatus = "paused";
            saved.Assignee = "owner";
            saved.PausedAt = DateTime.UtcNow.AddDays(-10);
            saved.StaleLevel = 1;
            _db.SaveTask(saved, saved.UpdatedAt);
            var service = new TaskService(_db, _host);
            service.LoadPersistedTasks();
            var snapshot = service.GetTask(id);
            Assert.False(service.RespondToStale(id, "continue", "User", "project", "owner", snapshot.UpdatedAt.AddTicks(-1)).Success);
            Assert.Equal("paused", _db.GetTask(id).SubStatus);
            Assert.True(service.RespondToStale(id, "continue", "User", "project", "owner", snapshot.UpdatedAt).Success);
            Assert.Equal("active", _db.GetTask(id).SubStatus);
            Assert.Equal("owner", _db.GetTask(id).Assignee);
            Assert.True(service.VerifyCacheCoherency(0).Coherent);
        }

        [Fact]
        public void CreateTask_PersistsAndCaches_AndBroadcasts()
        {
            var result = _svc.CreateTask("title", "desc", "diana");
            Assert.True(result.Success);

            // cached
            var cached = _svc.GetTask(result.TaskId);
            Assert.NotNull(cached);
            Assert.Equal("title", cached.Title);
            // persisted (fresh service over the SAME db sees it after LoadPersistedTasks)
            using var freshDb = new TaskDatabase();
            var fresh = new TaskService(freshDb, new StubHost());
            fresh.LoadPersistedTasks();
            Assert.NotNull(fresh.GetTask(result.TaskId));
            // write path broadcast fired
            Assert.True(_host.TasksUpdatedCount >= 1);
        }

        [Fact]
        public void UpdateTaskStatus_MovesThroughWritePath_CacheAndDbCoherent()
        {
            var id = _svc.CreateTask("t", "d", "diana").TaskId;
            var r = _svc.UpdateTaskStatus(id, "in_progress");
            Assert.True(r.Success);
            Assert.Equal("in_progress", _svc.GetTask(id).Status);
            // clone→persist→swap keeps cache ≡ DB
            Assert.True(_svc.VerifyCacheCoherency(0).Coherent);
        }

        [Fact]
        public void DeleteTask_RemovesFromCacheAndDb()
        {
            var id = _svc.CreateTask("t", "d", "diana").TaskId;
            Assert.NotNull(_svc.GetTask(id));

            var del = _svc.DeleteTask(id, "diana");
            Assert.True(del.Success);
            Assert.Null(_svc.GetTask(id));

            using var freshDb = new TaskDatabase();
            var fresh = new TaskService(freshDb, new StubHost());
            fresh.LoadPersistedTasks();
            Assert.Null(fresh.GetTask(id));  // gone from the DB too
        }

        [Fact]
        public void LoadPersistedTasks_PopulatesCacheFromDb()
        {
            var a = _svc.CreateTask("a", "d", "diana").TaskId;
            var b = _svc.CreateTask("b", "d", "diana").TaskId;

            // a brand-new service instance over the same DB starts empty until it loads
            using var freshDb = new TaskDatabase();
            var fresh = new TaskService(freshDb, new StubHost());
            Assert.Null(fresh.GetTask(a));
            fresh.LoadPersistedTasks();
            Assert.NotNull(fresh.GetTask(a));
            Assert.NotNull(fresh.GetTask(b));
        }

        [Fact]
        public void UpdateTaskPlan_Persists_AndCoherent()
        {
            var id = _svc.CreateTask("t", "d", "diana").TaskId;
            var r = _svc.UpdateTaskPlan(id, "## Plan\nstep 1", "diana");
            Assert.True(r.Success);
            Assert.Contains("step 1", _svc.GetTask(id).Plan);
            Assert.True(_svc.VerifyCacheCoherency(0).Coherent);
        }

        // ── 7c59c004 atomicity capstone ──────────────────────────────────────────────────────────────

        [Fact]
        public async System.Threading.Tasks.Task PerTaskLock_SerializesConcurrentDifferentFieldWrites_NoLostUpdate()
        {
            // The field-level lost update (item 2): two writers concurrently mutate DIFFERENT fields of the
            // SAME task. Each write-path cycle clones the cached task and SaveTask persists the FULL row, so
            // without the per-task lock a stale clone's full-row write clobbers the other writer's field and
            // the later swap loses it. With the lock the read-modify-write serializes, so the last write of
            // EACH field survives. Hammered to make the interleave overwhelmingly likely on the old path.
            var id = _svc.CreateTask("t", "d", "diana").TaskId;
            const int N = 300;

            var w1 = System.Threading.Tasks.Task.Run(() =>
            {
                for (int i = 0; i < N; i++) _svc.UpdateTaskPlan(id, "plan-" + i, "diana");
            });
            var w2 = System.Threading.Tasks.Task.Run(() =>
            {
                for (int i = 0; i < N; i++) _svc.UpdateTaskContinuation(id, "notes-" + i, "diana");
            });
            await System.Threading.Tasks.Task.WhenAll(w1, w2);

            var final = _svc.GetTask(id);
            Assert.Equal("plan-" + (N - 1), final.Plan);                 // writer 1's field not clobbered
            Assert.Equal("notes-" + (N - 1), final.ContinuationNotes);   // writer 2's field not clobbered
            Assert.True(_svc.VerifyCacheCoherency(0).Coherent);          // cache ≡ DB throughout
        }

        [Fact]
        public void SetTaskActiveTransactional_RollsBackPause_WhenActivationTargetNotInProgress()
        {
            // Item 0: the pause+activate must be atomic. Seed an active task A for an assignee and a target B
            // that is NOT in_progress, then drive the DB transaction directly: the activation UPDATE (guarded
            // on status='in_progress') affects 0 rows and throws, so the sibling-pause of A must ROLL BACK.
            // Fails safe (A stays active) instead of open (A paused with nothing active).
            _db.SaveTask(new KanbanTask { Id = "A", Title = "A", Status = "in_progress", Assignee = "diana", SubStatus = "active", CreatedAt = DateTime.UtcNow });
            _db.SaveTask(new KanbanTask { Id = "B", Title = "B", Status = "todo", Assignee = "diana", SubStatus = null, CreatedAt = DateTime.UtcNow });

            Assert.Throws<InvalidOperationException>(() => _db.SetTaskActiveTransactional("B", new List<string> { "A" }, DateTime.UtcNow));

            Assert.Equal("active", _db.GetTask("A").SubStatus);  // pause rolled back — A still active
            Assert.Equal("todo", _db.GetTask("B").Status);       // B untouched
        }

        [Fact]
        public void SetTaskActiveTransactional_PausesSiblingAndActivates_Atomically()
        {
            // Happy path: activating B atomically pauses the assignee's active sibling A and activates B.
            _db.SaveTask(new KanbanTask { Id = "A", Title = "A", Status = "in_progress", Assignee = "diana", SubStatus = "active", CreatedAt = DateTime.UtcNow });
            _db.SaveTask(new KanbanTask { Id = "B", Title = "B", Status = "in_progress", Assignee = "diana", SubStatus = "paused", CreatedAt = DateTime.UtcNow });

            var paused = _db.SetTaskActiveTransactional("B", new List<string> { "A" }, DateTime.UtcNow);

            Assert.Contains("A", paused);
            Assert.Equal("active", _db.GetTask("B").SubStatus);
            Assert.Equal("paused", _db.GetTask("A").SubStatus);
        }

        [Fact]
        public async System.Threading.Tasks.Task SetTaskActive_ConcurrentSameAssignee_KeepsSingleActive_UnderBothLocks()
        {
            // F-B (7c59c004): two concurrent SetTaskActive calls for the SAME assignee contend on the
            // per-assignee activation lock (outermost) AND the per-task locks (WithTaskLocks) — both tiers
            // held together. The single-active-per-assignee invariant must hold under the storm: exactly one
            // of {a,b} active and the other paused, never two active, never a lost pause. Also a deadlock
            // probe — if the assignee/task lock ordering were invertible this would hang.
            var a = _svc.CreateTask("A", "d", "diana").TaskId;
            var b = _svc.CreateTask("B", "d", "diana").TaskId;
            _svc.ClaimTask(a, "diana", null);
            _svc.ClaimTask(b, "diana", null);
            _svc.UpdateTaskStatus(a, "in_progress");
            _svc.UpdateTaskStatus(b, "in_progress");

            const int N = 150;
            var t1 = System.Threading.Tasks.Task.Run(() => { for (int i = 0; i < N; i++) _svc.SetTaskActive(a, "diana"); });
            var t2 = System.Threading.Tasks.Task.Run(() => { for (int i = 0; i < N; i++) _svc.SetTaskActive(b, "diana"); });
            await System.Threading.Tasks.Task.WhenAll(t1, t2);

            var finalA = _db.GetTask(a);
            var finalB = _db.GetTask(b);
            int activeCount = (finalA.SubStatus == "active" ? 1 : 0) + (finalB.SubStatus == "active" ? 1 : 0);
            Assert.Equal(1, activeCount);                        // never two active, never zero
            Assert.True(_svc.VerifyCacheCoherency(0).Coherent);  // cache ≡ DB after the storm
        }

        [Fact]
        public async System.Threading.Tasks.Task UpdateTaskStatusDone_ConcurrentSetTaskActive_NeverTwoActive()
        {
            // New-1 (7c59c004 F-B completion): UpdateTaskStatus marks the active task done OUTSIDE the assignee
            // lock, then auto-resumes the most-recent paused task UNDER the lock. A concurrent SetTaskActive for
            // the same assignee, interleaving between those two steps, could (pre-fix) leave TWO active tasks.
            // The under-lock "assignee already has an active task? → skip resume" guard must keep it to ≤1.
            // Repeated to make the narrow window likely.
            for (int trial = 0; trial < 25; trial++)
            {
                var a = _svc.CreateTask($"A{trial}", "d", "diana").TaskId;
                var b = _svc.CreateTask($"B{trial}", "d", "diana").TaskId;
                var c = _svc.CreateTask($"C{trial}", "d", "diana").TaskId;
                foreach (var id in new[] { a, b, c })
                {
                    _svc.ClaimTask(id, "diana", null);
                    _svc.UpdateTaskStatus(id, "in_progress");
                }
                // a active; b most-recent paused; c older paused.
                _svc.SetTaskActive(c, "diana");
                _svc.SetTaskActive(b, "diana");
                _svc.SetTaskActive(a, "diana");

                // Race: mark the active task done (auto-resumes b) vs activate c.
                var t1 = System.Threading.Tasks.Task.Run(() => _svc.UpdateTaskStatus(a, "done"));
                var t2 = System.Threading.Tasks.Task.Run(() => _svc.SetTaskActive(c, "diana"));
                await System.Threading.Tasks.Task.WhenAll(t1, t2);

                int activeForDiana = DbActiveCount("diana");
                Assert.True(activeForDiana <= 1, $"trial {trial}: {activeForDiana} active tasks for diana (expected ≤1)");
            }
            Assert.True(_svc.VerifyCacheCoherency(0).Coherent);
        }

        [Fact]
        public async System.Threading.Tasks.Task ClaimTask_ConcurrentSetTaskActive_KeepsSingleActive()
        {
            // 7c59c004 Codex class-close: ClaimTask's activation now routes through the SAME ActivateExclusively
            // primitive (under the per-assignee lock) as SetTaskActive, so a concurrent claim-activate + activate
            // for one assignee can't leave a durable two-active (the off-lock MakeTaskActive race Codex flagged).
            for (int trial = 0; trial < 20; trial++)
            {
                var a = _svc.CreateTask($"A{trial}", "d", "diana").TaskId;
                var b = _svc.CreateTask($"B{trial}", "d", "diana").TaskId;
                var c = _svc.CreateTask($"C{trial}", "d", "diana").TaskId;   // stays todo until claimed
                _svc.ClaimTask(a, "diana", null);
                _svc.ClaimTask(b, "diana", null);
                _svc.UpdateTaskStatus(a, "in_progress");
                _svc.UpdateTaskStatus(b, "in_progress");
                _svc.SetTaskActive(a, "diana");   // A active; B in_progress; C todo

                // Race: activate B (already claimed) vs claim+activate C (urgent → MakeTaskActive path).
                var t1 = System.Threading.Tasks.Task.Run(() => _svc.SetTaskActive(b, "diana"));
                var t2 = System.Threading.Tasks.Task.Run(() => _svc.ClaimTask(c, "diana", "urgent"));
                await System.Threading.Tasks.Task.WhenAll(t1, t2);

                Assert.True(DbActiveCount("diana") <= 1, $"trial {trial}: >1 active for diana (durable two-active)");
            }
            Assert.True(_svc.VerifyCacheCoherency(0).Coherent);
        }

        [Fact]
        public async System.Threading.Tasks.Task UrgentClaim_ConcurrentReactivateOldActive_NeverZeroActive()
        {
            // 7c59c004 Codex CONFIRMATION-round finding: the urgent-claim path used to re-pause the pre-lock
            // active task via PauseTaskWithSummary AFTER MakeTaskActive released the assignee lock. If a
            // serialized SetTaskActive re-activated that same task in the window, the stale off-lock re-pause
            // clobbered it → ZERO durable active for the assignee (a lost activation — the DUAL of two-active,
            // which the ≤1 tests above don't catch). The fix removes that state write: ActivateExclusively is
            // the SOLE make-active authority and already paused the sibling atomically; the caller only emits
            // summary/activity keyed off the returned paused set. So EXACTLY ONE active must survive every
            // interleaving — never zero (the regression this guards), never two.
            for (int trial = 0; trial < 40; trial++)
            {
                var a = _svc.CreateTask($"A{trial}", "d", "diana").TaskId;
                var c = _svc.CreateTask($"C{trial}", "d", "diana").TaskId;   // stays todo until the urgent claim
                _svc.ClaimTask(a, "diana", null);
                _svc.UpdateTaskStatus(a, "in_progress");
                _svc.SetTaskActive(a, "diana");   // A active; C todo (prior trials' tasks all paused by single-active)

                // Race: urgent claim of C (pauses A + activates C atomically under the lock, then emits the pause
                // summary off-lock) vs SetTaskActive(A) (re-activates A). Pre-fix the stale off-lock re-pause of A
                // could land AFTER the re-activation → zero active. Post-fix: always exactly one.
                var t1 = System.Threading.Tasks.Task.Run(() => _svc.ClaimTask(c, "diana", "urgent"));
                var t2 = System.Threading.Tasks.Task.Run(() => _svc.SetTaskActive(a, "diana"));
                await System.Threading.Tasks.Task.WhenAll(t1, t2);

                int active = DbActiveCount("diana");
                Assert.Equal(1, active);   // EXACTLY one — never zero (stale-pause regression), never two
            }
            Assert.True(_svc.VerifyCacheCoherency(0).Coherent);
        }

        [Fact]
        public void UrgentClaim_ThrowingRecordActivitySink_DoesNotPoisonCommittedClaim()
        {
            // 7c59c004 Codex security [medium]: RecordActivity is a POST-COMMIT best-effort sink in the make-active
            // path (both MakeTaskActive and EmitPauseSummaries). A throwing sink must NEVER escape and turn a
            // committed claim + exclusive activation into a reported failure (the RaiseSafe resilient-dispatch
            // principle from 1df2a534, applied to the activity sink). Setup: A active, C todo.
            var a = _svc.CreateTask("A", "d", "diana").TaskId;
            var c = _svc.CreateTask("C", "d", "diana").TaskId;
            _svc.ClaimTask(a, "diana", null);
            _svc.UpdateTaskStatus(a, "in_progress");
            _svc.SetTaskActive(a, "diana");   // A active; C todo

            // Make the activity sink throw, then urgently claim C: MakeTaskActive commits (pauses A + activates C)
            // and EmitPauseSummaries runs — both hit the throwing RecordActivity, now exception-contained.
            _host.ThrowFromRecordActivity = true;
            var result = _svc.ClaimTask(c, "diana", "urgent");
            _host.ThrowFromRecordActivity = false;

            Assert.True(result.Success, "committed urgent claim must report success even when the activity sink throws");
            Assert.Equal(1, DbActiveCount("diana"));           // exactly one active — the committed activation stands
            Assert.Equal("active", _db.GetTask(c).SubStatus);  // C active (the urgent claim)
            Assert.Equal("paused", _db.GetTask(a).SubStatus);  // A paused by ActivateExclusively's atomic txn
            Assert.True(_svc.VerifyCacheCoherency(0).Coherent);
        }

        // Count DB rows that are active for an assignee (authoritative — asserts the invariant on the durable store).
        private int DbActiveCount(string assignee)
        {
            int n = 0;
            foreach (var t in _svc.GetTasks())
            {
                var fresh = _db.GetTask(t.Id);
                if (fresh != null && fresh.SubStatus == "active"
                    && string.Equals(fresh.Assignee, assignee, StringComparison.OrdinalIgnoreCase))
                {
                    n++;
                }
            }
            return n;
        }

        [Theory]
        [InlineData("Diana", "diana")]    // ASCII case variant
        [InlineData("Élodie", "élodie")]  // NON-ASCII case variant — SQLite COLLATE NOCASE would MISS this row
        public void SetTaskActive_CaseVariantAssignee_KeepsSingleActive(string activeCase, string activatingCase)
        {
            // 7c59c004 Codex class-close: SetTaskActive discovers siblings with C# OrdinalIgnoreCase and pauses
            // them BY ID (no assignee SQL collation), so a case-variant active sibling — INCLUDING non-ASCII,
            // where SQLite COLLATE NOCASE folds nothing and would leave a durable two-active — is still paused.
            var a = _svc.CreateTask("A", "d", activeCase).TaskId;
            var b = _svc.CreateTask("B", "d", activatingCase).TaskId;
            _svc.ClaimTask(a, activeCase, null);
            _svc.ClaimTask(b, activatingCase, null);
            _svc.UpdateTaskStatus(a, "in_progress");
            _svc.UpdateTaskStatus(b, "in_progress");
            _svc.SetTaskActive(a, activeCase);       // A active as the differently-cased assignee

            _svc.SetTaskActive(b, activatingCase);   // activate B under the case-variant name

            Assert.Equal("paused", _db.GetTask(a).SubStatus);   // A paused despite the case (incl. non-ASCII)
            Assert.Equal("active", _db.GetTask(b).SubStatus);   // only B active — no durable two-active
            Assert.True(_svc.VerifyCacheCoherency(0).Coherent);
        }

        // ── cf32b08f reassign-on-claim ────────────────────────────────────────────────────────────────

        [Fact]
        public void ClaimTask_TargetedOwnerChangePreservesExternalFields()
        {
            var id = _svc.CreateTask("original", "d", "lead", projectId: "project").TaskId;
            using (var connection = new SQLiteConnection(new SQLiteConnectionStringBuilder { DataSource = _dbPath, Version = 3 }.ToString()))
            {
                connection.Open();
                using var command = new SQLiteCommand("UPDATE tasks SET title = @title WHERE id = @id", connection);
                command.Parameters.AddWithValue("@title", "external edit");
                command.Parameters.AddWithValue("@id", id);
                command.ExecuteNonQuery();
            }
            Assert.True(_svc.UpdateTaskAssignee(id, "worker").Success);
            Assert.Equal("external edit", _db.GetTask(id).Title);
            Assert.Equal("worker", _db.GetTask(id).Assignee);
        }

        [Fact]
        public async Task ClaimTask_ConcurrentGuardedCompletionHasOneWinner()
        {
            var id = _svc.CreateTask("race", "d", "lead", projectId: "project").TaskId;
            Assert.True(_svc.ClaimTask(id, "worker", null).Success);
            var snapshot = _svc.GetTask(id);
            using var barrier = new System.Threading.Barrier(2);
            Task<UpdateTaskStatusResult> Complete() => Task.Run(() =>
            {
                if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Completion contenders did not start.");
                return _svc.UpdateTaskStatus(id, "done", expectedProjectId: "project", expectedAssignee: "worker", expectedUpdatedAt: snapshot.UpdatedAt);
            });
            var first = Complete();
            var second = Complete();
            var results = await Task.WhenAll(first, second);
            Assert.True(results[0].Success != results[1].Success);
            Assert.Equal("done", _db.GetTask(id).Status);
        }

        [Fact]
        public void ClaimTask_BoardStatusRequiresCurrentValidRevision()
        {
            var stamp = DateTime.UtcNow;
            Assert.Throws<InvalidOperationException>(() => ConversationDocument.ValidateBoardRevision("status", null, stamp));
            Assert.Throws<InvalidOperationException>(() => ConversationDocument.ValidateBoardRevision("status", "invalid", stamp));
            Assert.Throws<InvalidOperationException>(() => ConversationDocument.ValidateBoardRevision("status", stamp.AddSeconds(-1).ToString("O"), stamp));
            ConversationDocument.ValidateBoardRevision("status", stamp.ToString("O"), stamp);
            ConversationDocument.ValidateBoardRevision("create", null, stamp);
        }

        [Fact]
        public void ClaimTask_GuardedCompletionRejectsReassignmentAndDuplicate()
        {
            var id = _svc.CreateTask("guarded", "d", "lead", projectId: "project").TaskId;
            Assert.True(_svc.ClaimTask(id, "first", null).Success);
            var original = _svc.GetTask(id);
            Assert.True(_svc.UpdateTaskAssignee(id, "second").Success);
            var stale = _svc.UpdateTaskStatus(id, "done", expectedProjectId: "project", expectedAssignee: "first", expectedUpdatedAt: original.UpdatedAt);
            Assert.False(stale.Success);
            Assert.Equal("second", _svc.GetTask(id).Assignee);
            Assert.Equal("in_progress", _svc.GetTask(id).Status);
            var current = _svc.GetTask(id);
            var accepted = _svc.UpdateTaskStatus(id, "done", expectedProjectId: "project", expectedAssignee: "second", expectedUpdatedAt: current.UpdatedAt);
            Assert.True(accepted.Success);
            var duplicate = _svc.UpdateTaskStatus(id, "done", expectedProjectId: "project", expectedAssignee: "second", expectedUpdatedAt: current.UpdatedAt);
            Assert.False(duplicate.Success);
            Assert.Equal("done", _db.GetTask(id).Status);
            Assert.Equal(_svc.GetTask(id).UpdatedAt.ToUniversalTime(), _db.GetTask(id).UpdatedAt.ToUniversalTime());
        }

        [Fact]
        public void ClaimTask_GuardedCompletionRejectsOtherProjectAndSameOwnerStaleGeneration()
        {
            var id = _svc.CreateTask("guarded", "d", "lead", projectId: "project").TaskId;
            Assert.True(_svc.ClaimTask(id, "first", null).Success);
            var original = _svc.GetTask(id);
            Assert.False(_svc.UpdateTaskStatus(id, "done", expectedProjectId: "foreign", expectedAssignee: "first", expectedUpdatedAt: original.UpdatedAt).Success);
            Assert.True(_svc.UpdateTaskAssignee(id, "second").Success);
            Assert.True(_svc.UpdateTaskAssignee(id, "first").Success);
            Assert.False(_svc.UpdateTaskStatus(id, "done", expectedProjectId: "project", expectedAssignee: "first", expectedUpdatedAt: original.UpdatedAt).Success);
            Assert.Equal("in_progress", _svc.GetTask(id).Status);
        }

        [Fact]
        public void ClaimTask_ClaimedByOther_BlocksWithoutReassign()
        {
            var id = _svc.CreateTask("t", "d", "diana").TaskId;
            Assert.True(_svc.ClaimTask(id, "diana", null).Success);

            var result = _svc.ClaimTask(id, "bob", null);

            Assert.False(result.Success);
            Assert.Contains("diana", result.Error, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("diana", _db.GetTask(id).Assignee);   // assignee untouched
        }

        [Fact]
        public void ClaimTask_AllowReassign_TakesOverAndRecordsAudit()
        {
            var id = _svc.CreateTask("t", "d", "diana").TaskId;
            Assert.True(_svc.ClaimTask(id, "diana", null).Success);

            var result = _svc.ClaimTask(id, "bob", null, allowReassign: true);

            Assert.True(result.Success);
            Assert.Equal("bob", _db.GetTask(id).Assignee);     // durably reassigned
            Assert.Contains(_host.Activities, a => a.Action == "reassigned"
                && a.Content.Contains("diana") && a.Content.Contains("bob"));
        }

        [Fact]
        public void ClaimTask_AllowReassign_SamePerson_NoReassignAudit()
        {
            var id = _svc.CreateTask("t", "d", "diana").TaskId;
            Assert.True(_svc.ClaimTask(id, "diana", null).Success);

            // Re-claim by the same person (case-variant) with the flag set: succeeds, but it is
            // NOT a reassignment, so no "reassigned" audit event may be emitted.
            var result = _svc.ClaimTask(id, "Diana", null, allowReassign: true);

            Assert.True(result.Success);
            Assert.DoesNotContain(_host.Activities, a => a.Action == "reassigned");
        }

        [Fact]
        public void ClaimTask_UnassignedCrossProject_Refused()
        {
            // HIGH-3 (cf32b08f security, Run 2): the claim-scope binding must cover the UNASSIGNED
            // path too, not just takeovers — a scoped caller must not claim another project's
            // unassigned task by id. Unbound (null expected) and explicit-global claims still work.
            var id = _svc.CreateTask("t", "d", "diana", projectId: "projB123").TaskId;

            var refused = _svc.ClaimTask(id, "bob", null, allowReassign: false, expectedProjectId: "projA456");

            Assert.False(refused.Success);
            Assert.Contains("projB123", refused.Error);
            Assert.Null(_db.GetTask(id).Assignee);   // still unassigned

            var allowed = _svc.ClaimTask(id, "bob", null);   // no binding = legacy/global mode
            Assert.True(allowed.Success);
            Assert.Equal("bob", _db.GetTask(id).Assignee);
        }

        [Fact]
        public void ClaimTask_Reassign_CrossProject_Refused()
        {
            // HIGH-2 (cf32b08f adversary): the takeover write is bound to the caller's project scope.
            // A reassign carrying expectedProjectId for project A must be refused for a project-B task,
            // leaving the assignment untouched; the same call without the binding (global mode) succeeds.
            var id = _svc.CreateTask("t", "d", "diana", projectId: "projB123").TaskId;
            Assert.True(_svc.ClaimTask(id, "diana", null).Success);

            var refused = _svc.ClaimTask(id, "bob", null, allowReassign: true, expectedProjectId: "projA456");

            Assert.False(refused.Success);
            Assert.Contains("projB123", refused.Error);
            Assert.Equal("diana", _db.GetTask(id).Assignee);   // untouched
            Assert.DoesNotContain(_host.Activities, a => a.Action == "reassigned");

            // Matching project binding succeeds (case-insensitive), as does explicit global mode (null).
            var allowed = _svc.ClaimTask(id, "bob", null, allowReassign: true, expectedProjectId: "PROJB123");
            Assert.True(allowed.Success);
            Assert.Equal("bob", _db.GetTask(id).Assignee);
        }

        [Fact]
        public void ClaimTask_Reassign_OtherAgentsActiveTask_MovesToNewAssignee()
        {
            // Steal diana's ACTIVE task: after the reassign, diana must have zero active tasks and
            // bob (no prior active work) must hold the task as HIS active task.
            var id = _svc.CreateTask("t", "d", "diana").TaskId;
            _svc.ClaimTask(id, "diana", null);
            _svc.UpdateTaskStatus(id, "in_progress");
            _svc.SetTaskActive(id, "diana");
            Assert.Equal(1, DbActiveCount("diana"));

            var result = _svc.ClaimTask(id, "bob", null, allowReassign: true);

            Assert.True(result.Success);
            Assert.Equal(0, DbActiveCount("diana"));
            Assert.Equal(1, DbActiveCount("bob"));
            Assert.Equal("bob", _db.GetTask(id).Assignee);
            Assert.True(_svc.VerifyCacheCoherency(0).Coherent);
        }

        [Fact]
        public void GetActiveTaskForAgent_MatchesCaseVariantAssignee()
        {
            // Same root (sibling fix): the active-task resolution must find the row regardless of casing.
            _db.SaveTask(new KanbanTask { Id = "A", Title = "A", Status = "in_progress", Assignee = "Diana", SubStatus = "active", CreatedAt = DateTime.UtcNow });
            var active = _db.GetActiveTaskForAgent("diana");
            Assert.NotNull(active);
            Assert.Equal("A", active.Id);
        }

        // ── project-scoped active-task resolution (0cd2c868) ─────────────────────────────────────────

        // Drive a task to be the agent's single active task and return its id.
        private string MakeActive(string title, string assignee, string projectId)
        {
            var id = _svc.CreateTask(title, "d", assignee, projectId: projectId).TaskId;
            _svc.ClaimTask(id, assignee, null);
            _svc.UpdateTaskStatus(id, "in_progress");
            _svc.SetTaskActive(id, assignee);
            return id;
        }

        [Fact]
        public void GetMyActiveTask_MatchingProjectId_ReturnsTask()
        {
            var id = MakeActive("A", "diana", "projA");

            var task = _svc.GetMyActiveTask("diana", "projA");

            Assert.NotNull(task);
            Assert.Equal(id, task.Id);
        }

        [Fact]
        public void GetMyActiveTask_DifferentProjectId_ReturnsNull()
        {
            MakeActive("A", "diana", "projA");

            var task = _svc.GetMyActiveTask("diana", "projB");

            Assert.Null(task);
        }

        [Fact]
        public void GetMyActiveTask_NullProjectId_ReturnsTask_BackCompat()
        {
            var id = MakeActive("A", "diana", "projA");

            // The existing unscoped call site (optional param defaulted) must be byte-identical.
            var task = _svc.GetMyActiveTask("diana");

            Assert.NotNull(task);
            Assert.Equal(id, task.Id);
        }

        [Fact]
        public void GetMyActiveTask_TaskWithNullProjectId_ExcludedUnderNonEmptyScope()
        {
            // A task with no project is excluded by strict equality under a non-empty projectId,
            // but still resolves under the unscoped call.
            var id = MakeActive("A", "diana", null);

            Assert.Null(_svc.GetMyActiveTask("diana", "projA"));
            Assert.Equal(id, _svc.GetMyActiveTask("diana").Id);
        }

        [Fact]
        public void ResolveActiveTaskForAgent_HonorsProjectScope()
        {
            var id = MakeActive("A", "diana", "projA");

            Assert.Equal(id, _svc.ResolveActiveTaskForAgent("diana", "projA").Id);   // in scope
            Assert.Null(_svc.ResolveActiveTaskForAgent("diana", "projB"));           // out of scope
            Assert.Equal(id, _svc.ResolveActiveTaskForAgent("diana").Id);            // unscoped back-compat
        }

        [Fact]
        public void ResolveActiveTaskForAgent_HelperInOtherProject_ResolvesPerScope()
        {
            // diana is ASSIGNEE-active on T_Y (project Y) AND a HELPER (active task_worktrees row)
            // on T_X (project X). The scoped resolve must pick the RIGHT task per project — this is
            // the exact cross-project divergence the get_active_worktree pin (task 0cd2c868) guards:
            //   scope X -> the helper task, scope Y -> the assignee task, scope Z -> nothing.
            var tY = MakeActive("Y", "diana", "projY");                             // diana assignee-active in project Y
            var tX = _svc.CreateTask("X", "d", "bob", projectId: "projX").TaskId;   // a project-X task that is NOT diana's
            _db.SaveWorktreeRecord(tX, "diana", @"C:\wt\x", "task/x", isCanonical: false);  // diana helps on T_X

            Assert.Equal(tX, _svc.ResolveActiveTaskForAgent("diana", "projX").Id);  // helper task surfaces under scope X
            Assert.Equal(tY, _svc.ResolveActiveTaskForAgent("diana", "projY").Id);  // assignee task surfaces under scope Y
            Assert.Null(_svc.ResolveActiveTaskForAgent("diana", "projZ"));          // neither task is in scope Z
        }

        [Fact]
        public void GetMyActiveTask_ProjectIdMatch_IsCaseInsensitive()
        {
            // Mirrors the ClaimTask expectedProjectId gate (cf32b08f): the project-id domain is
            // case-insensitive, so a casing-divergent scope still resolves the same task.
            var id = MakeActive("A", "diana", "projA");

            Assert.Equal(id, _svc.GetMyActiveTask("diana", "PROJA").Id);
        }

        [Fact]
        public void ConversationExecution_ClaimsDurablyBeforeSending_AndResumesSameOwner()
        {
            var id = _svc.CreateTask("execute", "bounded work", "owner", projectId: "scope").TaskId;
            int claims = 0;
            void Ready() => ConversationDocument.EnsureTaskReadyForExecution(id, "worker", "scope",
                _svc.GetTask, () => { claims++; return _svc.ClaimTask(id, "worker", expectedProjectId: "scope"); });

            Ready();
            var persisted = _db.GetTask(id);
            Assert.Equal("worker", persisted.Assignee);
            Assert.Equal("active", persisted.SubStatus);
            Ready();
            Assert.Equal(1, claims); // Original conversation continues without a new claim/reactivation.
        }

        [Theory]
        [InlineData("paused")]
        [InlineData("queued")]
        public void ConversationExecution_RejectsInactiveOwnedWork(string subStatus)
        {
            var id = _svc.CreateTask("execute", "bounded work", "owner", projectId: "scope").TaskId;
            var task = new KanbanTask { Id = id, ProjectId = "scope", Assignee = "worker", Status = "in_progress", SubStatus = subStatus };
            bool sent = false;
            Assert.Throws<InvalidOperationException>(() =>
            {
                ConversationDocument.EnsureTaskReadyForExecution(id, "worker", "scope", _ => task,
                    () => throw new InvalidOperationException("Must not reclaim inactive work."));
                sent = true;
            });
            Assert.False(sent);
        }

        [Fact]
        public void ConversationExecution_RejectsOtherOwnerAndScopeChange()
        {
            var id = _svc.CreateTask("execute", "bounded work", "owner", projectId: "scope").TaskId;
            Assert.True(_svc.ClaimTask(id, "other", expectedProjectId: "scope").Success);
            Assert.Throws<InvalidOperationException>(() => ConversationDocument.EnsureTaskReadyForExecution(
                id, "worker", "scope", _svc.GetTask, () => _svc.ClaimTask(id, "worker", expectedProjectId: "scope")));
            Assert.Equal("other", _db.GetTask(id).Assignee);
            Assert.Throws<InvalidOperationException>(() => ConversationDocument.EnsureTaskReadyForExecution(
                id, "other", "foreign", _svc.GetTask, () => throw new InvalidOperationException("Must not claim foreign work.")));
            Assert.True(_svc.UpdateTaskStatus(id, "done").Success);
            Assert.Throws<InvalidOperationException>(() => ConversationDocument.EnsureTaskReadyForExecution(
                id, "worker", "scope", _svc.GetTask, () => throw new InvalidOperationException("Must not claim another owner's card."),
                allowCompleted: true, reopen: _ => throw new Xunit.Sdk.XunitException("Must not reopen another owner's card.")));
            Assert.Equal("done", _db.GetTask(id).Status);
        }

        [Theory]
        [InlineData("todo", null, null, false)]
        [InlineData("in_progress", "queued", "worker", false)]
        [InlineData("in_progress", "paused", "worker", false)]
        [InlineData("in_progress", "active", "other", false)]
        [InlineData("in_progress", "active", "worker", true)]
        public void LinkedCardAllowsChatWithoutClaimingInactiveWork(string status, string subStatus, string assignee, bool taskReady)
        {
            var task = new KanbanTask { Id = "card", ProjectId = "scope", Status = status, SubStatus = subStatus, Assignee = assignee };
            bool ready = ConversationDocument.EnsureTaskReadyForExecution(task.Id, "worker", "scope", _ => task,
                () => throw new Xunit.Sdk.XunitException("Ordinary chat must not claim the linked card."), allowConversationOnly: true);
            Assert.Equal(taskReady, ready);

            string prompt = ConversationDocument.WithTaskCloseout("What is left?", task.Id, ready);
            Assert.StartsWith("What is left?", prompt);
            Assert.Contains(ready ? "Task Board guidance" : "remains linked for context", prompt);
        }

        [Fact]
        public void LinkedCardChatCanReopenItsConversationWhileAnotherConversationOwnsTheCard()
        {
            string directory = Path.Combine(Path.GetTempPath(), "mt-returned-card-" + Guid.NewGuid().ToString("N"));
            try
            {
                var store = new ConversationStore(directory);
                var previous = new ConversationSession { ProjectId = "scope", TaskId = "card" };
                using var newOwner = store.AcquireTaskOwnership("scope", "card");
                var conversation = store.AcquireOwnership(previous, includeTask: false);
                try
                {
                    Assert.Single(conversation);
                    Assert.Equal("card", previous.TaskId);
                    Assert.Throws<InvalidOperationException>(() => store.EnsureTaskOwnership(conversation, "scope", "card"));
                }
                finally { foreach (var handle in conversation) handle.Dispose(); }
            }
            finally { Directory.Delete(directory, recursive: true); }
        }

        [Theory]
        [InlineData("todo", "Released")]
        [InlineData("suggestion", "Released")]
        [InlineData("paused", "Paused")]
        public void SummaryDistinguishesReleaseFromPause(string status, string expected)
        {
            var id = _svc.CreateTask("Review", "work", "owner").TaskId;
            var summaries = new SummaryService(_db, null, null);
            var record = summaries.AutoGenerateSummary(id, "Review", "in_progress", status, "worker", useFastMode: false);
            Assert.StartsWith(expected, record.WorkCompleted);
        }

        [Fact]
        public void ResearchChecklist_RecordsFindingsWithoutCoding()
        {
            var id = _svc.CreateTask("Research", "Compare options", "owner").TaskId;
            Assert.True(_svc.ClaimTask(id, "worker").Success);
            Assert.True(_svc.UpdateTaskChecklist(id, """[{"item":"Compare","status":"pending"}]""").Success);
            Assert.False(_svc.TransitionChecklistItem(id, 0, "done", "", "worker").Success);
            Assert.True(_svc.TransitionChecklistItem(id, 0, "done", "Compared both options in report", "worker").Success);
            Assert.Equal("done", _db.GetTask(id).GetChecklist()[0].Status);
        }

        [Fact]
        public void OwnedPause_PendingChecklistResumeAndRelease()
        {
            var id = _svc.CreateTask("Review", "work", "owner", projectId: "scope").TaskId;
            Assert.True(_svc.ClaimTask(id, "worker", expectedProjectId: "scope").Success);
            var revision = _svc.GetTask(id).UpdatedAt;
            Assert.False(_svc.UpdateTaskStatus(id, "paused", null, "scope", "other", revision).Success);
            Assert.True(_svc.UpdateTaskStatus(id, "paused", null, "scope", "worker", revision).Success);
            Assert.True(_svc.UpdateTaskChecklist(id, """[{"item":"Review","status":"pending"}]""").Success);
            Assert.True(_svc.SetAutoStatus(id, true).Success);
            var paused = _db.GetTask(id);
            Assert.Equal("in_progress", paused.Status);
            Assert.Equal("paused", paused.SubStatus);
            Assert.NotNull(paused.PausedAt);
            Assert.Equal("worker", paused.Assignee);
            Assert.True(_svc.SetTaskActive(id, "worker").Success);
            Assert.Equal("active", _db.GetTask(id).SubStatus);
            Assert.True(_svc.UpdateTaskStatus(id, "todo").Success);
            Assert.Null(_db.GetTask(id).Assignee);
        }

        [Fact]
        public void ConversationFollowUp_ReopensOwnedCardWithFreshVerification()
        {
            const string completedChecklist = "[{\"item\":\"Original verification\",\"done\":true}]";
            var id = _svc.CreateTask("Follow-up", "work", "owner", projectId: "scope").TaskId;
            Assert.True(_svc.ClaimTask(id, "worker", expectedProjectId: "scope").Success);
            Assert.True(_svc.UpdateTaskImplementationChecklist(id, completedChecklist).Success);
            Assert.True(_svc.UpdateTaskSummaryFields(id, "Original work", "Original checks", "worker").Success);
            Assert.True(_svc.UpdateTaskStatus(id, "done").Success);
            Assert.True(_svc.SetAutoStatus(id, true).Success);
            var completedTask = _svc.GetTask(id);
            Assert.True(completedTask.AutoStatus);

            ClaimTaskResult NoClaim() => throw new Xunit.Sdk.XunitException("Follow-up should reuse the existing owner.");
            SetTaskActiveResult Reopen(KanbanTask task) => _svc.SetTaskActive(task.Id, "worker", "scope", "worker", task.UpdatedAt, reopenCompleted: true);

            ConversationDocument.EnsureTaskReadyForExecution(id, "worker", "scope", _svc.GetTask, NoClaim, allowCompleted: true);
            Assert.Equal("done", _db.GetTask(id).Status);
            Assert.False(_svc.SetTaskActive(id, "worker", "elsewhere", "worker", completedTask.UpdatedAt, reopenCompleted: true).Success);
            Assert.False(_svc.SetTaskActive(id, "worker", "scope", "worker", completedTask.UpdatedAt.AddMinutes(-1), reopenCompleted: true).Success);
            Assert.Equal(completedTask.CompletedAt, _db.GetTask(id).CompletedAt);

            ConversationDocument.EnsureTaskReadyForExecution(id, "worker", "scope", _svc.GetTask, NoClaim, true, Reopen);
            var reopened = _db.GetTask(id);
            Assert.Equal("in_progress", reopened.Status);
            Assert.Equal("active", reopened.SubStatus);
            Assert.Equal("worker", reopened.Assignee);
            Assert.Null(reopened.CompletedAt);
            Assert.False(reopened.AutoStatus);
            Assert.Equal(completedChecklist, reopened.ImplementationChecklistJson);
            Assert.Equal("Original checks", reopened.TestResults);

            Assert.Empty(_svc.SettleConversationTasks("scope", "worker", completed: true, reopenedTaskId: id));
            Assert.Equal("in_progress", _db.GetTask(id).Status);
            Assert.Equal("worker", _db.GetTask(id).Assignee);
            Assert.True(_svc.UpdateTaskStatus(id, "done").Success);
            Assert.True(_db.GetTask(id).CompletedAt > completedTask.CompletedAt);
        }

        [Fact]
        public void ConversationExecution_ClaimFailureNeverReachesSend()
        {
            var task = new KanbanTask { Id = "task", ProjectId = "scope", Status = "todo" };
            bool sent = false;
            Assert.Throws<InvalidOperationException>(() =>
            {
                ConversationDocument.EnsureTaskReadyForExecution(task.Id, "worker", "scope", _ => task,
                    () => new ClaimTaskResult { Success = false, Error = "durable write failed" });
                sent = true;
            });
            Assert.False(sent);
        }

        [Fact]
        public void ConversationExecution_SuccessfulQueuedClaimNeverReachesSend()
        {
            var active = _svc.CreateTask("active", "work", "owner", projectId: "scope").TaskId;
            var queued = _svc.CreateTask("queued", "work", "owner", projectId: "scope").TaskId;
            Assert.True(_svc.ClaimTask(active, "worker", expectedProjectId: "scope").Success);
            Assert.Throws<InvalidOperationException>(() => ConversationDocument.EnsureTaskReadyForExecution(
                queued, "worker", "scope", _svc.GetTask, () => _svc.ClaimTask(queued, "worker", expectedProjectId: "scope")));
            Assert.Equal("queued", _db.GetTask(queued).SubStatus);
            Assert.Equal("active", _db.GetTask(active).SubStatus);
        }

        [Theory]
        [InlineData("MakeTaskActive", false)]
        [InlineData("QueueTaskForTerminal", false)]
        [InlineData("MakeTaskActive", true)]
        [InlineData("QueueTaskForTerminal", true)]
        public void ClaimTask_StaleSnapshotCannotOverwriteNewOwner(string mutation, bool useRevision)
        {
            var id = _svc.CreateTask("race", "bounded work", "owner", projectId: "scope").TaskId;
            var stale = _svc.GetTask(id);
            Assert.True(_svc.ClaimTask(id, "winner", expectedProjectId: "scope").Success);
            var method = typeof(TaskService).GetMethod(mutation,
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(method);
            // A drop can convert a profile assignment, but only at its original board revision.
            DateTime? expectedTodoRevision = useRevision ? stale.UpdatedAt : null;
            object result = method.Invoke(_svc, mutation == "MakeTaskActive"
                ? new object[] { stale, "loser", id, useRevision, "scope", expectedTodoRevision }
                : new object[] { stale, "loser", useRevision, "scope", expectedTodoRevision, false });
            bool success = result is bool queued ? queued : (((bool, List<string>, List<string>))result).Item1;
            Assert.False(success);
            Assert.Equal("winner", _svc.GetTask(id).Assignee);
            Assert.Equal("winner", _db.GetTask(id).Assignee);
            Assert.True(_svc.VerifyCacheCoherency(0).Coherent);
        }

        /// <summary>
        /// Minimal <see cref="ITaskServiceHost"/> stub. Records the event raises (so the write path's
        /// broadcast is assertable); no-ops or returns benign defaults for the cross-region collaborators
        /// task CRUD doesn't exercise on the non-worktree paths these tests use.
        /// </summary>
        private sealed class StubHost : ITaskServiceHost
        {
            public int TasksUpdatedCount { get; private set; }

            // Captured RecordActivity events, so audit-trail emissions (e.g. cf32b08f "reassigned") are assertable.
            public List<ActivityEvent> Activities { get; } = new List<ActivityEvent>();

            // When set, RecordActivity throws — models a post-commit best-effort activity sink going down, to
            // prove a throwing sink can't poison a committed claim (7c59c004 Codex security [medium]).
            public bool ThrowFromRecordActivity { get; set; }

            public void RaiseTasksUpdated(List<KanbanTask> tasks) => TasksUpdatedCount++;
            public void RaiseTaskClaimed(TaskClaimedEventArgs args) { }
            public void RaiseTaskActiveChanged(TaskActiveChangedEventArgs args) { }
            public void LogError(string message) { }
            public void LogWarning(string message) { }
            public void LogInfo(string message) { }
            public void LogTrace(string message) { }
            public bool RecordActivity(ActivityEvent activity, bool alreadyPersisted = false)
            {
                if (ThrowFromRecordActivity) throw new InvalidOperationException("test: activity sink down");
                Activities.Add(activity);
                return true;
            }
            public CreateInboxMessageResult CreateInboxNotification(string userId, string taskId, string taskTitle, int? checklistItemIndex, string checklistItemName, string type, string summary, string createdBy) => new CreateInboxMessageResult { Success = true };
            public void NotifyReportSaved(string taskId, string reportId, string agentName, string verdict) { }
            public Task<SendResult> NotifyHelperAdded(string helperName, string taskId, string taskTitle, string assignee) => Task.FromResult(new SendResult());
            public Task<SendResult> NotifyHelpRequested(string helperName, string taskId, string taskTitle, string requester, string details = null) => Task.FromResult(new SendResult());
            public string NormalizeProjectId(string raw) => raw;
            public string TryNormalizeProjectId(string raw, out bool ambiguous) { ambiguous = false; return raw; }
            public bool TryResolveWorktreeEligibility(KanbanTask task, out string projectPath, out string canonicalProjectId, out string skipReason)
            { projectPath = null; canonicalProjectId = null; skipReason = "test-stub: worktree off"; return false; }
            public bool TryGetProject(string projectId, out Project project) { project = null; return false; }
            public bool IsTemporaryAgent(string name) => name != null && name.StartsWith("Agent ", StringComparison.Ordinal);
            public WorktreeManager Worktrees => null;
            public WorktreeAutoCommitService AutoCommit => null;
            public WorktreeMergeService Merge => null;
            public object TaskWorktreeLock(string taskId) => _lock;
            public WorktreePruningEventArgs FireWorktreePruning(string taskId, string worktreePath, string repoRoot, string agentName) => null;
            public void PerformPostPruneMergeAndFireReady(string taskId, KanbanTask task, string projectPath, string worktreePath) { }
            public bool CommitAndIntegrateHelpers(KanbanTask task, string repoRoot, out List<string> integratedBranches) { integratedBranches = new List<string>(); return false; }
            public ActivityService ActivityService => null;
            public SummaryService SummaryService => null;
            public ComplexityDetector ComplexityDetector => null;
            public ChangelogService ChangelogService => null;
            public string DefaultInboxRecipient => "Owner";
            public void CleanupTaskAttachments(string taskId) { }

            private readonly object _lock = new object();
        }
    }
}
