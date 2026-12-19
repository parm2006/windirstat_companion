using System.Text.RegularExpressions;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public sealed record RedactionResult(
    FileSystemItemMetadata RedactedMetadata,
    IReadOnlyList<string> RedactedCategories);

public sealed partial class MetadataRedactor
{
    private static readonly HashSet<string> SharedWindowsProfileFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Public",
        "Default",
        "Default User",
        "All Users"
    };

    private readonly string currentUserName;
    private readonly string machineName;
    private readonly Regex? currentUserRegex;
    private readonly Regex? machineNameRegex;

    public MetadataRedactor(string? currentUserName = null, string? machineName = null)
    {
        this.currentUserName = (currentUserName ?? Environment.UserName).Trim();
        this.machineName = (machineName ?? Environment.MachineName).Trim();

        if (this.currentUserName.Length >= 3)
        {
            currentUserRegex = new Regex(
                $@"(?<![A-Za-z0-9]){Regex.Escape(this.currentUserName)}(?![A-Za-z0-9])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        if (this.machineName.Length >= 3)
        {
            machineNameRegex = new Regex(
                $@"(?<![A-Za-z0-9]){Regex.Escape(this.machineName)}(?![A-Za-z0-9])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
    }

    public string RedactText(string input, ISet<string>? categories = null)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        string text = input;

        // 1. UNC hostnames: \\server\share -> \\<HOST>\share (ignore \\.\ and \\?\)
        text = UncHostRegex().Replace(text, match =>
        {
            categories?.Add("uncHost");
            return $@"\\<HOST>\{match.Groups[2].Value}";
        });

        // 2. Windows user profile folders: C:\Users\<name>\... -> C:\Users\<USER>\...
        text = WindowsUserProfileRegex().Replace(text, match =>
        {
            string folder = match.Groups[2].Value;
            if (SharedWindowsProfileFolders.Contains(folder))
            {
                return match.Value;
            }

            categories?.Add("windowsUsername");
            return $"{match.Groups[1].Value}<USER>";
        });

        // 3. Current Windows username anywhere as a segment/word (when >= 3 chars)
        if (currentUserRegex is not null)
        {
            text = currentUserRegex.Replace(text, _ =>
            {
                categories?.Add("windowsUsername");
                return "<USER>";
            });
        }

        // 4. Machine name anywhere as a segment/word (when >= 3 chars)
        if (machineNameRegex is not null)
        {
            text = machineNameRegex.Replace(text, _ =>
            {
                categories?.Add("machineName");
                return "<MACHINE>";
            });
        }

        // 5. Email addresses (preserve trailing common file extensions like .pdf/.txt)
        text = EmailRegex().Replace(text, match =>
        {
            categories?.Add("email");
            string value = match.Value;
            Match extMatch = TrailingFileExtensionRegex().Match(value);
            if (extMatch.Success)
            {
                string withoutExt = value[..extMatch.Index];
                int atIndex = withoutExt.IndexOf('@');
                if (atIndex > 0 && withoutExt[(atIndex + 1)..].Contains('.'))
                {
                    return "<EMAIL>" + extMatch.Value;
                }
            }

            return "<EMAIL>";
        });

        // 6. Non-loopback IPv4 addresses
        text = Ipv4Regex().Replace(text, match =>
        {
            string ip = match.Value;
            if (ip is "127.0.0.1" or "0.0.0.0")
            {
                return ip;
            }

            categories?.Add("ipAddress");
            return "<IP>";
        });

        // 7. Secret-like tokens and API keys (run keyed hex tokens before prefix tokens)
        text = KeyedHexSecretRegex().Replace(text, match =>
        {
            categories?.Add("secretToken");
            return $"{match.Groups[1].Value}<TOKEN>";
        });

        text = SecretTokenRegex().Replace(text, _ =>
        {
            categories?.Add("secretToken");
            return "<TOKEN>";
        });

        return text;
    }

    public string RestoreRedactedText(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return input;
        }

        string text = input;
        if (!string.IsNullOrEmpty(currentUserName))
        {
            text = text
                .Replace("<USER>", currentUserName, StringComparison.Ordinal)
                .Replace("\\u003cUSER\\u003e", currentUserName, StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrEmpty(machineName))
        {
            // shortcut: <HOST> restores to local machineName; non-local UNC hosts need a per-session host map if tool calls ever target remote shares.
            text = text
                .Replace("<MACHINE>", machineName, StringComparison.Ordinal)
                .Replace("\\u003cMACHINE\\u003e", machineName, StringComparison.OrdinalIgnoreCase)
                .Replace("<HOST>", machineName, StringComparison.Ordinal)
                .Replace("\\u003cHOST\\u003e", machineName, StringComparison.OrdinalIgnoreCase);
        }

        return text;
    }

    public RedactionResult Redact(FileSystemItemMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        var categories = new HashSet<string>(StringComparer.Ordinal);
        string redactedPath = RedactText(metadata.FullPath, categories);
        string redactedName = RedactText(metadata.Name, categories);

        WinDirStatSelectionContext? redactedContext = null;
        if (metadata.WinDirStatContext is not null)
        {
            WinDirStatSelectionContext ctx = metadata.WinDirStatContext;
            IReadOnlyList<WinDirStatChildContext> redactedChildren = ctx.LargestChildren
                .Select(child => child with
                {
                    FullPath = RedactText(child.FullPath, categories),
                    Name = RedactText(child.Name, categories)
                })
                .ToArray();

            redactedContext = ctx with
            {
                FullPath = RedactText(ctx.FullPath, categories),
                Name = RedactText(ctx.Name, categories),
                LargestChildren = redactedChildren
            };
        }

        FileSystemItemMetadata redactedMetadata = metadata with
        {
            FullPath = redactedPath,
            Name = redactedName,
            WinDirStatContext = redactedContext
        };

        return new RedactionResult(
            redactedMetadata,
            categories.OrderBy(c => c, StringComparer.Ordinal).ToArray());
    }

    public ConversationRequest RedactConversationRequest(ConversationRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        RedactionResult metadataResult = Redact(request.Metadata);
        FileExplanation exp = request.InitialExplanation;
        DeletionGuidance dg = exp.DeletionGuidance;

        FileExplanation redactedExplanation = exp with
        {
            Summary = RedactText(exp.Summary),
            Purpose = RedactText(exp.Purpose),
            Importance = RedactText(exp.Importance),
            LikelyCreatedBy = RedactText(exp.LikelyCreatedBy),
            OpenedBy = RedactText(exp.OpenedBy),
            CurrentlyRequiredBy = RedactText(exp.CurrentlyRequiredBy),
            Evidence = exp.Evidence.Select(item => RedactText(item)).ToArray(),
            Uncertainty = RedactText(exp.Uncertainty),
            DeletionGuidance = dg with
            {
                Explanation = RedactText(dg.Explanation),
                RecommendedAction = RedactText(dg.RecommendedAction),
                PossibleEffects = dg.PossibleEffects.Select(item => RedactText(item)).ToArray(),
                Evidence = dg.Evidence.Select(item => RedactText(item)).ToArray(),
                Sources = dg.Sources.Select(item => RedactText(item)).ToArray()
            }
        };

        IReadOnlyList<ChatMessage> redactedHistory = request.PreviousMessages
            .Select(msg => msg with { Content = RedactText(msg.Content) })
            .ToArray();

        IReadOnlyList<string>? redactedPreviousPaths = request.PreviouslyFocusedPaths?
            .Select(p => RedactText(p))
            .ToArray();

        return new ConversationRequest(
            metadataResult.RedactedMetadata,
            redactedExplanation,
            redactedHistory,
            RedactText(request.UserMessage),
            redactedPreviousPaths);
    }

    [GeneratedRegex(@"(?<![\\:])\\\\(?![.?](?:\\|$))([^\\/:*?""<>|\r\n]+)\\([^\\/:*?""<>|\r\n]+)")]
    private static partial Regex UncHostRegex();

    [GeneratedRegex(@"(\b[A-Za-z]:\\Users\\)([^\\/:*?""<>|\r\n]+)", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsUserProfileRegex();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\.(?:pdf|txt|log|csv|json|xml|png|jpg|jpeg|zip|7z|rar|docx?|xlsx?|pptx?|md|html?|eml|msg|bak|tmp|dat)$", RegexOptions.IgnoreCase)]
    private static partial Regex TrailingFileExtensionRegex();

    [GeneratedRegex(@"\b(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(?:\.(?:25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3}\b")]
    private static partial Regex Ipv4Regex();

    [GeneratedRegex(@"(?:sk-[A-Za-z0-9_\-]{16,}|AIza[A-Za-z0-9_\-]{20,}|gh[pousr]_[A-Za-z0-9]{20,}|xox[baprs]-[A-Za-z0-9\-]{10,}|AKIA[0-9A-Z]{16}|eyJ[A-Za-z0-9_\-]+\.eyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+)")]
    private static partial Regex SecretTokenRegex();

    [GeneratedRegex(@"(?i)((?:key|token|secret|auth|pwd|pass)[=_\-])[A-Fa-f0-9]{32,}\b")]
    private static partial Regex KeyedHexSecretRegex();
}
