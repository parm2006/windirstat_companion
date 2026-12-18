using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace DiskAssistant.Services;

public static class MarkdownBlockRenderer
{
    private static readonly Brush DefaultTextBrush = new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xEF));
    private static readonly Brush CodeTextBrush = new SolidColorBrush(Color.FromRgb(0x9F, 0xD6, 0xA8));
    private static readonly Brush CodeBgBrush = new SolidColorBrush(Color.FromRgb(0x14, 0x16, 0x1A));
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas, Courier New");

    public static void ApplyFormattedText(TextBlock target, string markdown)
    {
        ArgumentNullException.ThrowIfNull(target);
        target.Inlines.Clear();

        if (string.IsNullOrEmpty(markdown))
        {
            return;
        }

        string[] lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (int lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            if (lineIndex > 0)
            {
                target.Inlines.Add(new LineBreak());
            }

            string line = lines[lineIndex];
            string trimmedStart = line.TrimStart();
            if (trimmedStart.StartsWith("- ", StringComparison.Ordinal) ||
                trimmedStart.StartsWith("* ", StringComparison.Ordinal))
            {
                int indentLength = line.Length - trimmedStart.Length;
                if (indentLength > 0)
                {
                    target.Inlines.Add(new Run(line[..indentLength]));
                }

                target.Inlines.Add(new Run("• ") { FontWeight = FontWeights.SemiBold });
                line = trimmedStart[2..];
            }

            AppendFormattedLine(target.Inlines, line);
        }
    }

    private static void AppendFormattedLine(InlineCollection inlines, string line)
    {
        int index = 0;
        while (index < line.Length)
        {
            int nextCode = line.IndexOf('`', index);
            int nextBold = line.IndexOf("**", index, StringComparison.Ordinal);

            int nextMarker = -1;
            bool isCode = false;
            if (nextCode >= 0 && (nextBold < 0 || nextCode < nextBold))
            {
                nextMarker = nextCode;
                isCode = true;
            }
            else if (nextBold >= 0)
            {
                nextMarker = nextBold;
            }

            if (nextMarker < 0)
            {
                inlines.Add(new Run(line[index..]));
                break;
            }

            if (nextMarker > index)
            {
                inlines.Add(new Run(line[index..nextMarker]));
            }

            if (isCode)
            {
                int endCode = line.IndexOf('`', nextMarker + 1);
                if (endCode < 0)
                {
                    inlines.Add(new Run(line[nextMarker..]));
                    break;
                }

                string codeText = line[(nextMarker + 1)..endCode];
                inlines.Add(new Run($" {codeText} ")
                {
                    FontFamily = MonoFont,
                    Foreground = CodeTextBrush,
                    Background = CodeBgBrush
                });
                index = endCode + 1;
            }
            else
            {
                int endBold = line.IndexOf("**", nextMarker + 2, StringComparison.Ordinal);
                if (endBold < 0)
                {
                    inlines.Add(new Run(line[nextMarker..]));
                    break;
                }

                string boldText = line[(nextMarker + 2)..endBold];
                inlines.Add(new Run(boldText)
                {
                    FontWeight = FontWeights.SemiBold,
                    Foreground = DefaultTextBrush
                });
                index = endBold + 2;
            }
        }
    }
}
