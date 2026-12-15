// Copyright (C) 2026 Feiyu
// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace MIWIHomeDeck.Controls;

/// <summary>
/// 聊天消息用的轻量 Markdown 渲染：标题、段落、列表、引用、代码块、表格，
/// 以及行内粗体、斜体、行内代码和链接。只做展示，不引入额外依赖。
/// </summary>
public sealed class MarkdownView : StackPanel
{
    public static readonly StyledProperty<string?> TextProperty =
        AvaloniaProperty.Register<MarkdownView, string?>(nameof(Text));

    public static readonly StyledProperty<IBrush?> ForegroundProperty =
        AvaloniaProperty.Register<MarkdownView, IBrush?>(nameof(Foreground));

    public static readonly StyledProperty<IBrush?> CodeBackgroundProperty =
        AvaloniaProperty.Register<MarkdownView, IBrush?>(nameof(CodeBackground));

    public static readonly StyledProperty<IBrush?> AccentBrushProperty =
        AvaloniaProperty.Register<MarkdownView, IBrush?>(nameof(AccentBrush));

    public static readonly StyledProperty<IBrush?> DividerBrushProperty =
        AvaloniaProperty.Register<MarkdownView, IBrush?>(nameof(DividerBrush));

    public static readonly StyledProperty<double> BaseFontSizeProperty =
        AvaloniaProperty.Register<MarkdownView, double>(nameof(BaseFontSize), 13d);

    private static readonly Regex HeadingPattern = new(@"^(#{1,6})\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex RulePattern =
        new(@"^\s{0,3}((\*\s*){3,}|(-\s*){3,}|(_\s*){3,})$", RegexOptions.Compiled);
    private static readonly Regex ListPattern =
        new(@"^(\s*)([-*+]|\d+[.)])\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex TableSeparatorPattern =
        new(@"^\s*\|?[\s:|-]+\|?\s*$", RegexOptions.Compiled);

    private static readonly FontFamily CodeFont = new("Consolas,Menlo,Monaco,monospace");

    private static readonly double[] HeadingSizes = [18, 16.5, 15, 14, 14, 14];

    // 光标依赖 Avalonia 平台服务，延迟到真正需要时再创建
    private static Cursor? _handCursor;
    private static Cursor? _textCursor;
    private static Cursor HandCursor => _handCursor ??= new Cursor(StandardCursorType.Hand);
    private static Cursor TextCursor => _textCursor ??= new Cursor(StandardCursorType.Ibeam);

    private sealed record LinkRange(int Start, int Length, string Url);

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public IBrush? Foreground
    {
        get => GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public IBrush? CodeBackground
    {
        get => GetValue(CodeBackgroundProperty);
        set => SetValue(CodeBackgroundProperty, value);
    }

    public IBrush? AccentBrush
    {
        get => GetValue(AccentBrushProperty);
        set => SetValue(AccentBrushProperty, value);
    }

    public IBrush? DividerBrush
    {
        get => GetValue(DividerBrushProperty);
        set => SetValue(DividerBrushProperty, value);
    }

    public double BaseFontSize
    {
        get => GetValue(BaseFontSizeProperty);
        set => SetValue(BaseFontSizeProperty, value);
    }

    static MarkdownView()
    {
        TextProperty.Changed.AddClassHandler<MarkdownView>((x, _) => x.Rebuild());
        ForegroundProperty.Changed.AddClassHandler<MarkdownView>((x, _) => x.Rebuild());
        CodeBackgroundProperty.Changed.AddClassHandler<MarkdownView>((x, _) => x.Rebuild());
        AccentBrushProperty.Changed.AddClassHandler<MarkdownView>((x, _) => x.Rebuild());
        DividerBrushProperty.Changed.AddClassHandler<MarkdownView>((x, _) => x.Rebuild());
        BaseFontSizeProperty.Changed.AddClassHandler<MarkdownView>((x, _) => x.Rebuild());
    }

    private readonly DispatcherTimer _rebuildTimer;
    private bool _rebuildPending;

    public MarkdownView()
    {
        Spacing = 4;
        // 流式输出时 Text 每秒变化几十次，合并成约 12fps，避免整段控件反复销毁重建
        _rebuildTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _rebuildTimer.Tick += (_, _) =>
        {
            _rebuildTimer.Stop();
            if (!_rebuildPending) return;
            _rebuildPending = false;
            RebuildCore();
            _rebuildTimer.Start();
        };
    }

    private void Rebuild()
    {
        if (_rebuildTimer.IsEnabled)
        {
            _rebuildPending = true;
            return;
        }

        RebuildCore();
        _rebuildTimer.Start();
    }

    private void RebuildCore()
    {
        Children.Clear();

        var text = Text;
        if (string.IsNullOrWhiteSpace(text)) return;

        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var i = 0;
        while (i < lines.Length)
        {
            if (lines[i].Trim().Length == 0)
            {
                i++;
                continue;
            }

            if (TryCodeBlock(lines, ref i)) continue;
            if (TryTable(lines, ref i)) continue;

            var line = lines[i];
            var heading = HeadingPattern.Match(line);
            if (heading.Success)
            {
                AddHeading(heading.Groups[1].Value.Length, heading.Groups[2].Value);
                i++;
                continue;
            }

            if (RulePattern.IsMatch(line))
            {
                AddRule();
                i++;
                continue;
            }

            if (line.TrimStart().StartsWith('>'))
            {
                AddQuote(lines, ref i);
                continue;
            }

            if (ListPattern.IsMatch(line))
            {
                AddList(lines, ref i);
                continue;
            }

            AddParagraph(lines, ref i);
        }
    }

    private bool TryCodeBlock(string[] lines, ref int i)
    {
        if (!lines[i].TrimStart().StartsWith("```")) return false;

        var code = new StringBuilder();
        i++;
        while (i < lines.Length && !lines[i].TrimStart().StartsWith("```"))
        {
            if (code.Length > 0) code.Append('\n');
            code.Append(lines[i]);
            i++;
        }

        if (i < lines.Length) i++;
        AddCodeBlock(code.ToString());
        return true;
    }

    private bool TryTable(string[] lines, ref int i)
    {
        if (!IsTableStart(lines, i)) return false;

        var header = SplitRow(lines[i]);
        var rows = new List<string[]>();
        i += 2;
        while (i < lines.Length && lines[i].Contains('|') && lines[i].Trim().Length > 0)
        {
            rows.Add(SplitRow(lines[i]));
            i++;
        }

        AddTable(header, rows);
        return true;
    }

    private static bool IsTableStart(string[] lines, int index)
    {
        if (index + 1 >= lines.Length) return false;
        if (!lines[index].Contains('|')) return false;

        var separator = lines[index + 1];
        return separator.Contains('-') && separator.Contains('|') &&
               TableSeparatorPattern.IsMatch(separator);
    }

    private static string[] SplitRow(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.StartsWith('|')) trimmed = trimmed[1..];
        if (trimmed.EndsWith('|')) trimmed = trimmed[..^1];
        return trimmed.Split('|');
    }

    private void AddHeading(int level, string content)
    {
        var block = CreateTextBlock(HeadingSizes[Math.Clamp(level, 1, 6) - 1], FontWeight.Bold,
            new Thickness(0, 2, 0, 1));
        AppendInlines(block, content.Trim());
        Children.Add(block);
    }

    private void AddRule()
    {
        Children.Add(new Border
        {
            Height = 1,
            Background = DividerBrush,
            Margin = new Thickness(0, 3),
        });
    }

    private void AddQuote(string[] lines, ref int i)
    {
        var quoted = new List<string>();
        while (i < lines.Length && lines[i].TrimStart().StartsWith('>'))
        {
            quoted.Add(lines[i].TrimStart()[1..].TrimStart());
            i++;
        }

        var block = CreateTextBlock(BaseFontSize);
        for (var n = 0; n < quoted.Count; n++)
        {
            if (n > 0) block.Inlines!.Add(new LineBreak());
            AppendInlines(block, quoted[n]);
        }

        Children.Add(new Border
        {
            BorderBrush = AccentBrush ?? DividerBrush,
            BorderThickness = new Thickness(3, 0, 0, 0),
            Padding = new Thickness(8, 0, 0, 0),
            Child = block,
        });
    }

    private void AddList(string[] lines, ref int i)
    {
        while (i < lines.Length)
        {
            var match = ListPattern.Match(lines[i]);
            if (!match.Success) break;

            var indent = Math.Min(3, match.Groups[1].Value.Length / 2);
            var marker = match.Groups[2].Value;
            var prefix = marker is "-" or "*" or "+" ? "• " : marker + " ";

            var block = CreateTextBlock(BaseFontSize, margin: new Thickness(6 + indent * 14, 1, 0, 1));
            AppendInlines(block, prefix + match.Groups[3].Value);
            Children.Add(block);
            i++;
        }
    }

    private void AddParagraph(string[] lines, ref int i)
    {
        var block = CreateTextBlock(BaseFontSize);
        var first = true;
        while (i < lines.Length)
        {
            var line = lines[i];
            if (line.Trim().Length == 0) break;
            if (!first && IsBlockStart(lines, i)) break;

            if (!first) block.Inlines!.Add(new LineBreak());
            AppendInlines(block, line.TrimEnd());
            first = false;
            i++;
        }

        Children.Add(block);
    }

    private static bool IsBlockStart(string[] lines, int index)
    {
        var line = lines[index];
        return line.TrimStart().StartsWith("```") ||
               HeadingPattern.IsMatch(line) ||
               RulePattern.IsMatch(line) ||
               line.TrimStart().StartsWith('>') ||
               ListPattern.IsMatch(line) ||
               IsTableStart(lines, index);
    }

    private void AddCodeBlock(string code)
    {
        var block = new SelectableTextBlock
        {
            Text = code,
            FontFamily = CodeFont,
            FontSize = Math.Max(11, BaseFontSize - 1),
            Foreground = Foreground,
            TextWrapping = TextWrapping.NoWrap,
        };

        Children.Add(new Border
        {
            Background = CodeBackground,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7),
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = block,
            },
        });
    }

    private void AddTable(string[] header, List<string[]> rows)
    {
        var columns = Math.Max(1, header.Length);
        var grid = new Grid();
        for (var c = 0; c < columns; c++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var r = 0; r <= rows.Count; r++)
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (var c = 0; c < columns; c++)
            AddCell(grid, c < header.Length ? header[c] : "", c, 0, true);

        for (var r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            for (var c = 0; c < columns; c++)
                AddCell(grid, c < row.Length ? row[c] : "", c, r + 1, false);
        }

        Children.Add(new Border
        {
            BorderBrush = DividerBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Child = grid,
        });
    }

    private void AddCell(Grid grid, string content, int column, int row, bool header)
    {
        var weight = header ? FontWeight.SemiBold : FontWeight.Normal;
        var block = CreateTextBlock(Math.Max(11, BaseFontSize - 0.5), weight);
        AppendInlines(block, content.Trim());

        var cell = new Border
        {
            Child = block,
            Padding = new Thickness(8, 5),
            BorderBrush = DividerBrush,
            BorderThickness = new Thickness(column == 0 ? 0 : 1, row == 0 ? 0 : 1, 0, 0),
        };
        Grid.SetColumn(cell, column);
        Grid.SetRow(cell, row);
        grid.Children.Add(cell);
    }

    private TextBlock CreateTextBlock(double size, FontWeight weight = FontWeight.Normal,
        Thickness? margin = null)
    {
        // 用可选中控件，消息里的文字可以直接鼠标选中复制
        var block = new SelectableTextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = size,
            FontWeight = weight,
            Foreground = Foreground,
        };
        if (margin.HasValue) block.Margin = margin.Value;
        return block;
    }

    private void AppendInlines(TextBlock block, string text)
    {
        var position = 0;
        while (position < text.Length)
        {
            if (position + 1 < text.Length &&
                (text[position] == '*' || text[position] == '_') &&
                text[position + 1] == text[position])
            {
                var marker = text.Substring(position, 2);
                var end = text.IndexOf(marker, position + 2, StringComparison.Ordinal);
                if (end > position + 2)
                {
                    AddRun(block, text[(position + 2)..end], FontWeight.Bold);
                    position = end + 2;
                    continue;
                }
            }

            if (text[position] == '`')
            {
                var end = text.IndexOf('`', position + 1);
                if (end > position + 1)
                {
                    AddRun(block, text[(position + 1)..end], FontWeight.Normal,
                        FontStyle.Normal, code: true);
                    position = end + 1;
                    continue;
                }
            }

            if (text[position] is '*' or '_')
            {
                var end = text.IndexOf(text[position], position + 1);
                if (end > position + 1)
                {
                    AddRun(block, text[(position + 1)..end], FontWeight.Normal,
                        FontStyle.Italic);
                    position = end + 1;
                    continue;
                }
            }

            if (text[position] == '[')
            {
                var close = text.IndexOf(']', position + 1);
                if (close > position + 1 && close + 1 < text.Length && text[close + 1] == '(')
                {
                    var end = text.IndexOf(')', close + 2);
                    if (end > close + 2)
                    {
                        AddLink(block, text[(position + 1)..close], text[(close + 2)..end]);
                        position = end + 1;
                        continue;
                    }
                }
            }

            var next = FindNextMarker(text, position + 1);
            AddPlainText(block, text[position..next]);
            position = next;
        }
    }

    private static int FindNextMarker(string text, int start)
    {
        for (var i = start; i < text.Length; i++)
            if (text[i] is '*' or '_' or '`' or '[')
                return i;
        return text.Length;
    }

    /// <summary>链接文字和地址不同时把地址也显示出来；整段都可点击。</summary>
    private void AddLink(TextBlock block, string label, string url)
    {
        var shown = string.Equals(label, url, StringComparison.Ordinal) ? label : $"{label}（{url}）";
        var start = BlockTextLength(block);
        AddRun(block, shown, FontWeight.Normal, FontStyle.Normal, link: true);
        RegisterLink(block, start, shown.Length, url);
    }

    /// <summary>普通文字里出现的裸网址也变成可点击链接。</summary>
    private void AddPlainText(TextBlock block, string text)
    {
        var position = 0;
        while (position < text.Length)
        {
            var start = text.IndexOf("http", position, StringComparison.OrdinalIgnoreCase);
            if (start < 0 || !TryMatchUrl(text, start, out var url, out var end))
            {
                AddRun(block, text[position..], FontWeight.Normal);
                return;
            }

            if (start > position) AddRun(block, text[position..start], FontWeight.Normal);
            var offset = BlockTextLength(block);
            AddRun(block, url, FontWeight.Normal, FontStyle.Normal, link: true);
            RegisterLink(block, offset, url.Length, url);
            position = end;
        }
    }

    internal static bool TryMatchUrl(string text, int start, out string url, out int end)
    {
        url = "";
        end = start;
        // 只拦 ASCII 字母、数字和斜杠，中文紧贴网址时仍然识别
        if (start > 0 && (text[start - 1] is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '/'))
            return false;

        var prefix = text.AsSpan(start).StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? 8 :
            text.AsSpan(start).StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? 7 : 0;
        if (prefix == 0) return false;

        var i = start + prefix;
        while (i < text.Length && !char.IsWhiteSpace(text[i]) &&
               text[i] is not '）' and not ')' and not '，' and not ',' and not '。' and not '；' and not ';')
            i++;
        while (i > start + prefix && text[i - 1] is '.' or ',' or ';' or ':' or '!' or '?' or '。' or '，')
            i--;
        if (i <= start + prefix) return false;

        url = text[start..i];
        end = i;
        return true;
    }

    private static int BlockTextLength(TextBlock block)
    {
        if (block.Inlines == null) return 0;
        var length = 0;
        foreach (var inline in block.Inlines)
        {
            if (inline is Run run) length += run.Text?.Length ?? 0;
            else if (inline is LineBreak) length++;
        }
        return length;
    }

    private void RegisterLink(TextBlock block, int start, int length, string url)
    {
        if (length <= 0 || string.IsNullOrWhiteSpace(url)) return;
        if (block.Tag is not List<LinkRange> links)
        {
            links = new List<LinkRange>();
            block.Tag = links;
            // SelectableTextBlock 自己会处理指针事件，这里连已处理的事件也一起监听
            block.AddHandler(PointerReleasedEvent, OnLinkPointerReleased,
                RoutingStrategies.Bubble, handledEventsToo: true);
            block.AddHandler(PointerMovedEvent, OnLinkPointerMoved,
                RoutingStrategies.Bubble, handledEventsToo: true);
            block.AddHandler(PointerExitedEvent, OnLinkPointerExited,
                RoutingStrategies.Bubble, handledEventsToo: true);
        }
        links.Add(new LinkRange(start, length, url));
    }

    private static LinkRange? HitLink(TextBlock block, Point point)
    {
        if (block.Tag is not List<LinkRange> links || links.Count == 0) return null;
        var layout = block.TextLayout;
        if (layout == null) return null;
        var hit = layout.HitTestPoint(point);
        if (hit is not { IsInside: true } result) return null;

        foreach (var link in links)
            if (result.TextPosition >= link.Start && result.TextPosition <= link.Start + link.Length)
                return link;
        return null;
    }

    private async void OnLinkPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is not TextBlock block) return;
        if (e.InitialPressMouseButton != MouseButton.Left) return;
        // 拖选文字时不触发跳转
        if (block is SelectableTextBlock selection && selection.SelectionStart != selection.SelectionEnd) return;

        var link = HitLink(block, e.GetPosition(block));
        if (link == null) return;
        e.Handled = true;
        await LaunchAsync(link.Url);
    }

    private void OnLinkPointerMoved(object? sender, PointerEventArgs e)
    {
        if (sender is not TextBlock block) return;
        block.Cursor = HitLink(block, e.GetPosition(block)) != null ? HandCursor : TextCursor;
    }

    private static void OnLinkPointerExited(object? sender, PointerEventArgs e)
    {
        if (sender is TextBlock block) block.Cursor = TextCursor;
    }

    private async Task LaunchAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return;

        var top = TopLevel.GetTopLevel(this);
        if (top?.Launcher == null) return;
        try
        {
            await top.Launcher.LaunchUriAsync(uri);
        }
        catch
        {
            // 打开浏览器失败时保持聊天内容不变
        }
    }

    private void AddRun(TextBlock block, string text, FontWeight weight,
        FontStyle style = FontStyle.Normal, bool code = false, bool link = false)
    {
        if (text.Length == 0) return;

        var run = new Run(text)
        {
            FontWeight = weight,
            FontStyle = style,
        };

        if (code)
        {
            run.FontFamily = CodeFont;
            run.Foreground = AccentBrush ?? Foreground;
        }
        else if (link)
        {
            run.Foreground = AccentBrush ?? Foreground;
            run.TextDecorations = TextDecorations.Underline;
        }

        block.Inlines!.Add(run);
    }
}
