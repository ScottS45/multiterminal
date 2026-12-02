using System;

namespace MultiTerminal.Services
{
    // Explicit handoff only. Never infer an ID from history or launch a new session.
    public static class NativeCodexResume
    {
        public static string BuildCommand(string binary, string sessionId)
        {
            if (!Guid.TryParseExact(sessionId?.Trim(), "D", out var id))
                throw new ArgumentException("An exact native session UUID is required.", nameof(sessionId));
            if (string.IsNullOrWhiteSpace(binary)) binary = "codex";
            return "& '" + binary.Replace("'", "''") + "' resume '" + id.ToString("D") + "'";
        }
    }
}
