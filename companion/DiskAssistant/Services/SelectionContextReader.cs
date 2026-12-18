using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public static class SelectionContextReader
{
    public const long MaximumContextFileBytes = 1_048_576;

    public static WinDirStatSelectionContext ParseJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new InvalidDataException("WinDirStat supplied an empty context document.");
        }

        WinDirStatSelectionContext? context;
        try
        {
            context = JsonSerializer.Deserialize<WinDirStatSelectionContext>(json, JsonOptions);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("WinDirStat supplied malformed context JSON.", exception);
        }

        if (context is null)
        {
            throw new InvalidDataException("WinDirStat supplied an empty context document.");
        }

        Validate(context);
        return context;
    }

    private static readonly JsonSerializerOptions JsonOptions =
        CreateJsonOptions();

    public static WinDirStatSelectionContext ReadAndDelete(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidDataException(
                "The WinDirStat context-file path is missing.");
        }

        string contextPath = ValidateContextPath(path);

        try
        {
            var fileInfo = new FileInfo(contextPath);
            if (fileInfo.Length > MaximumContextFileBytes)
            {
                throw new InvalidDataException(
                    "The WinDirStat context file is too large.");
            }

            string json = File.ReadAllText(contextPath);

            WinDirStatSelectionContext? context;

            try
            {
                context =
                    JsonSerializer.Deserialize<WinDirStatSelectionContext>(
                        json,
                        JsonOptions);
            }
            catch (JsonException exception)
            {
                throw new InvalidDataException(
                    "WinDirStat supplied malformed context JSON.",
                    exception);
            }

            if (context is null)
            {
                throw new InvalidDataException(
                    "WinDirStat supplied an empty context document.");
            }

            Validate(context);
            return context;
        }
        finally
        {
            TryDelete(contextPath);
        }
    }

    private static string ValidateContextPath(string path)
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
            throw new InvalidDataException(
                "The WinDirStat context-file path is invalid.",
                exception);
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
            string.Equals(
                Path.GetExtension(fileName),
                ".tmp",
                StringComparison.OrdinalIgnoreCase);

        if (!isExpectedDirectory || !isExpectedName)
        {
            throw new InvalidDataException(
                "The supplied file is not a WinDirStat temporary context file.");
        }

        return fullPath;
    }

    private static void Validate(WinDirStatSelectionContext context)
    {
        if (context.SchemaVersion !=
            WinDirStatSelectionContext.CurrentSchemaVersion)
        {
            throw new InvalidDataException(
                $"Unsupported WinDirStat context schema version " +
                $"{context.SchemaVersion}.");
        }

        if (string.IsNullOrWhiteSpace(context.FullPath))
        {
            throw new InvalidDataException(
                "The WinDirStat context does not contain a selected path.");
        }

        if (string.IsNullOrWhiteSpace(context.Name))
        {
            throw new InvalidDataException(
                "The WinDirStat context does not contain an item name.");
        }

        if (context.LargestChildren.Count >
            WinDirStatSelectionContext.MaximumChildren)
        {
            throw new InvalidDataException(
                $"The WinDirStat context contains more than " +
                $"{WinDirStatSelectionContext.MaximumChildren} children.");
        }

        if (context.ImmediateChildCount < context.LargestChildren.Count)
        {
            throw new InvalidDataException(
                "The reported immediate-child count is smaller than " +
                "the supplied child list.");
        }

        ValidateFraction(context.ParentFraction, "parent fraction");
        ValidateFraction(context.AbsoluteFraction, "absolute fraction");

        foreach (WinDirStatChildContext child in context.LargestChildren)
        {
            if (string.IsNullOrWhiteSpace(child.FullPath) ||
                string.IsNullOrWhiteSpace(child.Name))
            {
                throw new InvalidDataException(
                    "A WinDirStat child entry has no path or name.");
            }

            ValidateFraction(child.ParentFraction, "child parent fraction");
            ValidateFraction(
                child.AbsoluteFraction,
                "child absolute fraction");
        }
    }

    private static void ValidateFraction(double value, string name)
    {
        if (double.IsNaN(value) ||
            double.IsInfinity(value) ||
            value < 0 ||
            value > 1)
        {
            throw new InvalidDataException(
                $"The WinDirStat {name} must be between 0 and 1.");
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
            // Reading the context matters more than cleaning a stale
            // temporary file. WinDirStat uses a recognizable filename prefix.
        }
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(
            JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = true
        };

        options.Converters.Add(
            new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));

        return options;
    }
}
