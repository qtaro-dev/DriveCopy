using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace DriveCopy.App.Services;

public sealed record ManualSectionItem(
    string Title,
    int Level,
    string MarkdownContent,
    TextElement? AnchorElement = null);

public static partial class MarkdownFlowDocumentRenderer
{
    private const string ManualImagesPrefix = "DriveCopy.App.Resources.ManualImages.";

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
        var quoteLines = new List<string>();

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
                firstAnchor ??= table;
            }

            tableLines.Clear();
        }

        void FlushQuote()
        {
            if (quoteLines.Count == 0)
            {
                return;
            }

            var container = BuildCalloutCard(quoteLines);
            doc.Blocks.Add(container);
            firstAnchor ??= container;
            quoteLines.Clear();
        }

        foreach (var rawLine in lines)
        {
            var line = rawLine.TrimEnd();

            if (line.StartsWith("```", StringComparison.Ordinal))
            {
                FlushList();
                FlushTable();
                FlushQuote();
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
                FlushQuote();
                tableLines.Add(line);
                continue;
            }
            else
            {
                FlushTable();
            }

            if (line.StartsWith("> ", StringComparison.Ordinal) || line == ">")
            {
                FlushList();
                var qContent = line.Length > 2 ? line[2..].Trim() : string.Empty;
                if (!string.IsNullOrEmpty(qContent))
                {
                    quoteLines.Add(qContent);
                }
                continue;
            }
            else
            {
                FlushQuote();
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

            var imgMatch = ImageLineRegex().Match(line.Trim());
            if (imgMatch.Success)
            {
                FlushList();
                var alt = imgMatch.Groups["alt"].Value.Trim();
                var path = imgMatch.Groups["path"].Value.Trim();
                var imageBlock = BuildImageCard(alt, path);
                if (imageBlock is not null)
                {
                    doc.Blocks.Add(imageBlock);
                    firstAnchor ??= imageBlock;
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
        FlushQuote();
        return firstAnchor;
    }

    private static Block? BuildImageCard(string alt, string imagePath)
    {
        var bmp = LoadManualBitmap(imagePath);
        if (bmp is null)
        {
            return null;
        }

        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            var fallback = new Paragraph(new Run(alt)) { Margin = new Thickness(0, 4, 0, 8) };
            fallback.SetResourceReference(TextElement.ForegroundProperty, "MutedTextBrush");
            return fallback;
        }

        var border = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10),
            Margin = new Thickness(0, 8, 0, 14)
        };
        border.SetResourceReference(Border.BackgroundProperty, "SubCardBackgroundBrush");
        border.SetResourceReference(Border.BorderBrushProperty, "SubCardBorderBrush");

        var stack = new StackPanel();
        border.Child = stack;

        var img = new Image
        {
            Source = bmp,
            Stretch = Stretch.Uniform,
            MaxHeight = 460,
            HorizontalAlignment = HorizontalAlignment.Center,
            SnapsToDevicePixels = true
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        stack.Children.Add(img);

        if (!string.IsNullOrWhiteSpace(alt))
        {
            var caption = new TextBlock
            {
                Text = alt,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0)
            };
            caption.SetResourceReference(TextBlock.ForegroundProperty, "MutedTextBrush");
            stack.Children.Add(caption);
        }

        return new BlockUIContainer(border) { Margin = new Thickness(0) };
    }

    private static BitmapImage? LoadManualBitmap(string imagePath)
    {
        var fileName = Path.GetFileName(imagePath);
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        var assembly = typeof(MarkdownFlowDocumentRenderer).Assembly;
        var resourceName = ManualImagesPrefix + fileName;
        using var resourceStream = assembly.GetManifestResourceStream(resourceName);
        if (resourceStream is not null)
        {
            return DecodeFrozenBitmap(resourceStream);
        }

        var normalizedRel = imagePath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        string[] diskCandidates =
        [
            Path.Combine(AppContext.BaseDirectory, "docs", normalizedRel),
            Path.Combine(AppContext.BaseDirectory, normalizedRel),
            Path.Combine(AppContext.BaseDirectory, "docs", "images", fileName),
            Path.Combine(AppContext.BaseDirectory, "images", fileName)
        ];

        foreach (var candidate in diskCandidates)
        {
            if (File.Exists(candidate))
            {
                using var fs = File.OpenRead(candidate);
                return DecodeFrozenBitmap(fs);
            }
        }

        return null;
    }

    private static BitmapImage DecodeFrozenBitmap(Stream stream)
    {
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = stream;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private static Block BuildCalloutCard(List<string> lines)
    {
        var combined = string.Join("\n", lines);
        var isWarning = combined.Contains('⚠', StringComparison.Ordinal);
        var isSuccess = !isWarning && combined.Contains('✅', StringComparison.Ordinal);

        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
        {
            var para = new Paragraph
            {
                Margin = new Thickness(0, 6, 0, 10),
                Padding = new Thickness(12, 8, 12, 8),
                BorderThickness = new Thickness(4, 1, 1, 1)
            };
            if (isWarning)
            {
                para.SetResourceReference(Block.BackgroundProperty, "WarningBgBrush");
                para.SetResourceReference(Block.BorderBrushProperty, "WarningTextBrush");
                para.SetResourceReference(TextElement.ForegroundProperty, "WarningTextBrush");
            }
            else if (isSuccess)
            {
                para.SetResourceReference(Block.BackgroundProperty, "SubCardBackgroundBrush");
                para.SetResourceReference(Block.BorderBrushProperty, "SuccessBrush");
            }
            else
            {
                para.SetResourceReference(Block.BackgroundProperty, "InfoCardBackgroundBrush");
                para.SetResourceReference(Block.BorderBrushProperty, "AccentBrush");
            }

            for (var i = 0; i < lines.Count; i++)
            {
                if (i > 0)
                {
                    para.Inlines.Add(new LineBreak());
                }

                AppendFormattedInlines(para.Inlines, lines[i]);
            }

            return para;
        }

        var border = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 6, 0, 10),
            BorderThickness = new Thickness(4, 1, 1, 1)
        };

        if (isWarning)
        {
            border.SetResourceReference(Border.BackgroundProperty, "WarningBgBrush");
            border.SetResourceReference(Border.BorderBrushProperty, "WarningTextBrush");
        }
        else if (isSuccess)
        {
            border.SetResourceReference(Border.BackgroundProperty, "SubCardBackgroundBrush");
            border.SetResourceReference(Border.BorderBrushProperty, "SuccessBrush");
        }
        else
        {
            border.SetResourceReference(Border.BackgroundProperty, "InfoCardBackgroundBrush");
            border.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        }

        var stack = new StackPanel();
        border.Child = stack;

        for (var i = 0; i < lines.Count; i++)
        {
            var tb = new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 20,
                Margin = i > 0 ? new Thickness(0, 3, 0, 0) : new Thickness(0)
            };
            if (isWarning)
            {
                tb.SetResourceReference(TextBlock.ForegroundProperty, "WarningTextBrush");
            }
            else
            {
                tb.SetResourceReference(TextBlock.ForegroundProperty, "PrimaryTextBrush");
            }

            AppendFormattedInlines(tb.Inlines, lines[i]);
            stack.Children.Add(tb);
        }

        return new BlockUIContainer(border) { Margin = new Thickness(0) };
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
                    FontFamily = new FontFamily("Consolas, Courier New"),
                    FontWeight = FontWeights.SemiBold
                };
                codeRun.SetResourceReference(TextElement.ForegroundProperty, "AccentTextBrush");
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

    [GeneratedRegex(@"^!\[(?<alt>[^\]]*)\]\((?<path>[^\)]+)\)$")]
    private static partial Regex ImageLineRegex();

    [GeneratedRegex(@"^\d+\.\s+(.*)$")]
    private static partial Regex NumberedListRegex();

    [GeneratedRegex(@"\*\*(?<bold>[^*]+)\*\*|`(?<code>[^`]+)`|\[(?<linkText>[^\]]+)\]\([^\)]+\)")]
    private static partial Regex InlineTokenRegex();
}
