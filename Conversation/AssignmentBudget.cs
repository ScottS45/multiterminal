namespace MultiTerminal.Conversation
{
    // Retained in session serialization so older conversation records round-trip without losing history.
    public sealed record AssignmentBudget(double PercentagePoints, double? StartingUsedPercent, long? ResetAt);
}
