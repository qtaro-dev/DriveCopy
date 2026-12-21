using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace DriveCopy.App.Services;

public sealed record ManualSectionItem(
    string Title,
    int Level,
    string MarkdownContent,
    TextElement? AnchorElement = null);

public static partial class MarkdownFlowDocumentRenderer
{
    public static IReadOnlyList<ManualSectionItem> ParseSections(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return [];
        }

        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var sections = new List<ManualSectionItem>();
        string? currentTitle = null;
        var currentLevel = 1;
        var buffer = new List<string>();

        foreach (var line in lines)
        {
            if (line.StartsWith("## ", StringComparison.Ordinal) || line.StartsWith("# ", StringComparison.Ordinal))
            {
                if (currentTitle is not null)
                {
                    sections.Add(new ManualSectionItem(currentTitle, currentLevel, string.Join("\n", buffer).Trim()));
                    buffer.Clear();
                }

                currentLevel = line.StartsWith("## ", StringComparison.Ordinal) ? 2 : 1;
                currentTitle = line[(currentLevel + 1)..].Trim();
                buffer.Add(line);
            }
            else
            {
                if (currentTitle is null)
                {
                    currentTitle = "DriveCopy";
                    currentLevel = 1;
                }

                buffer.Add(line);
            }
        }

        if (currentTitle is not null)
        {
            sections.Add(new ManualSectionItem(currentTitle, currentLevel, string.Join("\n", buffer).Trim()));
        }

        return sections;
    }

    public static (FlowDocument Document, IReadOnlyList<ManualSectionItem> RenderedSections) BuildDocument(
        string markdown,
        string? searchQuery = null)
    {
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(18),
            FontFamily = new FontFamily("Yu Gothic UI, Meiryo, Segoe UI"),
            FontSize = 13.5,
            LineHeight = 22
        };
        doc.SetResourceReference(FlowDocument.BackgroundProperty, "CardBackgroundBrush");
        doc.SetResourceReference(FlowDocument.ForegroundProperty, "PrimaryTextBrush");

        var parsed = ParseSections(markdown);
        var query = searchQuery?.Trim();
        var filtered = string.IsNullOrWhiteSpace(query)
            ? parsed
            : parsed.Where(s =>
                    s.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    s.MarkdownContent.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();

        var renderedSections = new List<ManualSectionItem>();
        foreach (var section in filtered)
        {
            var anchor = RenderMarkdownBlock(doc, section.MarkdownContent);
            renderedSections.Add(section with { AnchorElement = anchor });
        }

        return (doc, renderedSections);
    }

    private static TextElement? RenderMarkdownBlock(FlowDocument doc, string markdown)
    {
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        TextElement? firstAnchor = null;
        List? currentList = null;
        var inCodeBlock = false;
        var codeLines = new List<string>();
        var tableLines = new List<string>();

        void FlushList()
        {
            if (currentList is not null)
            {
                doc.Blocks.Add(currentList);
                currentList = null;
            }
        }

        void FlushTable()
        {
            if (tableLines.Count == 0)
            {
                return;
            }

            var table = BuildTable(tableLines);
            if (table is not null)
            {
                doc.Blocks.Add(table);
            }

            tableLines.Clear();
        }

        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd();

            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                FlushList();
                FlushTable();
                if (!inCodeBlock)
                {
                    inCodeBlock = true;
                    codeLines.Clear();
                }
                else
                {
                    inCodeBlock = false;
                    var codePara = new Paragraph(new Run(string.Join("\n", codeLines)))
                    {
                        FontFamily = new FontFamily("Consolas, Courier New"),
                        FontSize = 12.5,
                        Padding = new Thickness(10),
                        Margin = new Thickness(0, 6, 0, 10)
                    };
                    codePara.SetResourceReference(Block.BackgroundProperty, "SubCardBackgroundBrush");
                    codePara.SetResourceReference(Block.BorderBrushProperty, "SubCardBorderBrush");
                    codePara.BorderThickness = new Thickness(1);
                    doc.Blocks.Add(codePara);
                    firstAnchor ??= codePara;
                }

                continue;
            }

            if (inCodeBlock)
            {
                codeLines.Add(rawLine);
                continue;
            }

            if (line.StartsWith('|') && line.EndsWith('|'))
            {
                FlushList();
                tableLines.Add(line);
                continue;
            }
            else
            {
                FlushTable();
            }

            if (string.IsNullOrWhiteSpace(line) || line == "---")
            {
                FlushList();
                if (line == "---")
                {
                    var sep = new Paragraph
                    {
                        Margin = new Thickness(0, 6, 0, 10),
                        BorderThickness = new Thickness(0, 0, 0, 1),
                        FontSize = 2
                    };
                    sep.SetResourceReference(Block.BorderBrushProperty, "CardBorderBrush");
                    doc.Blocks.Add(sep);
                }

                continue;
            }

            if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                FlushList();
                var p = new Paragraph { Margin = new Thickness(0, 12, 0, 4), FontSize = 14.5, FontWeight = FontWeights.SemiBold };
                AppendFormattedInlines(p.Inlines, line[4..].Trim());
                doc.Blocks.Add(p);
                firstAnchor ??= p;
                continue;
            }

            if (line.StartsWith("## ", StringComparison.Ordinal))
            {
                FlushList();
                var p = new Paragraph { Margin = new Thickness(0, 14, 0, 6), FontSize = 16.5, FontWeight = FontWeights.Bold };
                p.SetResourceReference(TextElement.ForegroundProperty, "AccentTextBrush");
                AppendFormattedInlines(p.Inlines, line[3..].Trim());
                doc.Blocks.Add(p);
                firstAnchor ??= p;
                continue;
            }

            if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                FlushList();
                var p = new Paragraph { Margin = new Thickness(0, 4, 0, 10), FontSize = 20, FontWeight = FontWeights.Bold };
                AppendFormattedInlines(p.Inlines, line[2..].Trim());
                doc.Blocks.Add(p);
                firstAnchor ??= p;
                continue;
            }

            if (line.StartsWith("> ", StringComparison.Ordinal))
            {
                FlushList();
                var p = new Paragraph
                {
                    Margin = new Thickness(0, 4, 0, 8),
                    Padding = new Thickness(10, 6, 10, 6),
                    BorderThickness = new Thickness(3, 0, 0, 0)
                };
                p.SetResourceReference(Block.BackgroundProperty, "InfoCardBackgroundBrush");
                p.SetResourceReference(Block.BorderBrushProperty, "AccentBrush");
                AppendFormattedInlines(p.Inlines, line[2..].Trim());
                doc.Blocks.Add(p);
                firstAnchor ??= p;
                continue;
            }

            var trimmed = line.TrimStart();
            var isBullet = trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal);
            var numberedMatch = NumberedListRegex().Match(trimmed);

            if (isBullet || numberedMatch.Success)
            {
                var marker = isBullet ? TextMarkerStyle.Disc : TextMarkerStyle.Decimal;
                if (currentList is null || currentList.MarkerStyle != marker)
                {
                    FlushList();
                    currentList = new List
                    {
                        MarkerStyle = marker,
                        Margin = new Thickness(18, 2, 0, 8),
                        Padding = new Thickness(0)
                    };
                }

                var itemText = isBullet ? trimmed[2..].Trim() : numberedMatch.Groups[1].Value.Trim();
                var itemPara = new Paragraph { Margin = new Thickness(0, 2, 0, 2) };
                AppendFormattedInlines(itemPara.Inlines, itemText);
                currentList.ListItems.Add(new ListItem(itemPara));
                firstAnchor ??= currentList;
                continue;
            }

            FlushList();
            var body = new Paragraph { Margin = new Thickness(0, 2, 0, 6) };
            AppendFormattedInlines(body.Inlines, line.Trim());
            doc.Blocks.Add(body);
            firstAnchor ??= body;
        }

        FlushList();
        FlushTable();
        return firstAnchor;
    }

    private static Table? BuildTable(List<string> lines)
    {
        if (lines.Count < 2)
        {
            return null;
        }

        var rows = new List<string[]>();
        foreach (var line in lines)
        {
            var cells = line.Trim('|').Split('|').Select(c => c.Trim()).ToArray();
            if (cells.All(c => c.All(ch => ch is '-' or ':' or ' ')))
            {
                continue;
            }

            rows.Add(cells);
        }

        if (rows.Count == 0)
        {
            return null;
        }

        var table = new Table { CellSpacing = 0, Margin = new Thickness(0, 6, 0, 10) };
        table.SetResourceReference(Block.BorderBrushProperty, "DataGridGridLineBrush");
        table.BorderThickness = new Thickness(1);

        var colCount = rows.Max(r => r.Length);
        for (var i = 0; i < colCount; i++)
        {
            table.Columns.Add(new TableColumn());
        }

        var group = new TableRowGroup();
        for (var r = 0; r < rows.Count; r++)
        {
            var row = new TableRow();
            if (r == 0)
            {
                row.SetResourceReference(TableRow.BackgroundProperty, "DataGridHeaderBackgroundBrush");
                row.FontWeight = FontWeights.SemiBold;
            }
            else if (r % 2 == 1)
            {
                row.SetResourceReference(TableRow.BackgroundProperty, "DataGridRowBackgroundBrush");
            }
            else
            {
                row.SetResourceReference(TableRow.BackgroundProperty, "DataGridAltRowBackgroundBrush");
            }

            for (var c = 0; c < colCount; c++)
            {
                var cellText = c < rows[r].Length ? rows[r][c] : string.Empty;
                var cellPara = new Paragraph { Margin = new Thickness(0) };
                AppendFormattedInlines(cellPara.Inlines, cellText);
                var cell = new TableCell(cellPara)
                {
                    Padding = new Thickness(8, 5, 8, 5),
                    BorderThickness = new Thickness(0, 0, 1, 1)
                };
                cell.SetResourceReference(TableCell.BorderBrushProperty, "DataGridGridLineBrush");
                row.Cells.Add(cell);
            }

            group.Rows.Add(row);
        }

        table.RowGroups.Add(group);
        return table;
    }

    private static void AppendFormattedInlines(InlineCollection inlines, string text)
    {
        var idx = 0;
        foreach (Match m in InlineTokenRegex().Matches(text))
        {
            if (m.Index > idx)
            {
                inlines.Add(new Run(text[idx..m.Index]));
            }

            if (m.Groups["bold"].Success)
            {
                inlines.Add(new Bold(new Run(m.Groups["bold"].Value)));
            }
            else if (m.Groups["code"].Success)
            {
                var codeRun = new Run(m.Groups["code"].Value)
                {
                    FontFamily = new FontFamily("Consolas, Courier New")
                };
                codeRun.SetResourceReference(TextElement.BackgroundProperty, "SubCardBackgroundBrush");
                inlines.Add(codeRun);
            }
            else if (m.Groups["linkText"].Success)
            {
                inlines.Add(new Run(m.Groups["linkText"].Value) { FontWeight = FontWeights.SemiBold });
            }

            idx = m.Index + m.Length;
        }

        if (idx < text.Length)
        {
            inlines.Add(new Run(text[idx..]));
        }
    }

    [GeneratedRegex(@"^\d+\.\s+(.*)$")]
    private static partial Regex NumberedListRegex();

    [GeneratedRegex(@"\*\*(?<bold>[^*]+)\*\*|`(?<code>[^`]+)`|\[(?<linkText>[^\]]+)\]\([^\)]+\)")]
    private static partial Regex InlineTokenRegex();
}
