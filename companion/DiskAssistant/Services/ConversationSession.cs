using DiskAssistant.Models;

namespace DiskAssistant.Services;

public sealed class ConversationSession
{
    public const int MaximumUserMessageLength = 2_000;
    public const int DefaultMaximumHistoryMessages = 12;
    public const int DefaultMaximumHistoryCharacters = 12_000;
    public const int MaximumFocusedItems = 10;

    private static readonly string[] DeletionTerms =
    [
        "delete",
        "deletion",
        "deleting",
        "remove",
        "removal",
        "removing",
        "erase",
        "trash",
        "discard",
        "get rid",
        "free space",
        "clean",
        "cleanup",
        "safe",
        "uninstall"
    ];

    private FileSystemItemMetadata metadata;
    private FileExplanation initialExplanation;
    private readonly int maxHistoryMessages;
    private readonly int maxHistoryCharacters;
    private readonly List<ChatMessage> messages = [];
    private readonly List<FileSystemItemMetadata> focusedItems = [];

    public ConversationSession(
        FileSystemItemMetadata metadata,
        FileExplanation initialExplanation,
        int maxHistoryMessages = DefaultMaximumHistoryMessages,
        int maxHistoryCharacters = DefaultMaximumHistoryCharacters)
    {
        this.metadata = metadata ?? throw new ArgumentNullException(nameof(metadata));
        this.initialExplanation = initialExplanation ??
            throw new ArgumentNullException(nameof(initialExplanation));

        if (maxHistoryMessages < 2)
        {
            throw new ArgumentOutOfRangeException(nameof(maxHistoryMessages));
        }

        if (maxHistoryCharacters < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxHistoryCharacters));
        }

        this.maxHistoryMessages = maxHistoryMessages;
        this.maxHistoryCharacters = maxHistoryCharacters;
        focusedItems.Add(this.metadata);
    }

    public FileSystemItemMetadata ActiveMetadata => metadata;
    public FileExplanation ActiveExplanation => initialExplanation;
    public IReadOnlyList<FileSystemItemMetadata> FocusedItems => focusedItems;
    public IReadOnlyList<ChatMessage> Messages => messages;

    public string DeletionSafetySummary
    {
        get
        {
            DeletionGuidance guidance = initialExplanation.DeletionGuidance;
            return
                $"Verified conclusion: {guidance.Conclusion}; " +
                $"verified target: {guidance.Target}. " +
                $"{guidance.Explanation} {guidance.RecommendedAction}";
        }
    }

    public void SwitchFocus(
        FileSystemItemMetadata newMetadata,
        FileExplanation newExplanation)
    {
        ArgumentNullException.ThrowIfNull(newMetadata);
        ArgumentNullException.ThrowIfNull(newExplanation);

        metadata = newMetadata;
        initialExplanation = newExplanation;

        focusedItems.RemoveAll(item =>
            string.Equals(item.FullPath, newMetadata.FullPath, StringComparison.OrdinalIgnoreCase));
        focusedItems.Add(newMetadata);

        while (focusedItems.Count > MaximumFocusedItems)
        {
            focusedItems.RemoveAt(0);
        }
    }

    public void LoadHistory(IEnumerable<ChatMessage> priorMessages)
    {
        ArgumentNullException.ThrowIfNull(priorMessages);
        messages.Clear();
        foreach (ChatMessage msg in priorMessages)
        {
            if (!string.IsNullOrWhiteSpace(msg.Content))
            {
                messages.Add(msg with { Content = msg.Content.Trim() });
            }
        }
        TrimHistory();
    }

    public ConversationRequest CreateRequest(string userMessage)
    {
        string normalized = NormalizeUserMessage(userMessage);

        string[] previousPaths = focusedItems
            .Where(item => !string.Equals(item.FullPath, metadata.FullPath, StringComparison.OrdinalIgnoreCase))
            .Select(item => item.FullPath)
            .ToArray();

        return new ConversationRequest(
            metadata,
            initialExplanation,
            messages.ToArray(),
            normalized,
            previousPaths.Length > 0 ? previousPaths : null);
    }

    public void CompleteExchange(
        ConversationRequest request,
        string assistantResponse)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (string.IsNullOrWhiteSpace(assistantResponse))
        {
            throw new ArgumentException(
                "The assistant response cannot be empty.",
                nameof(assistantResponse));
        }

        messages.Add(new ChatMessage(ChatRole.User, request.UserMessage));
        messages.Add(new ChatMessage(ChatRole.Assistant, assistantResponse.Trim()));
        TrimHistory();
    }

    public static bool RequiresDeletionSafetyReminder(string question)
    {
        if (string.IsNullOrWhiteSpace(question))
        {
            return false;
        }

        return DeletionTerms.Any(term =>
            question.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    private static string NormalizeUserMessage(string userMessage)
    {
        if (string.IsNullOrWhiteSpace(userMessage))
        {
            throw new ArgumentException(
                "Enter a question before sending.",
                nameof(userMessage));
        }

        string normalized = userMessage.Trim();
        if (normalized.Length > MaximumUserMessageLength)
        {
            throw new ArgumentException(
                "Questions must be 2,000 characters or fewer.",
                nameof(userMessage));
        }

        return normalized;
    }

    private void TrimHistory()
    {
        while (messages.Count > 0 &&
               (messages.Count > maxHistoryMessages ||
                messages.Sum(message => message.Content.Length) > maxHistoryCharacters))
        {
            int removeCount = Math.Min(2, messages.Count);
            messages.RemoveRange(0, removeCount);
        }
    }
}
