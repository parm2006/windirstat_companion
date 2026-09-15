namespace DiskAssistant.Models;

public sealed record DeletionGuidance(
    DeletionLevel Level,
    DeletionConclusion Conclusion,
    DeletionTarget Target,
    string Explanation,
    string RecommendedAction,
    IReadOnlyList<string> PossibleEffects,
    IReadOnlyList<string> Evidence,
    IReadOnlyList<string> Sources);
