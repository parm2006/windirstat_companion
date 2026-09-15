using DiskAssistant.Models;

namespace DiskAssistant.Services;

public interface ILlmProvider
{
    Task<FileExplanation> ExplainAsync(
        FileSystemItemMetadata metadata,
        CancellationToken cancellationToken = default);

    Task<string> ChatAsync(
        ConversationRequest request,
        CancellationToken cancellationToken = default);

    Task ReleaseModelAsync(
        CancellationToken cancellationToken = default);
}
