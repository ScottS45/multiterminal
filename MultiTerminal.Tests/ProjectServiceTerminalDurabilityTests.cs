using System;
using System.Data.SQLite;
using System.IO;
using MultiTerminal.Models;
using MultiTerminal.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    /// <summary>Checks the Codex edition's SQLite project settings and its local-only storage boundary.</summary>
    public sealed class ProjectServiceTerminalDurabilityTests : IDisposable
    {
        private readonly string _testDbPath;
        private readonly string _projectDir;
        private readonly ProjectDatabase _projectDb;
        private readonly ProjectService _service;

        public ProjectServiceTerminalDurabilityTests()
        {
            _testDbPath = Path.Combine(Path.GetTempPath(), $"multiterminal_term_{Guid.NewGuid():N}.db");
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", _testDbPath);
            _projectDb = new ProjectDatabase();
            _service = new ProjectService(_projectDb);
            _projectDir = Path.Combine(Path.GetTempPath(), $"mt_termproj_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_projectDir);
        }

        public void Dispose()
        {
            _service?.Dispose();   // disposes the shared ProjectDatabase too
            _projectDb?.Dispose(); // idempotent second dispose (satisfies CA2213 for the owned field)
            SQLiteConnection.ClearAllPools(); // release file locks before deletion
            if (File.Exists(_testDbPath)) File.Delete(_testDbPath);
            foreach (var side in new[] { _testDbPath + "-wal", _testDbPath + "-shm" })
            {
                if (File.Exists(side)) File.Delete(side);
            }
            if (Directory.Exists(_projectDir)) Directory.Delete(_projectDir, recursive: true);
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", null);
            GC.SuppressFinalize(this);
        }

        // Registers a project in SQLite with a known starting terminal.
        private Project SeedProject(string startTerminal)
        {
            var project = Project.Create("TermDurProj", _projectDir);
            project.DefaultTerminal = startTerminal;
            _service.SaveProject(project);
            return project;
        }

        [Fact]
        public void SetDefaultTerminal_WritesDbWithoutCreatingProjectJson()
        {
            var project = SeedProject("claude-code");

            _service.SetDefaultTerminal(project.Id, "codex");

            Assert.Equal("codex", _projectDb.GetRichProject(project.Id).DefaultTerminal);
            Assert.False(File.Exists(Path.Combine(_projectDir, ".claude", "project.json")));
        }

        [Fact]
        public void SetDefaultTerminal_SurvivesDatabaseReopen()
        {
            var project = SeedProject("claude-code");
            _service.SetDefaultTerminal(project.Id, "codex");

            using var reopened = new ProjectDatabase();
            Assert.Equal("codex", reopened.GetRichProject(project.Id).DefaultTerminal);
        }

        [Theory]
        [InlineData("codex", "codex")]
        [InlineData("CODEX", "codex")]        // case-insensitive
        [InlineData("claude-code", "claude-code")]
        [InlineData("nonsense", "codex")] // unrecognized â†’ default
        public void SetDefaultTerminal_NormalizesValue(string input, string expected)
        {
            var project = SeedProject("claude-code");

            _service.SetDefaultTerminal(project.Id, input);

            Assert.Equal(expected, _projectDb.GetRichProject(project.Id).DefaultTerminal);
        }
    }
}
