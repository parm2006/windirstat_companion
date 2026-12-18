using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class MarkdownBlockRendererTests
{
    [Fact]
    public void ParseBlocks_extracts_headings_paragraphs_lists_and_fenced_code_blocks()
    {
        string md = """
            ## Cleanup Summary

            Found **2** large caches in `Temp`:

            - Cache A (`1.2 GB`)
            - Cache B (`450 MB`)

            ```powershell
            Get-ChildItem C:\Temp | Measure-Object
            ```

            1. Review files
            2. Move to Recycle Bin
            """;

        IReadOnlyList<MarkdownBlock> blocks = MarkdownBlockRenderer.ParseBlocks(md);

        Assert.Collection(
            blocks,
            b =>
            {
                var h = Assert.IsType<MarkdownHeadingBlock>(b);
                Assert.Equal(2, h.Level);
                Assert.Equal("Cleanup Summary", h.Text);
            },
            b =>
            {
                var p = Assert.IsType<MarkdownParagraphBlock>(b);
                Assert.Contains("Found **2** large caches", p.Text);
            },
            b =>
            {
                var list = Assert.IsType<MarkdownListBlock>(b);
                Assert.Equal(2, list.Items.Count);
                Assert.Equal("•", list.Items[0].Marker);
            },
            b =>
            {
                var code = Assert.IsType<MarkdownCodeBlock>(b);
                Assert.Equal("powershell", code.Language);
                Assert.Equal(@"Get-ChildItem C:\Temp | Measure-Object", code.Code);
            },
            b =>
            {
                var ordered = Assert.IsType<MarkdownListBlock>(b);
                Assert.Equal(2, ordered.Items.Count);
                Assert.Equal("1.", ordered.Items[0].Marker);
                Assert.Equal("2.", ordered.Items[1].Marker);
            });
    }
}
