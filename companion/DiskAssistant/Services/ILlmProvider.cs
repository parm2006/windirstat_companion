using System.Runtime.CompilerServices;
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

    async IAsyncEnumerable<string> StreamChatAsync(
        ConversationRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield return await ChatAsync(request, cancellationToken);
    }

    Task ReleaseModelAsync(
        CancellationToken cancellationToken = default);
}
