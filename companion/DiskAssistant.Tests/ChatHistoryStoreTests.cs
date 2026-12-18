using System.IO;
using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class ChatHistoryStoreTests
{
    [Fact]
    public void Save_ListSummaries_Load_and_Delete_work_end_to_end()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"ChatHistoryTest-{Guid.NewGuid():N}");
        try
        {
            var store = new ChatHistoryStore(tempDir);
            DateTime t1 = new(2026, 12, 16, 10, 0, 0, DateTimeKind.Utc);
            DateTime t2 = new(2026, 12, 16, 11, 0, 0, DateTimeKind.Utc);

            store.Save(new ChatSessionRecord(
                "sess-1",
                "DXCache",
                t1,
                t1,
                [@"C:\Users\alexdev\AppData\Local\NVIDIA\DXCache"],
                [new ChatMessage(ChatRole.User, "Can I clear this?")]));

            store.Save(new ChatSessionRecord(
                "sess-2",
                "node_modules (+1 more)",
                t1,
                t2,
                [@"C:\Projects\app\node_modules", @"C:\Projects\app\.venv"],
                [
                    new ChatMessage(ChatRole.User, "Which is safer to remove?"),
                    new ChatMessage(ChatRole.Assistant, "Both can be rebuilt.")
                ]));

            IReadOnlyList<ChatSessionRecord> summaries = store.ListSummaries();
            Assert.Equal(2, summaries.Count);
            Assert.Equal("sess-2", summaries[0].Id);
            Assert.Equal("sess-1", summaries[1].Id);

            ChatSessionRecord? loaded = store.Load("sess-2");
            Assert.NotNull(loaded);
            Assert.Equal(2, loaded.FocusedPaths.Count);
            Assert.Equal(2, loaded.Messages.Count);

            store.Delete("sess-1");
            Assert.Single(store.ListSummaries());
            Assert.Null(store.Load("sess-1"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
