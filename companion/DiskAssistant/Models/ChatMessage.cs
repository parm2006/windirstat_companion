namespace DiskAssistant.Models;

public enum ChatRole
{
    User,
    Assistant
}

public sealed record ChatMessage(
    ChatRole Role,
    string Content);

public sealed record ConversationRequest(
    FileSystemItemMetadata Metadata,
    FileExplanation InitialExplanation,
    IReadOnlyList<ChatMessage> PreviousMessages,
    string UserMessage,
    IReadOnlyList<string>? PreviouslyFocusedPaths = null);
