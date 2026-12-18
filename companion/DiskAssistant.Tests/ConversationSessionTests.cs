using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class ConversationSessionTests
{
    [Fact]
    public void CreateRequest_retains_verified_context_and_initial_explanation()
    {
        FileSystemItemMetadata metadata = CreateMetadata();
        FileExplanation explanation = CreateExplanation();
        var session = new ConversationSession(metadata, explanation);

        ConversationRequest request = session.CreateRequest("  What made this file?  ");

        Assert.Same(metadata, request.Metadata);
        Assert.Same(explanation, request.InitialExplanation);
        Assert.Equal("What made this file?", request.UserMessage);
        Assert.Empty(request.PreviousMessages);
    }

    [Fact]
    public void CompleteExchange_makes_successful_turn_available_to_next_request()
    {
        var session = new ConversationSession(CreateMetadata(), CreateExplanation());
        ConversationRequest first = session.CreateRequest("What made this file?");

        session.CompleteExchange(first, "It was probably exported by an image editor.");
        ConversationRequest second = session.CreateRequest("Which editor?");

        Assert.Collection(
            second.PreviousMessages,
            message =>
            {
                Assert.Equal(ChatRole.User, message.Role);
                Assert.Equal("What made this file?", message.Content);
            },
            message =>
            {
                Assert.Equal(ChatRole.Assistant, message.Role);
                Assert.Contains("image editor", message.Content);
            });
    }

    [Fact]
    public void Uncompleted_request_does_not_enter_history()
    {
        var session = new ConversationSession(CreateMetadata(), CreateExplanation());
        _ = session.CreateRequest("This request fails");

        ConversationRequest retry = session.CreateRequest("Try something else");

        Assert.Empty(retry.PreviousMessages);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void CreateRequest_rejects_blank_messages(string input)
    {
        var session = new ConversationSession(CreateMetadata(), CreateExplanation());

        Assert.Throws<ArgumentException>(() => session.CreateRequest(input));
    }

    [Fact]
    public void CreateRequest_rejects_messages_over_2000_characters()
    {
        var session = new ConversationSession(CreateMetadata(), CreateExplanation());

        ArgumentException exception = Assert.Throws<ArgumentException>(
            () => session.CreateRequest(new string('x', 2001)));

        Assert.Contains("2,000", exception.Message);
    }

    [Fact]
    public void CompleteExchange_trims_oldest_whole_turns_to_message_limit()
    {
        var session = new ConversationSession(
            CreateMetadata(),
            CreateExplanation(),
            maxHistoryMessages: 4,
            maxHistoryCharacters: 10_000);

        Complete(session, "question one", "answer one");
        Complete(session, "question two", "answer two");
        Complete(session, "question three", "answer three");

        ConversationRequest request = session.CreateRequest("next");

        Assert.Equal(4, request.PreviousMessages.Count);
        Assert.DoesNotContain(request.PreviousMessages, message => message.Content.Contains("one"));
        Assert.Equal("question two", request.PreviousMessages[0].Content);
        Assert.Equal("answer three", request.PreviousMessages[^1].Content);
    }

    [Fact]
    public void CompleteExchange_trims_oldest_whole_turns_to_character_limit()
    {
        var session = new ConversationSession(
            CreateMetadata(),
            CreateExplanation(),
            maxHistoryMessages: 20,
            maxHistoryCharacters: 30);

        Complete(session, "old question", "old answer");
        Complete(session, "new question", "new answer");

        ConversationRequest request = session.CreateRequest("next");

        Assert.Collection(
            request.PreviousMessages,
            message => Assert.Equal("new question", message.Content),
            message => Assert.Equal("new answer", message.Content));
    }

    [Theory]
    [InlineData("Can I delete this?")]
    [InlineData("What are the risks of deletion?")]
    [InlineData("Is it safe to remove?")]
    [InlineData("Would removal break anything?")]
    [InlineData("How should I clean this up?")]
    [InlineData("Can I erase or trash it?")]
    [InlineData("How do I get rid of it and free space?")]
    public void RequiresDeletionSafetyReminder_detects_cleanup_questions(string question)
    {
        Assert.True(ConversationSession.RequiresDeletionSafetyReminder(question));
    }

    [Fact]
    public void DeletionSafetySummary_uses_deterministic_initial_guidance()
    {
        var session = new ConversationSession(CreateMetadata(), CreateExplanation());

        Assert.Contains("InsufficientEvidence", session.DeletionSafetySummary);
        Assert.Contains("None", session.DeletionSafetySummary);
        Assert.Contains("Verify the item", session.DeletionSafetySummary);
    }

    [Fact]
    public void SwitchFocus_preserves_chat_history_and_tracks_previously_focused_paths()
    {
        FileSystemItemMetadata firstMeta = CreateMetadata();
        var session = new ConversationSession(firstMeta, CreateExplanation());
        Complete(session, "What made image.png?", "An image editor.");

        var secondMeta = new FileSystemItemMetadata(
            @"C:\Projects\app\node_modules",
            "node_modules",
            string.Empty,
            true,
            null,
            FileAttributes.Directory,
            DateTime.UnixEpoch,
            DateTime.UnixEpoch,
            CloudFileState.Local);

        session.SwitchFocus(secondMeta, CreateExplanation());
        ConversationRequest request = session.CreateRequest("Compare it with the previous file");

        Assert.Equal(@"C:\Projects\app\node_modules", request.Metadata.FullPath);
        Assert.Equal(2, request.PreviousMessages.Count);
        Assert.NotNull(request.PreviouslyFocusedPaths);
        Assert.Contains(@"D:\Downloads\image.png", request.PreviouslyFocusedPaths!);
        Assert.Equal(2, session.FocusedItems.Count);
    }

    private static void Complete(
        ConversationSession session,
        string question,
        string answer)
    {
        ConversationRequest request = session.CreateRequest(question);
        session.CompleteExchange(request, answer);
    }

    private static FileSystemItemMetadata CreateMetadata() => new(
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
        true);

    private static FileExplanation CreateExplanation() => new(
        "An image file",
        "Stores an image",
        "low",
        "Unknown",
        "Image viewers",
        "No verified dependency",
        [],
        "Its origin is unknown",
        new DeletionGuidance(
            DeletionLevel.NoDeletionRecommended,
            DeletionConclusion.InsufficientEvidence,
            DeletionTarget.None,
            "Deletion safety is not established.",
            "Verify the item before deleting it.",
            [],
            [],
            []));
}
