using System;

namespace MultiTerminal.Models
{
    /// <summary>
    /// Identifies which CLI tool a terminal is running. Used to route launch
    /// profile construction (binary path, flags, per-session config) to the
    /// appropriate builder.
    /// </summary>
    public enum TerminalKind
    {
        /// <summary>
        /// Claude Code CLI (the original/default MultiTerminal terminal type).
        /// </summary>
        ClaudeCode = 0,

        /// <summary>
        /// OpenAI Codex CLI (Phase 1 Codex integration; first-class team member).
        /// </summary>
        Codex = 1,

        /// <summary>Google Antigravity CLI over ACP in a managed conversation.</summary>
        Antigravity = 2,
        /// <summary>ChatGPT conversation using the user's authorized plan.</summary>
        ChatGpt = 3,
        Local = 4,
    }

    /// <summary>
    /// Converts between the <see cref="TerminalKind"/> enum and the
    /// stable string values used in persistence (project.json, SQLite,
    /// JS UI messages). Unknown / missing values resolve to Codex.
    /// </summary>
    public static class TerminalKindHelper
    {
        /// <summary>Storage string for Claude Code. Also the safe default.</summary>
        public const string ClaudeCodeValue = "claude-code";

        /// <summary>Storage string for Codex.</summary>
        public const string CodexValue = "codex";

        /// <summary>Storage string for the Antigravity runtime, independent of model vendor.</summary>
        public const string AntigravityValue = "antigravity";
        public const string LocalValue = "local";
        public const string ChatGptValue = "chatgpt";

        /// <summary>
        /// Parses a persisted string into a TerminalKind. Null, empty,
        /// whitespace, or unrecognized values return Codex.
        /// </summary>
        public static TerminalKind ParseOrDefault(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return TerminalKind.Codex;
            if (string.Equals(value, ClaudeCodeValue, StringComparison.OrdinalIgnoreCase))
                return TerminalKind.ClaudeCode;
            if (string.Equals(value, AntigravityValue, StringComparison.OrdinalIgnoreCase))
                return TerminalKind.Antigravity;
            if (string.Equals(value, LocalValue, StringComparison.OrdinalIgnoreCase)) return TerminalKind.Local;
            if (string.Equals(value, ChatGptValue, StringComparison.OrdinalIgnoreCase))
                return TerminalKind.ChatGpt;
            return TerminalKind.Codex;
        }

        /// <summary>
        /// Returns the storage string for a TerminalKind.
        /// </summary>
        public static string ToStorageString(TerminalKind kind)
        {
            return kind switch
            {
                TerminalKind.ClaudeCode => ClaudeCodeValue,
                TerminalKind.Antigravity => AntigravityValue,
                TerminalKind.ChatGpt => ChatGptValue,
                TerminalKind.Local => LocalValue,
                _ => CodexValue
            };
        }

        /// <summary>
        /// Normalizes a storage string — maps null/empty/unknown values to
        /// the canonical CodexValue. Safe to use on read paths to ensure
        /// callers always see a recognized value.
        /// </summary>
        public static string Normalize(string value)
        {
            return ToStorageString(ParseOrDefault(value));
        }
    }
}
