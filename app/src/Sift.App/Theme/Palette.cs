using Avalonia.Media;

namespace Sift.App.Theme;

/// <summary>One Dark Pro, exactly the colors of Sift 1 (Python, see git history).</summary>
public static class Palette
{
    public static readonly Color Bg = Color.Parse("#21252b");          // window chrome
    public static readonly Color Panel = Color.Parse("#282c34");       // editor / lists
    public static readonly Color Input = Color.Parse("#1d1f23");
    public static readonly Color Raised = Color.Parse("#2c313a");      // buttons, pills
    public static readonly Color Border = Color.Parse("#181a1f");
    public static readonly Color Rule = Color.Parse("#3e4452");
    public static readonly Color Text = Color.Parse("#abb2bf");
    public static readonly Color Bright = Color.Parse("#d7dae0");
    public static readonly Color Dim = Color.Parse("#7f848e");
    public static readonly Color Faint = Color.Parse("#5c6370");
    public static readonly Color Gutter = Color.Parse("#495162");
    public static readonly Color Accent = Color.Parse("#61afef");
    public static readonly Color Button = Color.Parse("#4d78cc");
    public static readonly Color MatchBg = Color.Parse("#314365");     // other matches in the preview
    public static readonly Color HitBg = Color.Parse("#42557b");       // matches in the results list
    public static readonly Color TargetBg = Color.Parse("#5a6f9c");    // the selected match
    public static readonly Color Select = Color.Parse("#323842");
    public static readonly Color Hover = Color.Parse("#2c313a");
    public static readonly Color CurLine = Color.Parse("#2c313c");
    public static readonly Color TextSelect = Color.Parse("#3e4451");
    public static readonly Color Error = Color.Parse("#e06c75");

    public static readonly Color CodeBg = Color.Parse("#21252b");
    public static readonly Color InlineCodeBg = Color.Parse("#2c313a");

    public static IBrush B(Color c) => new Avalonia.Media.Immutable.ImmutableSolidColorBrush(c);

    public static readonly IBrush BgBrush = B(Bg), PanelBrush = B(Panel), TextBrush = B(Text), BrightBrush = B(Bright),
        DimBrush = B(Dim), FaintBrush = B(Faint), GutterBrush = B(Gutter), AccentBrush = B(Accent), RaisedBrush = B(Raised),
        HitBgBrush = B(HitBg), MatchBgBrush = B(MatchBg), TargetBgBrush = B(TargetBg), RuleBrush = B(Rule), ErrorBrush = B(Error);

    private static readonly Dictionary<string, IBrush> TokenBrushes = Highlighting.TokenColors.Hex
        .ToDictionary(kv => kv.Key, kv => B(Color.Parse(kv.Value)));

    public static IBrush TokenBrush(string token) => TokenBrushes.TryGetValue(token, out var b) ? b : TextBrush;

    public const string UiFont = "Segoe UI Variable Text, Segoe UI, SF Pro Text, Inter, Cantarell, Noto Sans, sans-serif";
    public const string MonoFont = "Cascadia Mono, JetBrains Mono, Consolas, SF Mono, Menlo, DejaVu Sans Mono, Liberation Mono, monospace";
}
