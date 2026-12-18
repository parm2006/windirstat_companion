using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public sealed record ChatSessionRecord(
    string Id,
    string Title,
    DateTime CreatedUtc,
    DateTime UpdatedUtc,
    IReadOnlyList<string> FocusedPaths,
    IReadOnlyList<ChatMessage> Messages);

public sealed class ChatHistoryStore
{
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();
    private readonly string historyDirectory;

    public ChatHistoryStore(string? historyDirectory = null)
    {
        this.historyDirectory = !string.IsNullOrWhiteSpace(historyDirectory)
            ? historyDirectory
            : GetDefaultHistoryDirectory();
    }

    public string HistoryDirectory => historyDirectory;

    public static string GetDefaultHistoryDirectory() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "WinDirStatCompanion",
            "history");

    public void Save(ChatSessionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (string.IsNullOrWhiteSpace(record.Id))
        {
            throw new ArgumentException("Session ID cannot be empty.", nameof(record));
        }

        Directory.CreateDirectory(historyDirectory);
        string path = GetSessionFilePath(record.Id);
        string tempPath = path + $".{Guid.NewGuid():N}.tmp";

        try
        {
            string json = JsonSerializer.Serialize(record, JsonOptions);
            File.WriteAllText(tempPath, json, Encoding.UTF8);

            if (File.Exists(path))
            {
                try
                {
                    File.Replace(tempPath, path, null);
                }
                catch
                {
                    File.Move(tempPath, path, overwrite: true);
                }
            }
            else
            {
                File.Move(tempPath, path, overwrite: true);
            }
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
            catch
            {
            }
        }
    }

    public IReadOnlyList<ChatSessionRecord> ListSummaries(int limit = 30)
    {
        if (!Directory.Exists(historyDirectory))
        {
            return [];
        }

        var records = new List<ChatSessionRecord>();
        foreach (string file in Directory.EnumerateFiles(historyDirectory, "*.json"))
        {
            try
            {
                string json = File.ReadAllText(file);
                ChatSessionRecord? record = JsonSerializer.Deserialize<ChatSessionRecord>(json, JsonOptions);
                if (record is not null && !string.IsNullOrWhiteSpace(record.Id))
                {
                    records.Add(record);
                }
            }
            catch
            {
                // Skip unreadable or corrupt session files.
            }
        }

        return records
            .OrderByDescending(r => r.UpdatedUtc)
            .Take(Math.Max(1, limit))
            .ToArray();
    }

    public ChatSessionRecord? Load(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        string path = GetSessionFilePath(id);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            string json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<ChatSessionRecord>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public void Delete(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return;
        }

        try
        {
            string path = GetSessionFilePath(id);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private string GetSessionFilePath(string id)
    {
        string safeId = new string(
            id.Trim().Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_').ToArray());
        if (string.IsNullOrEmpty(safeId))
        {
            safeId = "session";
        }
        return Path.Combine(historyDirectory, $"{safeId}.json");
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}
