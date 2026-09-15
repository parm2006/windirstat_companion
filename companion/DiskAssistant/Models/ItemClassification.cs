namespace DiskAssistant.Models;

public sealed record ItemClassification(
    FileContentKind ContentKind,
    bool IsLikelyUserContent);
