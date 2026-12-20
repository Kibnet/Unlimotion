using System;
using System.Linq;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Unlimotion.Services;

namespace Unlimotion.Views;

internal sealed class DescriptionRenderer(StackPanel container, Func<string, DescriptionLink, Button> makeLink)
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder
    {
        MaximumNestingDepth = 32,
        PreciseSourceLocation = true
    }.Build();

    private static readonly Regex Addresses = new(
        """(?:^|\s)(?:https?://[^\s<>"]+|obsidian://open\?[^\s<>"]+|"[a-z]:[\\/][^"\r\n]+"|[a-z]:[\\/][^\s<>"]+)""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private string source = "";
    private int nodes;

    internal void Render(string markdown)
    {
        source = markdown;
        if (source.Length > 100_000) throw new InvalidOperationException();
        foreach (var block in Markdown.Parse(source, Pipeline)) RenderBlock(block, 0, "");
    }

    private string Original(MarkdownObject node) => source[node.Span.Start..(node.Span.End + 1)];

    private void RenderBlock(Block block, int depth, string prefix)
    {
        if (++nodes > 2500) throw new InvalidOperationException();
        if (block is ListBlock list)
        {
            var index = int.TryParse(list.OrderedStart, out var first) ? first : 1;
            foreach (var item in list)
                RenderBlock(item, depth + 1, list.IsOrdered ? $"{index++}. " : "• ");
            return;
        }

        if (block is ContainerBlock group)
        {
            foreach (var child in group)
            {
                RenderBlock(child, group is QuoteBlock ? depth + 1 : depth, group is QuoteBlock ? "│ " : prefix);
                prefix = "";
            }
            return;
        }

        var text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(Math.Min(48, depth * 10), 2, 0, 3)
        };
        if (block is HeadingBlock heading)
        {
            text.FontWeight = FontWeight.Bold;
            text.FontSize = Math.Max(16, 25 - heading.Level * 2);
        }

        if (prefix != "") text.Inlines!.Add(new Run(prefix));
        if (block is CodeBlock code)
        {
            text.FontFamily = new FontFamily("Consolas, monospace");
            text.Inlines!.Add(new Run(code.Lines.ToString()));
        }
        else if (block is LeafBlock { Inline: { } inline })
            RenderInline(text.Inlines!, inline, false, false);
        else
            text.Inlines!.Add(new Run(Original(block)));
        container.Children.Add(text);
    }

    private void RenderInline(InlineCollection runs, ContainerInline parent, bool bold, bool italic)
    {
        void Write(string value, bool code = false)
        {
            var run = new Run(value);
            if (bold) run.FontWeight = FontWeight.Bold;
            if (italic) run.FontStyle = FontStyle.Italic;
            if (code) run.FontFamily = new FontFamily("Consolas, monospace");
            runs.Add(run);
        }

        void Link(string label, string? url, string fallback)
        {
            if (DescriptionLink.Parse(url) is { } target)
            {
                if (++nodes > 2500) throw new InvalidOperationException();
                runs.Add(new InlineUIContainer(makeLink(string.IsNullOrWhiteSpace(label) ? target.Address : label, target)));
            }
            else Write(fallback);
        }

        foreach (var inline in parent)
        {
            if (++nodes > 2500) throw new InvalidOperationException();
            switch (inline)
            {
                case LinkInline { IsImage: false } link:
                    var label = string.Concat(link.Select(i => i is LiteralInline l ? l.Content.ToString() : Original(i)));
                    Link(label, link.Url, Original(link));
                    break;
                case AutolinkInline auto:
                    Link(auto.Url, auto.Url, Original(auto));
                    break;
                case EmphasisInline em:
                    RenderInline(runs, em, bold || em.DelimiterCount > 1, italic || em.DelimiterCount == 1);
                    break;
                case CodeInline code:
                    Write(code.Content, true);
                    break;
                case LineBreakInline:
                    runs.Add(new LineBreak());
                    break;
                case LiteralInline literal:
                    var value = literal.Content.ToString();
                    // Paths with spaces need quotes or an explicit Markdown destination.
                    var end = 0;
                    foreach (Match match in Addresses.Matches(value))
                    {
                        var token = match.Value.TrimStart().TrimEnd('.', ',', ';', '!', ')');
                        var start = match.Index + match.Value.Length - match.Value.TrimStart().Length;
                        if (start > end) Write(value[end..start]);
                        Link(token.Trim('"'), token.Trim('"'), token);
                        end = start + token.Length;
                    }
                    if (end < value.Length) Write(value[end..]);
                    break;
                default:
                    Write(Original(inline));
                    break;
            }
        }
    }
}
