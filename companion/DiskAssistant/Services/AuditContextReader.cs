using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public static class AuditContextReader
{
    public const long MaximumContextFileBytes = 2_097_152;

    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    public static WinDirStatAuditContext ReadAndDelete(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidDataException("The WinDirStat audit-file path is missing.");
        }

        string fullPath = ValidateTempPath(path);

        try
        {
            var info = new FileInfo(fullPath);
            if (info.Length > MaximumContextFileBytes)
            {
                throw new InvalidDataException("The WinDirStat audit context file is too large.");
            }

            string json = File.ReadAllText(fullPath);
            return ParseJson(json);
        }
        finally
        {
            TryDelete(fullPath);
        }
    }

    public static WinDirStatAuditContext ParseJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidDataException("WinDirStat supplied an empty audit document.");
        }

        WinDirStatAuditContext? context;
        try
        {
            context = JsonSerializer.Deserialize<WinDirStatAuditContext>(json, JsonOptions);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("WinDirStat supplied malformed audit JSON.", exception);
        }

        if (context is null)
        {
            throw new InvalidDataException("WinDirStat supplied an empty audit document.");
        }

        Validate(context);
        return context;
    }

    private static string ValidateTempPath(string path)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception exception) when (
            exception is ArgumentException or
            NotSupportedException or
            PathTooLongException)
        {
            throw new InvalidDataException("The WinDirStat audit-file path is invalid.", exception);
        }

        string tempDirectory = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(Path.GetTempPath()));
        string? parentDirectory = Path.GetDirectoryName(fullPath);
        string fileName = Path.GetFileName(fullPath);

        bool isExpectedDirectory = string.Equals(
            Path.TrimEndingDirectorySeparator(parentDirectory ?? string.Empty),
            tempDirectory,
            StringComparison.OrdinalIgnoreCase);
        bool isExpectedName =
            fileName.StartsWith("WDA", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(Path.GetExtension(fileName), ".tmp", StringComparison.OrdinalIgnoreCase);

        if (!isExpectedDirectory || !isExpectedName)
        {
            throw new InvalidDataException("The supplied file is not a WinDirStat temporary audit file.");
        }

        return fullPath;
    }

    private static void Validate(WinDirStatAuditContext context)
    {
        if (context.SchemaVersion != WinDirStatAuditContext.CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                $"Unsupported WinDirStat audit schema version {context.SchemaVersion}.");
        }

        if (string.IsNullOrWhiteSpace(context.RootPath))
        {
            throw new InvalidDataException("The WinDirStat audit context has no root path.");
        }

        if (context.TopItems.Count > WinDirStatAuditContext.MaximumTopItems)
        {
            throw new InvalidDataException(
                $"The WinDirStat audit context contains more than {WinDirStatAuditContext.MaximumTopItems} items.");
        }

        foreach (WinDirStatAuditItem item in context.TopItems)
        {
            if (string.IsNullOrWhiteSpace(item.FullPath) || string.IsNullOrWhiteSpace(item.Name))
            {
                throw new InvalidDataException("A WinDirStat audit entry has no path or name.");
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = true
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }
}
