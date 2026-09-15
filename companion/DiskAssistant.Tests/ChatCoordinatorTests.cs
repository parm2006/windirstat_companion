using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class ChatCoordinatorTests
{
    [Fact]
    public async Task SendAsync_rejects_second_send_while_first_is_running()
    {
        var release = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new FakeProvider((_, _) => release.Task);
        var coordinator = new ChatCoordinator(CreateSession(), provider);

        Task<ChatTurnResult> first = coordinator.SendAsync("First question");
        await provider.RequestStarted.Task;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => coordinator.SendAsync("Second question"));

        release.SetResult("First answer");
        await first;
    }

    [Fact]
    public async Task SendAsync_commits_successful_exchange_and_marks_deletion_questions()
    {
        var provider = new FakeProvider((_, _) => Task.FromResult("Use caution."));
        ConversationSession session = CreateSession();
        var coordinator = new ChatCoordinator(session, provider);

        ChatTurnResult result = await coordinator.SendAsync("Can I delete this?");

        Assert.Equal("Can I delete this?", result.UserMessage);
        Assert.Equal("Use caution.", result.AssistantMessage);
        Assert.True(result.ShowDeletionSafetyReminder);
        Assert.Contains("InsufficientEvidence", result.DeletionSafetySummary);
        Assert.Equal(2, session.CreateRequest("next").PreviousMessages.Count);
    }

    [Fact]
    public async Task SendAsync_failure_leaves_history_unchanged_and_allows_retry()
    {
        int attempts = 0;
        var provider = new FakeProvider((_, _) =>
        {
            attempts++;
            return attempts == 1
                ? Task.FromException<string>(new LlmConnectionException(
                    "offline",
                    new HttpRequestException("offline")))
                : Task.FromResult("Recovered answer");
        });
        ConversationSession session = CreateSession();
        var coordinator = new ChatCoordinator(session, provider);

        await Assert.ThrowsAsync<LlmConnectionException>(
            () => coordinator.SendAsync("Try once"));
        Assert.Empty(session.CreateRequest("inspect").PreviousMessages);

        ChatTurnResult retry = await coordinator.SendAsync("Try again");

        Assert.Equal("Recovered answer", retry.AssistantMessage);
        Assert.Equal(2, session.CreateRequest("inspect").PreviousMessages.Count);
    }

    [Fact]
    public async Task SendAsync_keeps_safety_reminder_for_contextual_follow_up()
    {
        var provider = new FakeProvider((_, _) => Task.FromResult("Use caution."));
        var coordinator = new ChatCoordinator(CreateSession(), provider);

        await coordinator.SendAsync("What are the risks of deletion?");
        ChatTurnResult followUp = await coordinator.SendAsync("What about this one?");

        Assert.True(followUp.ShowDeletionSafetyReminder);
    }

    [Fact]
    public async Task SendAsync_shows_safety_when_answer_introduces_removal_advice()
    {
        var provider = new FakeProvider((_, _) =>
            Task.FromResult("You could remove it to save space."));
        var coordinator = new ChatCoordinator(CreateSession(), provider);

        ChatTurnResult result = await coordinator.SendAsync("What should I do?");

        Assert.True(result.ShowDeletionSafetyReminder);
    }

    private static ConversationSession CreateSession() => new(
        new FileSystemItemMetadata(
            @"D:\Downloads\image.png",
            "image.png",
            ".png",
            false,
            100,
            FileAttributes.Archive,
            DateTime.UnixEpoch,
            DateTime.UnixEpoch,
            CloudFileState.Local,
            FileContentKind.Image,
            true),
        new FileExplanation(
            "An image",
            "Stores an image",
            "low",
            "Unknown",
            "Image viewer",
            "No verified dependency",
            [],
            "Unknown origin",
            new DeletionGuidance(
                DeletionLevel.NoDeletionRecommended,
                DeletionConclusion.InsufficientEvidence,
                DeletionTarget.None,
                "Deletion safety is not established.",
                "Verify before deleting.",
                [],
                [],
                [])));

    private sealed class FakeProvider(
        Func<ConversationRequest, CancellationToken, Task<string>> chat) : ILlmProvider
    {
        public TaskCompletionSource RequestStarted { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<string> ChatAsync(
            ConversationRequest request,
            CancellationToken cancellationToken = default)
        {
            RequestStarted.TrySetResult();
            return chat(request, cancellationToken);
        }

        public Task<FileExplanation> ExplainAsync(
            FileSystemItemMetadata metadata,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task ReleaseModelAsync(
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
