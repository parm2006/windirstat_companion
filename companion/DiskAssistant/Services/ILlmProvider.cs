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

    async Task<AgentModelResponse> RunAgentStepAsync(
        string systemPrompt,
        IReadOnlyList<AgentTurnMessage> messages,
        IReadOnlyList<AgentToolDefinition> tools,
        FileSystemItemMetadata? activeMetadata = null,
        CancellationToken cancellationToken = default)
    {
        FileSystemItemMetadata meta = activeMetadata ?? new FileSystemItemMetadata(
            @"C:\",
            "C:",
            string.Empty,
            true,
            null,
            System.IO.FileAttributes.Directory,
            DateTime.UtcNow,
            DateTime.UtcNow,
            CloudFileState.Local);

        var placeholderExplanation = new FileExplanation(
            meta.Name,
            "Disk assistant agent session",
            "medium",
            "Windows",
            "Windows",
            "Unknown",
            [],
            string.Empty,
            new DeletionGuidance(
                DeletionLevel.NoDeletionRecommended,
                DeletionConclusion.InsufficientEvidence,
                DeletionTarget.None,
                string.Empty,
                string.Empty,
                [],
                [],
                []));

        string transcript = AgentToolParsingHelper.SerializeFallbackTranscript(systemPrompt, messages, tools);
        var fallbackRequest = new ConversationRequest(meta, placeholderExplanation, [], transcript);
        string reply = await ChatAsync(fallbackRequest, cancellationToken);
        IReadOnlyList<AgentToolCall> toolCalls = AgentToolParsingHelper.ExtractFencedToolCalls(reply, out string? cleanedText);
        return new AgentModelResponse(cleanedText, toolCalls);
    }

    Task ReleaseModelAsync(
        CancellationToken cancellationToken = default);
}
