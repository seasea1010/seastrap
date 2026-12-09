using Seastrap.UI.ViewModels;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Markdig;
using System.Windows.Media;

namespace Seastrap.UI.Elements.Controls
{
    /// <summary>
    /// TextBlock with markdown support.
    /// </summary>
    [ContentProperty("MarkdownText")]
    [Localizability(LocalizationCategory.Text)]
    class MarkdownTextBlock : TextBlock
    {
        private static readonly MarkdownPipeline _markdownPipeline = new MarkdownPipelineBuilder()
                .UseEmphasisExtras(Markdig.Extensions.EmphasisExtras.EmphasisExtraOptions.Marked) // enable '==' support
                .UseSoftlineBreakAsHardlineBreak()
                .Build();

        public static readonly DependencyProperty MarkdownTextProperty =
            DependencyProperty.Register(nameof(MarkdownText), typeof(string), typeof(MarkdownTextBlock),
                new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender, OnTextMarkdownChanged));

        [Localizability(LocalizationCategory.Text)]
        public string MarkdownText
        {
            get => (string)GetValue(MarkdownTextProperty);
            set => SetValue(MarkdownTextProperty, value);
        }

        // Convert one Markdig inline (and, for containers, every
        // child) to WPF. Unknown inline kinds keep their plain text
        // instead of silently disappearing from the message.
        private static System.Windows.Documents.Inline? ConvertInline(Markdig.Syntax.Inlines.Inline? inline)
        {
            switch (inline)
            {
                case null:
                    return null;

                case LiteralInline literal:
                    return new Run(literal.Content.ToString());

                case CodeInline code:
                    return new Run(code.Content);

                case HtmlInline html:
                    return new Run(html.Tag);

                case LineBreakInline:
                    return new LineBreak();

                case AutolinkInline autolink:
                {
                    string url = autolink.Url ?? string.Empty;
                    var run = new Run(url);

                    return IsWebUrl(url)
                        ? new Hyperlink(run)
                        {
                            Command = GlobalViewModel.OpenWebpageCommand,
                            CommandParameter = url
                        }
                        : run;
                }

                case LinkInline link:
                {
                    var span = ConvertChildren(link);

                    if (span.Inlines.Count == 0 && !string.IsNullOrEmpty(link.Url))
                        span.Inlines.Add(new Run(link.Url));

                    if (IsWebUrl(link.Url))
                    {
                        var hyperlink = new Hyperlink
                        {
                            Command = GlobalViewModel.OpenWebpageCommand,
                            CommandParameter = link.Url
                        };
                        hyperlink.Inlines.Add(span);
                        return hyperlink;
                    }

                    return span;
                }

                case EmphasisInline emphasis:
                {
                    Span span = emphasis.DelimiterChar switch
                    {
                        '*' or '_' when emphasis.DelimiterCount == 1 => new Italic(),
                        '*' or '_' => new Bold(),
                        '~' => new Span { TextDecorations = System.Windows.TextDecorations.Strikethrough },
                        _ => new Span()
                    };

                    if (emphasis.DelimiterChar == '=')
                        span.Background = new SolidColorBrush(Color.FromArgb(50, 255, 255, 255));

                    AddChildren(span, emphasis);
                    return span;
                }

                case ContainerInline container:
                    return ConvertChildren(container);

                default:
                {
                    string text = PlainText(inline);
                    return text.Length == 0 ? null : new Run(text);
                }
            }
        }

        private static bool IsWebUrl(string? url)
            => !string.IsNullOrEmpty(url)
                && (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

        private static Span ConvertChildren(ContainerInline container)
        {
            var span = new Span();
            AddChildren(span, container);
            return span;
        }

        private static void AddChildren(Span span, ContainerInline container)
        {
            for (var child = container.FirstChild; child is not null; child = child.NextSibling)
            {
                var converted = ConvertInline(child);

                if (converted is not null)
                    span.Inlines.Add(converted);
            }
        }

        private static string PlainText(Markdig.Syntax.Inlines.Inline inline)
        {
            var builder = new System.Text.StringBuilder();
            AppendPlainText(builder, inline);
            return builder.ToString();
        }

        private static void AppendPlainText(System.Text.StringBuilder builder, Markdig.Syntax.Inlines.Inline inline)
        {
            switch (inline)
            {
                case LiteralInline literal:
                    builder.Append(literal.Content.ToString());
                    break;
                case CodeInline code:
                    builder.Append(code.Content);
                    break;
                case HtmlInline html:
                    builder.Append(html.Tag);
                    break;
                case AutolinkInline autolink:
                    builder.Append(autolink.Url);
                    break;
                case ContainerInline container:
                    for (var child = container.FirstChild; child is not null; child = child.NextSibling)
                        AppendPlainText(builder, child);
                    break;
                case LeafInline leaf:
                    // last resort for inline kinds with no text model
                    // of their own: keep whatever they render as
                    builder.Append(leaf.ToString());
                    break;
            }
        }

        private bool AddBlock(Markdig.Syntax.Block block)
        {
            switch (block)
            {
                case LeafBlock leaf when leaf.Inline is not null:
                {
                    var span = ConvertChildren(leaf.Inline);
                    Inlines.Add(span);
                    return span.Inlines.Count > 0;
                }

                case ContainerBlock container:
                {
                    bool added = false;

                    foreach (var child in container)
                    {
                        if (added)
                        {
                            Inlines.Add(new LineBreak());
                            Inlines.Add(new LineBreak());
                        }

                        added |= AddBlock(child);
                    }

                    return added;
                }

                case CodeBlock code:
                {
                    string text = code.Lines.ToString().TrimEnd();
                    if (text.Length == 0)
                        return false;

                    Inlines.Add(new Run(text));
                    return true;
                }

                case HtmlBlock html:
                {
                    string text = html.Lines.ToString().Trim();
                    if (text.Length == 0)
                        return false;

                    Inlines.Add(new Run(text));
                    return true;
                }

                default:
                    return false;
            }
        }

        private static void OnTextMarkdownChanged(DependencyObject dependencyObject, DependencyPropertyChangedEventArgs dependencyPropertyChangedEventArgs)
        {
            if (dependencyObject is not MarkdownTextBlock markdownTextBlock)
                return;

            markdownTextBlock.Inlines.Clear();

            if (dependencyPropertyChangedEventArgs.NewValue is not string rawDocument
                || string.IsNullOrEmpty(rawDocument))
                return;

            var document = Markdown.Parse(rawDocument, _markdownPipeline);

            if (document.Count == 0)
                return;

            bool added = false;

            foreach (var block in document)
            {
                if (added)
                {
                    markdownTextBlock.Inlines.Add(new LineBreak());
                    markdownTextBlock.Inlines.Add(new LineBreak());
                }

                added |= markdownTextBlock.AddBlock(block);
            }
        }
    }
}
