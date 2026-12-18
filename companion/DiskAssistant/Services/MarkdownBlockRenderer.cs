using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace DiskAssistant.Services;

public abstract record MarkdownBlock;

public sealed record MarkdownHeadingBlock(int Level, string Text) : MarkdownBlock;

public sealed record MarkdownParagraphBlock(string Text) : MarkdownBlock;

public sealed record MarkdownListBlock(IReadOnlyList<(string Marker, string Text)> Items) : MarkdownBlock;

public sealed record MarkdownCodeBlock(string Language, string Code) : MarkdownBlock;

public static class MarkdownBlockRenderer
{
    private static readonly Brush DefaultTextBrush = new SolidColorBrush(Color.FromRgb(0xEC, 0xEC, 0xEF));
    private static readonly Brush SecondaryTextBrush = new SolidColorBrush(Color.FromRgb(0xB8, 0xB8, 0xC2));
    private static readonly Brush CodeTextBrush = new SolidColorBrush(Color.FromRgb(0x9F, 0xD6, 0xA8));
    private static readonly Brush CodeBgBrush = new SolidColorBrush(Color.FromRgb(0x14, 0x16, 0x1A));
    private static readonly Brush CodeBlockBgBrush = new SolidColorBrush(Color.FromRgb(0x11, 0x11, 0x15));
    private static readonly Brush CodeBlockBorderBrush = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x32));
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas, Courier New");

    public static IReadOnlyList<MarkdownBlock> ParseBlocks(string markdown)
    {
        if (string.IsNullOrEmpty(markdown))
        {
            return Array.Empty<MarkdownBlock>();
        }

        string[] lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var blocks = new List<MarkdownBlock>();
        var paragraphLines = new List<string>();
        var listItems = new List<(string Marker, string Text)>();

        void FlushParagraph()
        {
            if (paragraphLines.Count > 0)
            {
                blocks.Add(new MarkdownParagraphBlock(string.Join("\n", paragraphLines)));
                paragraphLines.Clear();
            }
        }

        void FlushList()
        {
            if (listItems.Count > 0)
            {
                blocks.Add(new MarkdownListBlock(listItems.ToArray()));
                listItems.Clear();
            }
        }

        int i = 0;
        while (i < lines.Length)
        {
            string line = lines[i];
            string trimmed = line.TrimStart();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                FlushParagraph();
                FlushList();

                string lang = trimmed[3..].Trim();
                var codeSb = new StringBuilder();
                i++;
                while (i < lines.Length && !lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    if (codeSb.Length > 0)
                    {
                        codeSb.Append('\n');
                    }
                    codeSb.Append(lines[i]);
                    i++;
                }

                blocks.Add(new MarkdownCodeBlock(lang, codeSb.ToString()));
                i++; // skip closing ```
                continue;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                FlushParagraph();
                FlushList();
                i++;
                continue;
            }

            if (TryParseHeading(trimmed, out int level, out string headingText))
            {
                FlushParagraph();
                FlushList();
                blocks.Add(new MarkdownHeadingBlock(level, headingText));
                i++;
                continue;
            }

            if (TryParseListItem(trimmed, out string marker, out string itemText))
            {
                FlushParagraph();
                listItems.Add((marker, itemText));
                i++;
                continue;
            }

            FlushList();
            paragraphLines.Add(line);
            i++;
        }

        FlushParagraph();
        FlushList();
        return blocks;
    }

    public static UIElement BuildBlocks(string markdown)
    {
        var container = new StackPanel();
        IReadOnlyList<MarkdownBlock> blocks = ParseBlocks(markdown);
        if (blocks.Count == 0)
        {
            return container;
        }

        for (int idx = 0; idx < blocks.Count; idx++)
        {
            bool isLast = idx == blocks.Count - 1;
            Thickness spacing = isLast ? new Thickness(0) : new Thickness(0, 0, 0, 7);

            switch (blocks[idx])
            {
                case MarkdownHeadingBlock heading:
                {
                    var tb = new TextBlock
                    {
                        FontSize = heading.Level switch { 1 => 14.5, 2 => 13.5, _ => 12.5 },
                        FontWeight = FontWeights.SemiBold,
                        Foreground = DefaultTextBrush,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = spacing
                    };
                    AppendFormattedLine(tb.Inlines, heading.Text);
                    container.Children.Add(tb);
                    break;
                }

                case MarkdownParagraphBlock para:
                {
                    var tb = new TextBlock
                    {
                        FontSize = 12.2,
                        LineHeight = 18.5,
                        Foreground = DefaultTextBrush,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = spacing
                    };
                    ApplyInlineMultiline(tb.Inlines, para.Text);
                    container.Children.Add(tb);
                    break;
                }

                case MarkdownListBlock list:
                {
                    var listStack = new StackPanel { Margin = spacing };
                    foreach ((string marker, string text) in list.Items)
                    {
                        var row = new Grid { Margin = new Thickness(0, 0, 0, 3) };
                        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
                        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                        var bullet = new TextBlock
                        {
                            Text = marker,
                            FontSize = 12,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = SecondaryTextBrush,
                            VerticalAlignment = VerticalAlignment.Top
                        };
                        Grid.SetColumn(bullet, 0);
                        row.Children.Add(bullet);

                        var itemTb = new TextBlock
                        {
                            FontSize = 12.2,
                            LineHeight = 18,
                            Foreground = DefaultTextBrush,
                            TextWrapping = TextWrapping.Wrap
                        };
                        AppendFormattedLine(itemTb.Inlines, text);
                        Grid.SetColumn(itemTb, 1);
                        row.Children.Add(itemTb);

                        listStack.Children.Add(row);
                    }
                    container.Children.Add(listStack);
                    break;
                }

                case MarkdownCodeBlock code:
                {
                    container.Children.Add(BuildCodeBlockElement(code, spacing));
                    break;
                }
            }
        }

        return container;
    }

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

    private static UIElement BuildCodeBlockElement(MarkdownCodeBlock code, Thickness margin)
    {
        var outer = new Border
        {
            Background = CodeBlockBgBrush,
            BorderBrush = CodeBlockBorderBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Margin = margin
        };

        var stack = new StackPanel();
        var header = new Grid
        {
            Background = new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x1E)),
            Margin = new Thickness(0)
        };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var langText = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(code.Language) ? "code" : code.Language,
            FontFamily = MonoFont,
            FontSize = 10.5,
            Foreground = new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x94)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(9, 4, 8, 4)
        };
        Grid.SetColumn(langText, 0);
        header.Children.Add(langText);

        var copyBtn = new Button
        {
            Content = "Copy",
            FontSize = 10.5,
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0, 2, 6, 2),
            Background = new SolidColorBrush(Color.FromRgb(0x22, 0x22, 0x2A)),
            Foreground = SecondaryTextBrush,
            BorderBrush = CodeBlockBorderBrush,
            BorderThickness = new Thickness(1),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        copyBtn.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(code.Code);
                copyBtn.Content = "Copied";
            }
            catch { }
        };
        Grid.SetColumn(copyBtn, 1);
        header.Children.Add(copyBtn);
        stack.Children.Add(header);

        var codeBox = new TextBox
        {
            Text = code.Code,
            IsReadOnly = true,
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = CodeTextBrush,
            FontFamily = MonoFont,
            FontSize = 11.2,
            Padding = new Thickness(9, 7, 9, 8),
            TextWrapping = TextWrapping.NoWrap,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        stack.Children.Add(codeBox);

        outer.Child = stack;
        return outer;
    }

    private static bool TryParseHeading(string trimmedLine, out int level, out string text)
    {
        level = 0;
        text = string.Empty;

        int hashes = 0;
        while (hashes < trimmedLine.Length && hashes < 4 && trimmedLine[hashes] == '#')
        {
            hashes++;
        }

        if (hashes is >= 1 and <= 3 &&
            trimmedLine.Length > hashes &&
            trimmedLine[hashes] == ' ')
        {
            level = hashes;
            text = trimmedLine[(hashes + 1)..].Trim();
            return text.Length > 0;
        }

        return false;
    }

    private static bool TryParseListItem(string trimmedLine, out string marker, out string text)
    {
        marker = string.Empty;
        text = string.Empty;

        if (trimmedLine.StartsWith("- ", StringComparison.Ordinal) ||
            trimmedLine.StartsWith("* ", StringComparison.Ordinal))
        {
            marker = "•";
            text = trimmedLine[2..];
            return true;
        }

        int dotIdx = trimmedLine.IndexOf(". ", StringComparison.Ordinal);
        if (dotIdx is >= 1 and <= 3)
        {
            ReadOnlySpan<char> prefix = trimmedLine.AsSpan(0, dotIdx);
            bool allDigits = true;
            foreach (char ch in prefix)
            {
                if (!char.IsDigit(ch))
                {
                    allDigits = false;
                    break;
                }
            }

            if (allDigits)
            {
                marker = trimmedLine[..(dotIdx + 1)];
                text = trimmedLine[(dotIdx + 2)..];
                return true;
            }
        }

        return false;
    }

    private static void ApplyInlineMultiline(InlineCollection inlines, string text)
    {
        string[] lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (i > 0)
            {
                inlines.Add(new LineBreak());
            }
            AppendFormattedLine(inlines, lines[i]);
        }
    }

    private static void AppendFormattedLine(InlineCollection inlines, string line)
    {
        int index = 0;
        while (index < line.Length)
        {
            int nextCode = line.IndexOf('`', index);
            int nextBold = line.IndexOf("**", index, StringComparison.Ordinal);
            int nextItalic = FindSingleStarItalic(line, index);

            int nextMarker = -1;
            int kind = 0; // 1=code, 2=bold, 3=italic
            void Consider(int pos, int k)
            {
                if (pos >= 0 && (nextMarker < 0 || pos < nextMarker))
                {
                    nextMarker = pos;
                    kind = k;
                }
            }

            Consider(nextCode, 1);
            Consider(nextBold, 2);
            Consider(nextItalic, 3);

            if (nextMarker < 0)
            {
                inlines.Add(new Run(line[index..]));
                break;
            }

            if (nextMarker > index)
            {
                inlines.Add(new Run(line[index..nextMarker]));
            }

            if (kind == 1)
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
            else if (kind == 2)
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
            else
            {
                int endItalic = FindSingleStarItalic(line, nextMarker + 1);
                if (endItalic < 0)
                {
                    inlines.Add(new Run(line[nextMarker..]));
                    break;
                }

                string italicText = line[(nextMarker + 1)..endItalic];
                inlines.Add(new Run(italicText)
                {
                    FontStyle = FontStyles.Italic,
                    Foreground = DefaultTextBrush
                });
                index = endItalic + 1;
            }
        }
    }

    private static int FindSingleStarItalic(string line, int startIndex)
    {
        for (int i = startIndex; i < line.Length; i++)
        {
            if (line[i] != '*')
            {
                continue;
            }

            bool prevIsStar = i > 0 && line[i - 1] == '*';
            bool nextIsStar = i + 1 < line.Length && line[i + 1] == '*';
            if (!prevIsStar && !nextIsStar)
            {
                return i;
            }
        }

        return -1;
    }
}
