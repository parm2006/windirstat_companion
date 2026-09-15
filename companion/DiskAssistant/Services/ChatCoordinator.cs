using DiskAssistant.Models;

namespace DiskAssistant.Services;

public sealed record ChatTurnResult(
    string UserMessage,
    string AssistantMessage,
    bool ShowDeletionSafetyReminder,
    string DeletionSafetySummary);

public sealed class ChatCoordinator
{
    private readonly ConversationSession session;
    private readonly ILlmProvider provider;
    private int isSending;

    public ChatCoordinator(
        ConversationSession session,
        ILlmProvider provider)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));
        this.provider = provider ?? throw new ArgumentNullException(nameof(provider));
    }

    public bool IsSending => Volatile.Read(ref isSending) != 0;

    public async Task<ChatTurnResult> SendAsync(
        string userMessage,
        CancellationToken cancellationToken = default)
    {
        if (Interlocked.CompareExchange(ref isSending, 1, 0) != 0)
        {
            throw new InvalidOperationException(
                "Wait for the current answer before sending another question.");
        }

        try
        {
            ConversationRequest request = session.CreateRequest(userMessage);
            string response = await provider.ChatAsync(request, cancellationToken);
            bool showDeletionSafetyReminder =
                ConversationSession.RequiresDeletionSafetyReminder(request.UserMessage) ||
                request.PreviousMessages.Any(message =>
                    message.Role == ChatRole.User &&
                    ConversationSession.RequiresDeletionSafetyReminder(message.Content)) ||
                ConversationSession.RequiresDeletionSafetyReminder(response);
            session.CompleteExchange(request, response);

            return new ChatTurnResult(
                request.UserMessage,
                response,
                showDeletionSafetyReminder,
                session.DeletionSafetySummary);
        }
        finally
        {
            Interlocked.Exchange(ref isSending, 0);
        }
    }
}
