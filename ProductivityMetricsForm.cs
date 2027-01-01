using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace MultiTerminal
{
    // This view reads scoped receipt summaries only; opening it never starts inference.
    internal sealed class ProductivityMetricsForm : Form
    {
        private readonly TextBox folder = new TextBox { Dock = DockStyle.Fill, AccessibleName = "Registered project folder" };
        private readonly Button refresh = new Button { Text = "Load metrics", AutoSize = true };
        private readonly Label status = new Label { AutoSize = true, Text = "Choose a registered project folder." };
        private readonly DataGridView grid = new DataGridView { Dock = DockStyle.Fill, ReadOnly = true, AllowUserToAddRows = false, AllowUserToDeleteRows = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.DisplayedCells, RowHeadersVisible = false };
        private string loadedFolder;
        private static string Root => MultiTerminal.Services.CodexEdition.CompanionToolsRoot;

        public ProductivityMetricsForm(string currentFolder = null)
        {
            folder.Text = RegisteredFolder(currentFolder);
            Text = "Local productivity"; Width = 1100; Height = 600; MinimumSize = new Size(600, 350);
            var top = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Padding = new Padding(8) };
            top.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize)); top.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            var browse = new Button { Text = "Browse…", AutoSize = true };
            browse.Click += (_, _) => { using var dialog = new FolderBrowserDialog(); if (dialog.ShowDialog(this) == DialogResult.OK) folder.Text = dialog.SelectedPath; };
            refresh.Click += async (_, _) => await LoadMetrics();
            Activated += async (_, _) => { if (refresh.Enabled && !string.IsNullOrEmpty(loadedFolder) && string.Equals(folder.Text, loadedFolder, StringComparison.OrdinalIgnoreCase)) await LoadMetrics(); };
            top.Controls.Add(folder, 0, 0); top.Controls.Add(browse, 1, 0); top.Controls.Add(refresh, 2, 0);
            var note = new Label { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8), Text = "Means include recorded values only; n is the sample size. Wall ms per acceptance includes failed attempts and excludes verification. Flags show true / false / missing. Monetary cost and savings are unknown unless measured." };
            var bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8) }; bottom.Controls.Add(status);
            Controls.Add(grid); Controls.Add(bottom); Controls.Add(note); Controls.Add(top);
            foreach (string title in new[] { "Model", "Capability", "Work kind", "Jobs", "Reviewed", "Ready", "First pass", "Independent", "Corrected", "Rejected", "Escalations", "Wall ms", "Wall ms per acceptance", "Worker ms", "Queue ms", "Model load ms", "Generation ms", "Verification ms", "Input tokens", "Output tokens", "Context saved tokens", "RAM free MiB", "VRAM free MiB", "GPU %", "Resident T/F/?", "Eviction T/F/?", "Avoided paid T/F/?", "Paid escalated T/F/?", "Recurrence prevented T/F/?" }) grid.Columns.Add(title, title);
        }

        // Only suggest project roots explicitly registered for the local helper.
        internal static string RegisteredFolder(string candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return "";
            try
            {
                string target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
                using var registry = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, @"integrations\task-checkpoints\registry.json")));
                foreach (var entry in registry.RootElement.GetProperty("roots").EnumerateObject())
                    if (string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(entry.Name)), target, StringComparison.OrdinalIgnoreCase)) return candidate;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException) { }
            return "";
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) { grid.Dispose(); refresh.Dispose(); folder.Dispose(); status.Dispose(); }
            base.Dispose(disposing);
        }

        private static string Value(JsonElement obj, string key)
            => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) && value.ValueKind != JsonValueKind.Null ? value.ToString() : "Unknown";
        private static JsonElement Child(JsonElement obj, string key)
            => obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;
        private static string Mean(JsonElement metrics, string key)
        {
            var item = Child(metrics, key); string count = Value(item, "count");
            return count == "Unknown" || count == "0" ? "Unknown" : Value(item, "mean") + " (n=" + count + ")";
        }
        private static string Flag(JsonElement counts, string key)
        {
            var item = Child(counts, key);
            return Value(item, "true") + " / " + Value(item, "false") + " / " + Value(item, "missing");
        }
        private async Task LoadMetrics()
        {
            if (string.IsNullOrWhiteSpace(folder.Text)) { status.Text = "Choose a registered project folder."; return; }
            refresh.Enabled = false; grid.Rows.Clear(); status.Text = "Loading…";
            try
            {
                var start = new ProcessStartInfo(Path.Combine(Root, @"environments\analysis\Scripts\python.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = Root };
                start.ArgumentList.Add("-IB"); start.ArgumentList.Add(Path.Combine(Root, @"evaluations\local-ai-phases\metrics.py")); start.ArgumentList.Add("--folder"); start.ArgumentList.Add(folder.Text);
                using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start metrics reader.");
                var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync(); string json = await output; string details = await error;
                if (process.ExitCode != 0) throw new InvalidOperationException("Metrics unavailable. " + details.Trim());
                if (IsDisposed) return;
                using var doc = JsonDocument.Parse(json); var root = doc.RootElement;
                foreach (var group in Child(root, "groups").EnumerateArray())
                {
                    var metrics = Child(group, "metrics"); var counts = Child(group, "counts");
                    grid.Rows.Add(Value(group,"model"), Value(group,"capability"), Value(group,"work_kind"), Value(group,"jobs"), Value(group,"reviewed"), Value(group,"ready"), Value(group,"first_pass"), Value(group,"independently_accepted"), Value(group,"corrected"), Value(group,"rejected"), Value(group,"escalations"), Mean(metrics,"wall_ms"), Value(group,"wall_ms_per_acceptance"), Mean(metrics,"worker_ms"), Mean(metrics,"queue_ms"), Mean(metrics,"model_load_ms"), Mean(metrics,"generation_ms"), Mean(metrics,"verification_ms"), Mean(metrics,"input_tokens"), Mean(metrics,"output_tokens"), Mean(metrics,"context_saved_tokens"), Mean(metrics,"ram_free_mib"), Mean(metrics,"vram_free_mib"), Mean(metrics,"gpu_percent"), Flag(counts,"resident"), Flag(counts,"eviction_observed"), Flag(counts,"avoided_paid"), Flag(counts,"paid_escalated"), Flag(counts,"recurrence_prevented"));
                }
                loadedFolder = folder.Text;
                status.Text = "Scope: " + Value(root,"scope") + " · Jobs: " + Value(root,"total_jobs") + " · Ready means accepted with review; independent means independently verified acceptance.";
            }
            catch (Exception ex) { loadedFolder = null; if (!IsDisposed) status.Text = "Unable to load metrics: " + ex.Message; }
            finally { if (!IsDisposed) refresh.Enabled = true; }
        }
    }
}
