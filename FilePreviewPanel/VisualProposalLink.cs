using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using MultiTerminal.MCPServer.Models;

namespace MultiTerminal.FilePreviewPanel
{
    internal sealed record VisualProposalLink(string Label, string Target)
    {
        private static readonly Regex MarkdownLink = new(
            """!?\[(?<label>[^\]\r\n]+)\]\((?:<(?<target>[^>\r\n]+)>|(?<target>(?:[^()\s]|\([^()\r\n]*\))+))(?:[ \t]+"[^"\r\n]*")?\)""",
            RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

        // Task snapshots carry links only. The current task and project scope are checked again on click.
        internal static IEnumerable<VisualProposalLink> FromTask(KanbanTask task)
        {
            if (task == null || string.IsNullOrEmpty(task.ProjectId)) yield break;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (string field in new[] { task.Description, task.Plan, task.ImplementationSummary, task.TestResults, task.ContinuationNotes })
            {
                if (string.IsNullOrEmpty(field)) continue;
                foreach (Match match in MarkdownLink.Matches(field))
                {
                    string target = match.Groups["target"].Value.Trim();
                    if (Uri.TryCreate(target, UriKind.Absolute, out var uri) && !uri.IsFile) continue;
                    string path = uri?.LocalPath ?? Uri.UnescapeDataString(target);
                    string extension = Path.GetExtension(path);
                    if (string.Equals(extension, ".html", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(extension, ".htm", StringComparison.OrdinalIgnoreCase) || ArtifactPath.ImageMime(path) != null)
                    {
                        if (seen.Add(target)) yield return new VisualProposalLink(match.Groups["label"].Value, target);
                    }
                }
            }
        }
    }
}

