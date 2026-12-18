using System.Text;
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
            return CommitTurn(request, response);
        }
        finally
        {
            Interlocked.Exchange(ref isSending, 0);
        }
    }

    public async Task<ChatTurnResult> SendStreamingAsync(
        string userMessage,
        Action<string> onDelta,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(onDelta);

        if (Interlocked.CompareExchange(ref isSending, 1, 0) != 0)
        {
            throw new InvalidOperationException(
                "Wait for the current answer before sending another question.");
        }

        try
        {
            ConversationRequest request = session.CreateRequest(userMessage);
            var accumulated = new StringBuilder();

            await foreach (string delta in provider.StreamChatAsync(request, cancellationToken))
            {
                if (string.IsNullOrEmpty(delta))
                {
                    continue;
                }

                accumulated.Append(delta);
                onDelta(delta);
            }

            string response = accumulated.ToString().Trim();
            return CommitTurn(request, response);
        }
        finally
        {
            Interlocked.Exchange(ref isSending, 0);
        }
    }

    private ChatTurnResult CommitTurn(ConversationRequest request, string response)
    {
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
}
