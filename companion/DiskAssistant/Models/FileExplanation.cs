namespace DiskAssistant.Models;

public sealed record FileExplanation(
    string Summary,
    string Purpose,
    string Importance,
    string LikelyCreatedBy,
    string OpenedBy,
    string CurrentlyRequiredBy,
    IReadOnlyList<string> Evidence,
    string Uncertainty,
    DeletionGuidance DeletionGuidance);
