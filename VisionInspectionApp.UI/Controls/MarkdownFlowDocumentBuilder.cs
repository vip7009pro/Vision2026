using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace VisionInspectionApp.UI.Controls;

/// <summary>
/// Bảng màu thích ứng Light/Dark cho bộ dựng Markdown FlowDocument.
/// </summary>
public sealed class MarkdownThemePalette
{
    public Brush Foreground { get; init; } = Brushes.Black;
    public Brush MutedForeground { get; init; } = Brushes.DimGray;
    public Brush AccentBrush { get; init; } = CreateFrozen(0x25, 0x63, 0xEB);
    public Brush CodeBackground { get; init; } = CreateFrozen(0x18, 0x0F, 0x17, 0x2A);
    public Brush CodeBorder { get; init; } = CreateFrozen(0x30, 0x64, 0x74, 0x8B);
    public Brush CodeForeground { get; init; } = CreateFrozen(0xB4, 0x53, 0x09);
    public Brush InlineCodeBackground { get; init; } = CreateFrozen(0x1A, 0x64, 0x74, 0x8B);
    public Brush TableHeaderBackground { get; init; } = CreateFrozen(0x22, 0x0F, 0x5F, 0xA8);
    public Brush TableAltRowBackground { get; init; } = CreateFrozen(0x0D, 0x64, 0x74, 0x8B);
    public Brush TableBorderBrush { get; init; } = CreateFrozen(0x45, 0x64, 0x74, 0x8B);
    public Brush QuoteBarBrush { get; init; } = CreateFrozen(0x4F, 0x46, 0xE5);
    public Brush QuoteBackground { get; init; } = CreateFrozen(0x12, 0x4F, 0x46, 0xE5);
    public Brush HeadingBorderBrush { get; init; } = CreateFrozen(0x38, 0x64, 0x74, 0x8B);

    public static MarkdownThemePalette CreateLight(Brush? foreground = null) => new()
    {
        Foreground = foreground ?? CreateFrozen(0x1E, 0x29, 0x3B),
        MutedForeground = CreateFrozen(0x64, 0x74, 0x8B),
        AccentBrush = CreateFrozen(0x0F, 0x5F, 0xA8),
        CodeBackground = CreateFrozen(0xF1, 0xF5, 0xF9),
        CodeBorder = CreateFrozen(0xCB, 0xD5, 0xE1),
        CodeForeground = CreateFrozen(0x0F, 0x17, 0x2A),
        InlineCodeBackground = CreateFrozen(0xE2, 0xE8, 0xF0),
        TableHeaderBackground = CreateFrozen(0xDF, 0xEC, 0xFA),
        TableAltRowBackground = CreateFrozen(0xF4, 0xF7, 0xFB),
        TableBorderBrush = CreateFrozen(0xCB, 0xD5, 0xE1),
        QuoteBarBrush = CreateFrozen(0x4F, 0x46, 0xE5),
        QuoteBackground = CreateFrozen(0xEE, 0xF2, 0xFF),
        HeadingBorderBrush = CreateFrozen(0xCB, 0xD5, 0xE1)
    };

    public static MarkdownThemePalette CreateDark(Brush? foreground = null) => new()
    {
        Foreground = foreground ?? CreateFrozen(0xE2, 0xE8, 0xF0),
        MutedForeground = CreateFrozen(0x94, 0xA3, 0xB8),
        AccentBrush = CreateFrozen(0x60, 0xA5, 0xFA),
        CodeBackground = CreateFrozen(0x0F, 0x17, 0x2A),
        CodeBorder = CreateFrozen(0x33, 0x41, 0x55),
        CodeForeground = CreateFrozen(0xE2, 0xE8, 0xF0),
        InlineCodeBackground = CreateFrozen(0x33, 0x41, 0x55),
        TableHeaderBackground = CreateFrozen(0x1E, 0x3A, 0x5F),
        TableAltRowBackground = CreateFrozen(0x14, 0xFF, 0xFF, 0xFF),
        TableBorderBrush = CreateFrozen(0x47, 0x55, 0x69),
        QuoteBarBrush = CreateFrozen(0x81, 0x8C, 0xF8),
        QuoteBackground = CreateFrozen(0x1C, 0x63, 0x66, 0xF1),
        HeadingBorderBrush = CreateFrozen(0x47, 0x55, 0x69)
    };

    public static MarkdownThemePalette FromBrush(Brush? foreground)
    {
        if (foreground is SolidColorBrush scb)
        {
            var c = scb.Color;
            double luminance = (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
            return luminance > 0.55 ? CreateDark(foreground) : CreateLight(foreground);
        }
        return CreateLight(foreground);
    }

    private static SolidColorBrush CreateFrozen(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    private static SolidColorBrush CreateFrozen(byte a, byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }
}

/// <summary>
/// Chuyển đổi chuỗi Markdown (GFM: headings, tables, code blocks, lists, blockquotes,
/// horizontal rules, bold/italic/strike/inline code/links) sang WPF FlowDocument native.
/// </summary>
public static class MarkdownFlowDocumentBuilder
{
    private static readonly Regex HeadingRegex = new(@"^(#{1,4})\s+(.+?)\s*#*$", RegexOptions.Compiled);
    private static readonly Regex HrRegex = new(@"^\s*(?:[-*_]\s*){3,}$", RegexOptions.Compiled);
    private static readonly Regex UnorderedListRegex = new(@"^\s*[-*+•]\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex OrderedListRegex = new(@"^\s*(\d+)[.)]\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex InlineTokenRegex = new(
        @"`(?<code>[^`]+)`|\*\*\*(?<bi>.+?)\*\*\*|\*\*(?<b>.+?)\*\*|__(?<b2>.+?)__|~~(?<s>.+?)~~|\[(?<lt>[^\]]+)\]\((?<lu>[^)\s]+)\)|(?<!\*)\*(?!\s)(?<i>[^*\n]+?)(?<!\s)\*(?!\*)",
        RegexOptions.Compiled);

    private static readonly FontFamily MonoFont = new("Consolas, Cascadia Mono, Courier New");

    public static FlowDocument Build(string? markdown, MarkdownThemePalette? palette = null, double baseFontSize = 11.5)
    {
        palette ??= MarkdownThemePalette.CreateLight();
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(0),
            FontSize = baseFontSize,
            FontFamily = new FontFamily("Segoe UI"),
            Foreground = palette.Foreground,
            TextAlignment = TextAlignment.Left
        };

        if (string.IsNullOrWhiteSpace(markdown))
            return doc;

        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        int i = 0;

        while (i < lines.Length)
        {
            var rawLine = lines[i];
            var trimmed = rawLine.Trim();

            if (string.IsNullOrEmpty(trimmed))
            {
                i++;
                continue;
            }

            // 1. Fenced code block (```lang ... ```)
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                string lang = trimmed.Length > 3 ? trimmed[3..].Trim() : string.Empty;
                var codeLines = new List<string>();
                i++;
                while (i < lines.Length && !lines[i].Trim().StartsWith("```", StringComparison.Ordinal))
                {
                    codeLines.Add(lines[i]);
                    i++;
                }
                if (i < lines.Length) i++; // skip closing ```
                doc.Blocks.Add(BuildCodeBlock(string.Join("\n", codeLines), lang, palette, baseFontSize));
                continue;
            }

            // 2. Heading (# .. ####)
            var hMatch = HeadingRegex.Match(trimmed);
            if (hMatch.Success)
            {
                int level = hMatch.Groups[1].Value.Length;
                doc.Blocks.Add(BuildHeading(hMatch.Groups[2].Value, level, palette, baseFontSize));
                i++;
                continue;
            }

            // 3. Horizontal rule
            if (HrRegex.IsMatch(trimmed) && !LooksLikeTableRow(trimmed))
            {
                doc.Blocks.Add(BuildHorizontalRule(palette));
                i++;
                continue;
            }

            // 4. GFM Table (header row + separator row)
            if (LooksLikeTableRow(trimmed) && i + 1 < lines.Length && IsTableSeparatorRow(lines[i + 1].Trim()))
            {
                var headerCells = SplitTableRow(trimmed);
                var alignments = ParseTableAlignments(lines[i + 1].Trim(), headerCells.Count);
                var dataRows = new List<List<string>>();
                i += 2;
                while (i < lines.Length && LooksLikeTableRow(lines[i].Trim()))
                {
                    dataRows.Add(SplitTableRow(lines[i].Trim()));
                    i++;
                }
                doc.Blocks.Add(BuildTable(headerCells, alignments, dataRows, palette, baseFontSize));
                continue;
            }

            // 5. Blockquote (> ...)
            if (trimmed.StartsWith(">", StringComparison.Ordinal))
            {
                var quoteLines = new List<string>();
                while (i < lines.Length && lines[i].Trim().StartsWith(">", StringComparison.Ordinal))
                {
                    var q = lines[i].Trim();
                    quoteLines.Add(q.Length > 1 ? q[1..].TrimStart() : string.Empty);
                    i++;
                }
                doc.Blocks.Add(BuildBlockquote(string.Join("\n", quoteLines), palette, baseFontSize));
                continue;
            }

            // 6. Unordered list
            if (UnorderedListRegex.IsMatch(rawLine))
            {
                var items = new List<string>();
                while (i < lines.Length)
                {
                    var m = UnorderedListRegex.Match(lines[i]);
                    if (!m.Success) break;
                    items.Add(m.Groups[1].Value);
                    i++;
                }
                doc.Blocks.Add(BuildList(items, TextMarkerStyle.Disc, palette, baseFontSize));
                continue;
            }

            // 7. Ordered list
            if (OrderedListRegex.IsMatch(rawLine))
            {
                var items = new List<string>();
                int startIndex = 1;
                bool first = true;
                while (i < lines.Length)
                {
                    var m = OrderedListRegex.Match(lines[i]);
                    if (!m.Success) break;
                    if (first && int.TryParse(m.Groups[1].Value, out var parsedStart) && parsedStart > 0)
                        startIndex = parsedStart;
                    first = false;
                    items.Add(m.Groups[2].Value);
                    i++;
                }
                doc.Blocks.Add(BuildList(items, TextMarkerStyle.Decimal, palette, baseFontSize, startIndex));
                continue;
            }

            // 8. Paragraph (ghép các dòng thường liên tiếp)
            var paraLines = new List<string>();
            while (i < lines.Length)
            {
                var cur = lines[i];
                var curTrim = cur.Trim();
                if (string.IsNullOrEmpty(curTrim) ||
                    curTrim.StartsWith("```", StringComparison.Ordinal) ||
                    HeadingRegex.IsMatch(curTrim) ||
                    (HrRegex.IsMatch(curTrim) && !LooksLikeTableRow(curTrim)) ||
                    (LooksLikeTableRow(curTrim) && i + 1 < lines.Length && IsTableSeparatorRow(lines[i + 1].Trim())) ||
                    curTrim.StartsWith(">", StringComparison.Ordinal) ||
                    UnorderedListRegex.IsMatch(cur) ||
                    OrderedListRegex.IsMatch(cur))
                {
                    break;
                }
                paraLines.Add(curTrim);
                i++;
            }

            if (paraLines.Count > 0)
            {
                var p = new Paragraph { Margin = new Thickness(0, 0, 0, 6), LineHeight = baseFontSize * 1.45 };
                for (int l = 0; l < paraLines.Count; l++)
                {
                    if (l > 0) p.Inlines.Add(new LineBreak());
                    AppendInlines(p.Inlines, paraLines[l], palette, baseFontSize);
                }
                doc.Blocks.Add(p);
            }
        }

        // Trim trailing margin on last block so bubble padding stays balanced.
        if (doc.Blocks.LastBlock != null)
        {
            var m = doc.Blocks.LastBlock.Margin;
            doc.Blocks.LastBlock.Margin = new Thickness(m.Left, m.Top, m.Right, 0);
        }

        return doc;
    }

    private static Paragraph BuildHeading(string text, int level, MarkdownThemePalette palette, double baseFontSize)
    {
        double size = level switch
        {
            1 => baseFontSize + 4.5,
            2 => baseFontSize + 2.5,
            3 => baseFontSize + 1.0,
            _ => baseFontSize
        };

        var p = new Paragraph
        {
            FontSize = size,
            FontWeight = FontWeights.Bold,
            Foreground = level <= 2 ? palette.AccentBrush : palette.Foreground,
            Margin = new Thickness(0, level == 1 ? 4 : 9, 0, 4),
            Padding = level <= 2 ? new Thickness(0, 0, 0, 2) : new Thickness(0),
            BorderBrush = level <= 2 ? palette.HeadingBorderBrush : null,
            BorderThickness = level <= 2 ? new Thickness(0, 0, 0, 1) : new Thickness(0)
        };
        AppendInlines(p.Inlines, text, palette, size);
        return p;
    }

    private static Section BuildCodeBlock(string code, string lang, MarkdownThemePalette palette, double baseFontSize)
    {
        var section = new Section
        {
            Background = palette.CodeBackground,
            BorderBrush = palette.CodeBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 2, 0, 8)
        };

        if (!string.IsNullOrWhiteSpace(lang))
        {
            section.Blocks.Add(new Paragraph(new Run(lang.ToUpperInvariant()))
            {
                FontFamily = MonoFont,
                FontSize = Math.Max(8.5, baseFontSize - 2.5),
                FontWeight = FontWeights.SemiBold,
                Foreground = palette.MutedForeground,
                Margin = new Thickness(0, 0, 0, 4)
            });
        }

        section.Blocks.Add(new Paragraph(new Run(code))
        {
            FontFamily = MonoFont,
            FontSize = Math.Max(9.5, baseFontSize - 1.0),
            Foreground = palette.CodeForeground,
            Margin = new Thickness(0),
            LineHeight = Math.Max(13, baseFontSize * 1.32)
        });
        return section;
    }

    private static Block BuildHorizontalRule(MarkdownThemePalette palette) => new Paragraph
    {
        Margin = new Thickness(0, 6, 0, 6),
        FontSize = 1,
        BorderBrush = palette.HeadingBorderBrush,
        BorderThickness = new Thickness(0, 1, 0, 0)
    };

    private static Section BuildBlockquote(string text, MarkdownThemePalette palette, double baseFontSize)
    {
        var section = new Section
        {
            Background = palette.QuoteBackground,
            BorderBrush = palette.QuoteBarBrush,
            BorderThickness = new Thickness(3, 0, 0, 0),
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 2, 0, 7)
        };

        var p = new Paragraph { Margin = new Thickness(0), FontStyle = FontStyles.Italic, LineHeight = baseFontSize * 1.4 };
        var lines = text.Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            if (i > 0) p.Inlines.Add(new LineBreak());
            AppendInlines(p.Inlines, lines[i], palette, baseFontSize);
        }
        section.Blocks.Add(p);
        return section;
    }

    private static List BuildList(List<string> items, TextMarkerStyle marker, MarkdownThemePalette palette, double baseFontSize, int startIndex = 1)
    {
        var list = new List
        {
            MarkerStyle = marker,
            StartIndex = startIndex,
            Margin = new Thickness(18, 1, 0, 7),
            Padding = new Thickness(0)
        };

        foreach (var item in items)
        {
            var p = new Paragraph { Margin = new Thickness(0, 0, 0, 3), LineHeight = baseFontSize * 1.4 };
            AppendInlines(p.Inlines, item, palette, baseFontSize);
            list.ListItems.Add(new ListItem(p));
        }

        return list;
    }

    private static Table BuildTable(
        List<string> headers,
        List<TextAlignment> alignments,
        List<List<string>> rows,
        MarkdownThemePalette palette,
        double baseFontSize)
    {
        int colCount = Math.Max(1, headers.Count);
        foreach (var r in rows) colCount = Math.Max(colCount, r.Count);

        var table = new Table
        {
            CellSpacing = 0,
            BorderBrush = palette.TableBorderBrush,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 3, 0, 8),
            FontSize = Math.Max(10.0, baseFontSize - 0.5)
        };

        for (int c = 0; c < colCount; c++)
        {
            var col = new TableColumn();
            if (c < 2 && colCount >= 3)
            {
                col.Width = new GridLength(1, GridUnitType.Star);
            }
            else if (colCount >= 3)
            {
                col.Width = new GridLength(2.6, GridUnitType.Star);
            }
            else
            {
                col.Width = new GridLength(1, GridUnitType.Star);
            }
            table.Columns.Add(col);
        }

        var headerGroup = new TableRowGroup();
        var headerRow = new TableRow { Background = palette.TableHeaderBackground };
        for (int c = 0; c < colCount; c++)
        {
            string text = c < headers.Count ? headers[c] : string.Empty;
            var align = c < alignments.Count ? alignments[c] : TextAlignment.Left;
            headerRow.Cells.Add(BuildTableCell(text, align, isHeader: true, palette, baseFontSize - 0.5, c < colCount - 1));
        }
        headerGroup.Rows.Add(headerRow);
        table.RowGroups.Add(headerGroup);

        var bodyGroup = new TableRowGroup();
        for (int rIdx = 0; rIdx < rows.Count; rIdx++)
        {
            var dataRow = rows[rIdx];
            var tr = new TableRow();
            if (rIdx % 2 == 1) tr.Background = palette.TableAltRowBackground;

            for (int c = 0; c < colCount; c++)
            {
                string text = c < dataRow.Count ? dataRow[c] : string.Empty;
                var align = c < alignments.Count ? alignments[c] : TextAlignment.Left;
                tr.Cells.Add(BuildTableCell(text, align, isHeader: false, palette, baseFontSize - 0.5, c < colCount - 1));
            }
            bodyGroup.Rows.Add(tr);
        }
        table.RowGroups.Add(bodyGroup);
        return table;
    }

    private static TableCell BuildTableCell(
        string text,
        TextAlignment alignment,
        bool isHeader,
        MarkdownThemePalette palette,
        double fontSize,
        bool drawRightBorder)
    {
        var p = new Paragraph
        {
            Margin = new Thickness(0),
            TextAlignment = alignment,
            FontWeight = isHeader ? FontWeights.Bold : FontWeights.Normal,
            LineHeight = Math.Max(14, fontSize * 1.38)
        };
        AppendInlines(p.Inlines, text, palette, Math.Max(9.5, fontSize));

        return new TableCell(p)
        {
            Padding = new Thickness(6, 4, 6, 4),
            BorderBrush = palette.TableBorderBrush,
            BorderThickness = new Thickness(0, isHeader ? 0 : 1, drawRightBorder ? 1 : 0, 0)
        };
    }

    public static void AppendInlines(InlineCollection inlines, string text, MarkdownThemePalette palette, double fontSize)
    {
        if (string.IsNullOrEmpty(text)) return;

        int pos = 0;
        foreach (Match m in InlineTokenRegex.Matches(text))
        {
            if (m.Index > pos)
            {
                inlines.Add(new Run(text[pos..m.Index]));
            }

            if (m.Groups["code"].Success)
            {
                inlines.Add(new Run($" {m.Groups["code"].Value} ")
                {
                    FontFamily = MonoFont,
                    FontSize = Math.Max(9.0, fontSize - 0.6),
                    Background = palette.InlineCodeBackground,
                    Foreground = palette.CodeForeground
                });
            }
            else if (m.Groups["bi"].Success)
            {
                var run = new Run(m.Groups["bi"].Value) { FontWeight = FontWeights.Bold, FontStyle = FontStyles.Italic };
                inlines.Add(run);
            }
            else if (m.Groups["b"].Success)
            {
                var span = new Span { FontWeight = FontWeights.Bold };
                AppendInlines(span.Inlines, m.Groups["b"].Value, palette, fontSize);
                inlines.Add(span);
            }
            else if (m.Groups["b2"].Success)
            {
                var span = new Span { FontWeight = FontWeights.Bold };
                AppendInlines(span.Inlines, m.Groups["b2"].Value, palette, fontSize);
                inlines.Add(span);
            }
            else if (m.Groups["i"].Success)
            {
                var span = new Span { FontStyle = FontStyles.Italic };
                AppendInlines(span.Inlines, m.Groups["i"].Value, palette, fontSize);
                inlines.Add(span);
            }
            else if (m.Groups["s"].Success)
            {
                var span = new Span { TextDecorations = TextDecorations.Strikethrough };
                AppendInlines(span.Inlines, m.Groups["s"].Value, palette, fontSize);
                inlines.Add(span);
            }
            else if (m.Groups["lt"].Success && m.Groups["lu"].Success)
            {
                var url = m.Groups["lu"].Value;
                var link = new Hyperlink(new Run(m.Groups["lt"].Value)) { Foreground = palette.AccentBrush };
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == "http" || uri.Scheme == "https"))
                {
                    link.NavigateUri = uri;
                    link.RequestNavigate += (_, e) =>
                    {
                        try { Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true }); } catch { }
                        e.Handled = true;
                    };
                }
                inlines.Add(link);
            }

            pos = m.Index + m.Length;
        }

        if (pos < text.Length)
        {
            inlines.Add(new Run(text[pos..]));
        }
    }

    private static bool LooksLikeTableRow(string trimmed) =>
        trimmed.Contains('|') && !trimmed.StartsWith("```", StringComparison.Ordinal);

    private static bool IsTableSeparatorRow(string trimmed)
    {
        if (!trimmed.Contains('|') || !trimmed.Contains('-')) return false;
        var cells = SplitTableRow(trimmed);
        return cells.Count > 0 && cells.All(c => Regex.IsMatch(c.Trim(), @"^:?-{2,}:?$"));
    }

    private static List<string> SplitTableRow(string trimmed)
    {
        var s = trimmed;
        if (s.StartsWith("|", StringComparison.Ordinal)) s = s[1..];
        if (s.EndsWith("|", StringComparison.Ordinal)) s = s[..^1];
        return s.Split('|').Select(c => c.Trim()).ToList();
    }

    private static List<TextAlignment> ParseTableAlignments(string separatorRow, int count)
    {
        var cells = SplitTableRow(separatorRow);
        var result = new List<TextAlignment>(count);
        for (int i = 0; i < count; i++)
        {
            if (i < cells.Count)
            {
                var c = cells[i].Trim();
                bool left = c.StartsWith(":", StringComparison.Ordinal);
                bool right = c.EndsWith(":", StringComparison.Ordinal);
                result.Add(left && right ? TextAlignment.Center : right ? TextAlignment.Right : TextAlignment.Left);
            }
            else
            {
                result.Add(TextAlignment.Left);
            }
        }
        return result;
    }
}
