using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace ToonReader;

/// <summary>把内置的 Markdown 使用说明渲染成 FlowDocument（不引入任何第三方依赖，保证单文件便携）。
/// 只支持说明书里实际用到的子集：标题 / 段落 / 粗体 / 行内代码 / 列表 / 引用 / 分隔线 / 表格 / 代码块。
/// 这样 F1 打开的是排好版的文档，而不是一堆 ###、**、| 原文。</summary>
public static class MarkdownView
{
    private static readonly Brush Fg = new SolidColorBrush(Color.FromRgb(0xE6, 0xE8, 0xEE));
    private static readonly Brush Dim = new SolidColorBrush(Color.FromRgb(0x9A, 0xA2, 0xB0));
    private static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(0x6F, 0xA8, 0xDC));
    private static readonly Brush CodeBg = new SolidColorBrush(Color.FromRgb(0x1E, 0x22, 0x2B));
    private static readonly Brush RuleBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x39, 0x45));
    private static readonly FontFamily UiFont = new FontFamily("Microsoft YaHei UI, Segoe UI");
    private static readonly FontFamily MonoFont = new FontFamily("Consolas, Cascadia Mono, Courier New");

    public static FlowDocument Build(string markdown)
    {
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(30, 16, 30, 30),   // 页边距放在文档里（容器 Padding 对 FlowDocument 不生效，实测贴边裁字）
            ColumnWidth = double.PositiveInfinity,
            FontFamily = UiFont,
            FontSize = 14,
            Foreground = Fg,
            LineHeight = 24,
            Background = Brushes.Transparent,
        };

        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        int i = 0;
        while (i < lines.Length)
        {
            var line = lines[i];
            var trim = line.Trim();

            if (trim.Length == 0) { i++; continue; }

            // 代码块 ```
            if (trim.StartsWith("```"))
            {
                i++;
                var code = new List<string>();
                while (i < lines.Length && !lines[i].Trim().StartsWith("```")) { code.Add(lines[i]); i++; }
                i++;   // 跳过结束的 ```
                doc.Blocks.Add(CodeBlock(string.Join("\n", code)));
                continue;
            }

            // 分隔线
            if (trim is "---" or "***" or "___")
            {
                doc.Blocks.Add(new Paragraph
                {
                    Margin = new Thickness(0, 10, 0, 10),
                    BorderBrush = RuleBrush,
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    FontSize = 1,
                    LineHeight = 1,
                });
                i++;
                continue;
            }

            // 标题
            if (trim.StartsWith("#"))
            {
                int level = 0;
                while (level < trim.Length && trim[level] == '#') level++;
                var text = trim[level..].Trim();
                doc.Blocks.Add(Heading(text, level));
                i++;
                continue;
            }

            // 表格：连续以 | 开头的行
            if (trim.StartsWith("|"))
            {
                var rows = new List<string>();
                while (i < lines.Length && lines[i].Trim().StartsWith("|")) { rows.Add(lines[i].Trim()); i++; }
                doc.Blocks.Add(Table(rows));
                continue;
            }

            // 引用
            if (trim.StartsWith(">"))
            {
                var sb = new List<string>();
                while (i < lines.Length && lines[i].Trim().StartsWith(">"))
                {
                    sb.Add(lines[i].Trim().TrimStart('>').Trim());
                    i++;
                }
                var p = new Paragraph { Margin = new Thickness(0, 8, 0, 8), Padding = new Thickness(12, 6, 8, 6) };
                p.BorderBrush = Accent;
                p.BorderThickness = new Thickness(3, 0, 0, 0);
                p.Background = CodeBg;
                AddInline(p, string.Join("\n", sb), Dim);
                doc.Blocks.Add(p);
                continue;
            }

            // 列表（- 或 1. 开头）
            {
                var m = System.Text.RegularExpressions.Regex.Match(trim, @"^(\s*)([-*+]|\d+[.)])\s+(.*)$");
                if (m.Success)
                {
                    var list = new List();
                    list.MarkerStyle = m.Groups[2].Value.Length > 1 && char.IsDigit(m.Groups[2].Value[0])
                        ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc;
                    list.Margin = new Thickness(0, 4, 0, 8);
                    list.Padding = new Thickness(22, 0, 0, 0);
                    while (i < lines.Length)
                    {
                        var lm = System.Text.RegularExpressions.Regex.Match(lines[i].Trim(), @"^(\s*)([-*+]|\d+[.)])\s+(.*)$");
                        if (!lm.Success) break;
                        var li = new ListItem(new Paragraph { Margin = new Thickness(0) });
                        AddInline((Paragraph)li.Blocks.FirstBlock, lm.Groups[3].Value, Fg);
                        list.ListItems.Add(li);
                        i++;
                    }
                    doc.Blocks.Add(list);
                    continue;
                }
            }

            // 普通段落（合并连续非空行）
            {
                var para = new List<string> { trim };
                i++;
                while (i < lines.Length)
                {
                    var t2 = lines[i].Trim();
                    if (t2.Length == 0 || t2.StartsWith("#") || t2.StartsWith("|") || t2.StartsWith("```") ||
                        t2.StartsWith(">") || t2 is "---" or "***" or "___" ||
                        System.Text.RegularExpressions.Regex.IsMatch(t2, @"^([-*+]|\d+[.)])\s+")) break;
                    para.Add(t2);
                    i++;
                }
                var p = new Paragraph { Margin = new Thickness(0, 4, 0, 8) };
                AddInline(p, string.Join("\n", para), Fg);
                doc.Blocks.Add(p);
            }
        }
        return doc;
    }

    private static Paragraph Heading(string text, int level)
    {
        double size = level switch { 1 => 24, 2 => 19, 3 => 16, _ => 15 };
        var p = new Paragraph
        {
            FontSize = size,
            FontWeight = FontWeights.SemiBold,
            Foreground = level <= 2 ? Accent : Fg,
            Margin = new Thickness(0, level == 1 ? 6 : 18, 0, 8),
        };
        AddInline(p, text, p.Foreground);
        return p;
    }

    private static Paragraph CodeBlock(string code)
    {
        var p = new Paragraph
        {
            FontFamily = MonoFont,
            FontSize = 13,
            Background = CodeBg,
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 6, 0, 10),
            Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xD4, 0xE4)),
        };
        p.Inlines.Add(new Run(code) { FontFamily = MonoFont });
        return p;
    }

    private static Table Table(List<string> rows)
    {
        // 右留 24：表格的星号列按"可用宽度"分配，FlowDocument 不会为表格扣掉页边距，会顶到右边缘
        var table = new Table { CellSpacing = 0, Margin = new Thickness(0, 6, 24, 12) };
        int cols = rows.Count > 0 ? SplitRow(rows[0]).Count : 1;
        for (int c = 0; c < cols; c++) table.Columns.Add(new TableColumn { Width = new GridLength(1, GridUnitType.Star) });
        var group = new TableRowGroup();
        table.RowGroups.Add(group);

        bool first = true;
        foreach (var raw in rows)
        {
            var cells = SplitRow(raw);
            if (cells.Count > 0 && cells.All(c => c.Length > 0 && c.All(ch => ch is '-' or ':' or ' '))) continue;   // |---| 分隔行
            if (cells.Count == 0) continue;
            var row = new TableRow();
            if (first) row.Background = CodeBg;
            for (int c = 0; c < cols; c++)
            {
                var text = c < cells.Count ? cells[c] : "";
                var para = new Paragraph { Margin = new Thickness(0), FontSize = 13 };
                if (first) para.FontWeight = FontWeights.SemiBold;
                AddInline(para, text, first ? Accent : Fg);
                row.Cells.Add(new TableCell(para)
                {
                    Padding = new Thickness(8, 5, 8, 5),
                    BorderBrush = RuleBrush,
                    BorderThickness = new Thickness(1),
                });
            }
            group.Rows.Add(row);
            first = false;
        }
        return table;
    }

    private static List<string> SplitRow(string raw)
    {
        var t = raw.Trim();
        if (t.StartsWith("|")) t = t[1..];
        if (t.EndsWith("|")) t = t[..^1];
        return t.Split('|').Select(s => s.Trim()).ToList();
    }

    /// <summary>行内格式：**粗体**、`代码`、[文字](链接)（链接只保留文字）。</summary>
    private static void AddInline(Paragraph p, string text, Brush fg)
    {
        var rx = new System.Text.RegularExpressions.Regex(@"(\*\*(.+?)\*\*)|(`([^`]+)`)|(\[(.+?)\]\((.+?)\))");
        int pos = 0;
        foreach (System.Text.RegularExpressions.Match m in rx.Matches(text))
        {
            if (m.Index > pos) p.Inlines.Add(new Run(text[pos..m.Index]) { Foreground = fg });
            if (m.Groups[2].Success)
                p.Inlines.Add(new Bold(new Run(m.Groups[2].Value)) { Foreground = fg });
            else if (m.Groups[3].Success)
                p.Inlines.Add(new Run(m.Groups[4].Value)
                {
                    FontFamily = MonoFont,
                    FontSize = 13,
                    Background = CodeBg,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xE0, 0xC6, 0x8A)),
                });
            else
                p.Inlines.Add(new Run(m.Groups[6].Value) { Foreground = Accent });
            pos = m.Index + m.Length;
        }
        if (pos < text.Length) p.Inlines.Add(new Run(text[pos..]) { Foreground = fg });
    }
}


