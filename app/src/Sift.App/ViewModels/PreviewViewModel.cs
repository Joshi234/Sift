using CommunityToolkit.Mvvm.ComponentModel;
using Sift.App.Highlighting;
using Sift.App.Services;

namespace Sift.App.ViewModels;

/// <summary>What the preview pane shows: one file's text, its matches and the selected match.</summary>
public sealed partial class PreviewViewModel : ObservableObject
{
    public const int HighlightLimitChars = 32 * 1024 * 1024;
    public static readonly string[] MarkdownExtensions = { ".md", ".markdown", ".mdx" };

    public static bool IsMarkdownPath(string? path) =>
        path is not null && MarkdownExtensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    [ObservableProperty] private string? _path;
    [ObservableProperty] private string? _text;
    /// <summary>Shown instead of the text when the file can't be read (binary, missing...).</summary>
    [ObservableProperty] private string? _message;
    [ObservableProperty] private bool _isMarkdown;
    [ObservableProperty] private bool _showRendered = true;
    [ObservableProperty] private string _headerPath = "";
    [ObservableProperty] private string _headerLine = "";

    public ILexer Lexer { get; private set; } = Languages.Plain;
    public string[] Lines { get; private set; } = Array.Empty<string>();
    public IReadOnlyList<LineSpan> Matches { get; private set; } = Array.Empty<LineSpan>();
    public LineSpan? Target { get; private set; }
    public bool HasDocument => Text is not null;
    /// <summary>The rendered Markdown view is active (otherwise the source view).</summary>
    public bool RenderMarkdown => IsMarkdown && ShowRendered && Text is not null;
    public bool Highlighting => Text is not null && Lexer != Languages.Plain && Text.Length <= HighlightLimitChars;

    /// <summary>A new document (or message) was set; views reload.</summary>
    public event Action? DocumentChanged;
    /// <summary>Only the selected match / mode changed; views re-target.</summary>
    public event Action? TargetChanged;

    partial void OnShowRenderedChanged(bool value) => DocumentChanged?.Invoke();

    public void Clear()
    {
        Path = null; Text = null; Message = null; IsMarkdown = false;
        HeaderPath = ""; HeaderLine = "";
        Lines = Array.Empty<string>();
        Matches = Array.Empty<LineSpan>();
        Target = null;
        Lexer = Languages.Plain;
        DocumentChanged?.Invoke();
    }

    public void SetMessage(string path, string headerPath, string message)
    {
        Clear();
        Path = path;
        HeaderPath = headerPath;
        Message = message;
        DocumentChanged?.Invoke();
    }

    public void SetDocument(string path, string text, Models.ResultFile file)
    {
        Path = path;
        Message = null;
        Text = text;
        IsMarkdown = IsMarkdownPath(path);
        Lexer = file.Lexer;
        Lines = text.Split('\n');
        var lines = Lines;
        Matches = HighlightMapper.Map(file.Hits, n => n >= 1 && n <= lines.Length ? lines[n - 1] : null);
        Target = null;
        DocumentChanged?.Invoke();
    }

    public void SetTarget(string headerPath, Protocol.Hit? hit)
    {
        HeaderPath = headerPath;
        HeaderLine = hit is null ? "" : $":{hit.Line}";
        Target = null;
        if (hit is { Spans.Length: > 0 } && Lines.Length >= hit.Line && hit.Line >= 1)
        {
            var one = HighlightMapper.Map(new[] { hit }, n => n >= 1 && n <= Lines.Length ? Lines[n - 1] : null, 1);
            if (one.Count > 0) Target = one[0];
        }
        if (Target is null && hit is not null)
            Target = new LineSpan(hit.Line, Math.Max(0, hit.Col - 1), hit.Spans.Length > 0 ? Math.Max(0, hit.Spans[0][1] - hit.Spans[0][0]) : 0);
        TargetChanged?.Invoke();
    }
}
