using SolarWin.Helpers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;

namespace SolarWin.Controls;

public sealed partial class CodeSnippetCard : UserControl
{
    private const int MaxRenderedCharacters = 100_000;
    private CancellationTokenSource? _highlight;
    private string? _displayedCode;
    private bool _highlightComplete;
    private static readonly Brush TransparentBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private static readonly Brush KeywordBrush = BrushFromArgb(0xFF, 0xC6, 0x78, 0xDD);
    private static readonly Brush StringBrush = BrushFromArgb(0xFF, 0x98, 0xC3, 0x79);
    private static readonly Brush NumberBrush = BrushFromArgb(0xFF, 0xD1, 0x9A, 0x66);
    private static readonly Brush CommentBrush = BrushFromArgb(0xFF, 0x7F, 0x89, 0x98);

    public CodeSnippetCard()
    {
        InitializeComponent();
        Loaded += (_, _) => RenderCode();
        Unloaded += (_, _) => CancelHighlight();
    }

    public static readonly DependencyProperty CodeProperty = DependencyProperty.Register(
        nameof(Code),
        typeof(string),
        typeof(CodeSnippetCard),
        new PropertyMetadata(string.Empty, OnSnippetChanged));

    public static readonly DependencyProperty CodeLanguageProperty = DependencyProperty.Register(
        nameof(CodeLanguage),
        typeof(string),
        typeof(CodeSnippetCard),
        new PropertyMetadata(string.Empty, OnSnippetChanged));

    public string Code
    {
        get => (string)GetValue(CodeProperty);
        set => SetValue(CodeProperty, value);
    }

    public string CodeLanguage
    {
        get => (string)GetValue(CodeLanguageProperty);
        set => SetValue(CodeLanguageProperty, value);
    }

    private static void OnSnippetChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        if (sender is CodeSnippetCard { IsLoaded: true } card) card.RenderCode();
    }

    private void CancelHighlight()
    {
        _highlight?.Cancel();
        _highlight = null;
    }

    private void RenderCode()
    {
        LanguageLabel.Text = FormatLanguage(CodeLanguage);
        if (_displayedCode == Code && (_highlightComplete || _highlight is not null)) return;
        CancelHighlight();
        _displayedCode = Code;
        _highlightComplete = false;
        CopyButton.Content = "复制";
        var raw = string.IsNullOrEmpty(Code) ? " " : Code;
        var clipped = raw.Length > MaxRenderedCharacters ? raw[..MaxRenderedCharacters] : raw;
        var source = clipped.AsSpan().Contains('\t') ? clipped.Replace("\t", "    ") : clipped;
        if (raw.Length > MaxRenderedCharacters)
            source += "\n\n… 仅显示前 100,000 个字符，复制按钮仍会复制完整代码。";

        CodeText.TextHighlighters.Clear();
        CodeText.Text = source;
        _highlight = new CancellationTokenSource();
        _ = HighlightAsync(source, _highlight);
    }

    private async Task HighlightAsync(string source, CancellationTokenSource request)
    {
        try
        {
            var token = request.Token;
            var spans = await Task.Run(() => CodeHighlighting.Tokenize(source, token), token);
            if (!ReferenceEquals(request, _highlight) || !IsLoaded) return;

            // Four color ranges share a single selectable text layout without LINQ GroupBy allocations.
            TextHighlighter?[] buckets = new TextHighlighter?[4];
            for (var i = 0; i < spans.Count; i++)
            {
                var span = spans[i];
                var slot = (int)span.Color;
                var highlighter = buckets[slot];
                if (highlighter is null)
                {
                    highlighter = new TextHighlighter
                    {
                        Background = TransparentBrush,
                        Foreground = span.Color switch
                        {
                            CodeHighlighting.Kind.Comment => CommentBrush,
                            CodeHighlighting.Kind.String => StringBrush,
                            CodeHighlighting.Kind.Number => NumberBrush,
                            _ => KeywordBrush,
                        },
                    };
                    buckets[slot] = highlighter;
                }

                highlighter.Ranges.Add(new TextRange { StartIndex = span.Start, Length = span.Length });
            }

            for (var i = 0; i < buckets.Length; i++)
            {
                if (buckets[i] is { } highlighter)
                {
                    CodeText.TextHighlighters.Add(highlighter);
                }
            }
            _highlightComplete = true;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_highlight, request)) _highlight = null;
            request.Dispose();
        }
    }

    private void CopyButton_OnClick(object sender, RoutedEventArgs e)
    {
        var package = new DataPackage();
        package.SetText(Code ?? string.Empty);
        Clipboard.SetContent(package);
        Clipboard.Flush();
        CopyButton.Content = "已复制";
    }

    private static string FormatLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return "CODE";
        }

        return language.Trim().ToLowerInvariant() switch
        {
            "cs" or "csharp" => "C#",
            "js" or "javascript" => "JAVASCRIPT",
            "ts" or "typescript" => "TYPESCRIPT",
            "py" or "python" => "PYTHON",
            "ps1" or "powershell" => "POWERSHELL",
            "sh" or "bash" or "shell" => "SHELL",
            "html" => "HTML",
            "xml" or "xaml" => "XAML",
            "json" => "JSON",
            "sql" => "SQL",
            var value => value.ToUpperInvariant(),
        };
    }

    private static Brush BrushFromArgb(byte a, byte r, byte g, byte b) =>
        new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(a, r, g, b));
}
