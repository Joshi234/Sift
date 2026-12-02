using System.Text.RegularExpressions;

namespace Sift.App.Highlighting;

/// <summary>One colored run inside a line: [Start, End) in UTF-16 units, plus its token name.</summary>
public readonly record struct Tok(int Start, int End, string Type);

/// <summary>
/// Line tokenizer carrying an integer state between lines (block comments, multi-line strings,
/// tags spanning lines, script blocks in HTML ...). A direct port of the Sift 1 (Python, see git history) lexers.
/// </summary>
public interface ILexer
{
    string Name { get; }
    (List<Tok> Tokens, int State) Tokenize(string text, int state = 0);
}

/// <summary>The One Dark Pro token colors from Sift 1 (Python, see git history), hex strings.</summary>
public static class TokenColors
{
    public static readonly IReadOnlyDictionary<string, string> Hex = new Dictionary<string, string>
    {
        ["text"] = "#abb2bf",
        ["comment"] = "#7f848e",
        ["keyword"] = "#c678dd",
        ["storage"] = "#c678dd",
        ["constant"] = "#d19a66",
        ["number"] = "#d19a66",
        ["string"] = "#98c379",
        ["escape"] = "#56b6c2",
        ["function"] = "#61afef",
        ["type"] = "#e5c07b",
        ["property"] = "#e06c75",
        ["variable"] = "#e06c75",
        ["operator"] = "#56b6c2",
        ["punct"] = "#abb2bf",
        ["tag"] = "#e06c75",
        ["attr"] = "#d19a66",
        ["preproc"] = "#c678dd",
        ["builtin"] = "#56b6c2",
        ["key"] = "#e06c75",
        ["selclass"] = "#d19a66",
        ["selid"] = "#61afef",
        ["heading"] = "#e06c75",
        ["bold"] = "#d19a66",
        ["italic"] = "#c678dd",
        ["link"] = "#61afef",
        ["code"] = "#98c379",
        ["listmark"] = "#e06c75",
        ["quote"] = "#7f848e",
    };

    public static readonly IReadOnlySet<string> Italic = new HashSet<string> { "comment", "italic", "quote" };
    public static readonly IReadOnlySet<string> Bold = new HashSet<string> { "heading", "bold" };

    public static string HexFor(string token) => Hex.TryGetValue(token, out var h) ? h : Hex["text"];
}

public sealed class RegexLexer : ILexer
{
    /// <summary>Rule marker: classify the identifier through the keyword sets / context.</summary>
    public const string Ident = "\0ident";

    private readonly record struct Multi(Regex End, string Token);

    private readonly HashSet<string> _keywords, _storage, _constants, _builtins;
    private readonly bool _ci, _memberProps, _pascalTypes, _capsConstants;
    private readonly string? _identDefault;
    private readonly List<Multi> _ml = new();
    private readonly List<string?> _ruleTok = new();
    private readonly Regex _master;
    private readonly List<int> _mGroups = new();
    private readonly List<int> _rGroups = new();

    public string Name { get; }

    public RegexLexer(string name, (string Pattern, string? Token)[] rules,
        (string Start, string End, string Token)[]? multiline = null,
        string keywords = "", string storage = "", string constants = "", string builtins = "",
        bool ci = false, string? identDefault = null, bool memberProps = true,
        bool pascalTypes = true, bool capsConstants = true)
    {
        Name = name;
        _ci = ci;
        var cmp = ci ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        HashSet<string> Set(string s) => new(s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), cmp);
        _keywords = Set(keywords);
        _storage = Set(storage);
        _constants = Set(constants);
        _builtins = Set(builtins);
        _identDefault = identDefault;
        _memberProps = memberProps;
        _pascalTypes = pascalTypes;
        _capsConstants = capsConstants;
        var flags = RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture | (ci ? RegexOptions.IgnoreCase : 0);

        var parts = new List<string>();
        int i = 0;
        foreach (var (start, end, tok) in multiline ?? Array.Empty<(string, string, string)>())
        {
            parts.Add($"(?<m{i}>{start})");
            _ml.Add(new Multi(new Regex(@"\G(?:" + end + ")", flags), tok));
            i++;
        }
        int j = 0;
        foreach (var (pat, tok) in rules)
        {
            parts.Add($"(?<r{j}>{pat})");
            _ruleTok.Add(tok);
            j++;
        }
        _master = new Regex(string.Join("|", parts), flags | RegexOptions.Multiline);
        for (int k = 0; k < i; k++) _mGroups.Add(_master.GroupNumberFromName("m" + k));
        for (int k = 0; k < j; k++) _rGroups.Add(_master.GroupNumberFromName("r" + k));
    }

    private static bool IsUpperWord(string w)
    {
        bool cased = false;
        foreach (char c in w)
        {
            if (char.IsLower(c)) return false;
            if (char.IsUpper(c)) cased = true;
        }
        return cased;
    }

    private string? Classify(string text, int s, int e)
    {
        string w = text.Substring(s, e - s);
        if (_keywords.Contains(w)) return "keyword";
        if (_storage.Contains(w)) return "storage";
        if (_constants.Contains(w)) return "constant";
        if (_builtins.Contains(w)) return "builtin";
        int n = text.Length, j = e;
        while (j < n && text[j] == ' ') j++;
        if (j < n && text[j] == '(') return "function";
        if (_memberProps && s > 0 && text[s - 1] == '.') return "property";
        if (_capsConstants && w.Length > 1 && IsUpperWord(w)) return "constant";
        if (_pascalTypes && char.IsUpper(w[0])) return "type";
        return _identDefault;
    }

    public (List<Tok> Tokens, int State) Tokenize(string text, int state = 0)
    {
        var output = new List<Tok>();
        int pos = 0, n = text.Length;
        if (state > 0)
        {
            var (endRe, tok) = (_ml[state - 1].End, _ml[state - 1].Token);
            var m0 = endRe.Match(text, 0);
            if (!m0.Success)
            {
                output.Add(new Tok(0, n, tok));
                return (output, state);
            }
            output.Add(new Tok(0, m0.Index + m0.Length, tok));
            pos = m0.Index + m0.Length;
        }

        while (pos < n)
        {
            var m = _master.Match(text, pos);
            if (!m.Success) break;
            int s = m.Index, e = s + m.Length;
            int idx = -1;
            for (int k = 0; k < _mGroups.Count; k++)
                if (m.Groups[_mGroups[k]].Success) { idx = k; break; }
            if (idx >= 0)
            {
                var (endRe, tok) = (_ml[idx].End, _ml[idx].Token);
                var em = endRe.Match(text, e);
                if (em.Success)
                {
                    output.Add(new Tok(s, em.Index + em.Length, tok));
                    pos = em.Index + em.Length;
                    continue;
                }
                output.Add(new Tok(s, n, tok));
                return (output, idx + 1);
            }
            int r = 0;
            for (int k = 0; k < _rGroups.Count; k++)
                if (m.Groups[_rGroups[k]].Success) { r = k; break; }
            string? t = _ruleTok[r];
            if (ReferenceEquals(t, Ident) || t == Ident) t = Classify(text, s, e);
            if (t is not null && e > s) output.Add(new Tok(s, e, t));
            pos = e > s ? e : s + 1;
        }
        return (output, 0);
    }
}

/// <summary>
/// HTML / XML / XAML / Razor, with &lt;script&gt; and &lt;style&gt; handed to the TypeScript and CSS lexers.
/// State: 0 text, 1 comment, 2 inside a tag, 3/4 inside a script/style opening tag,
/// 1000+n script body, 2000+n style body.
/// </summary>
public sealed class HtmlLexer : ILexer
{
    private static readonly Regex TagRe = new(
        @"\G(?:(?<open></?)(?<name>[\w:.\-]+)|(?<close>/?>)|(?<str>""[^""]*""?|'[^']*'?)|(?<eq>=)|(?<attr>[^\s=<>""'/]+)|(?<slash>/))",
        RegexOptions.CultureInvariant);

    private static readonly Regex TextRe = new(
        @"<!--|<!\[CDATA\[|<![A-Za-z][^>]*>?|<\?[^>]*>?|<(?=/?[A-Za-z_])|&#?\w+;|@[\w.]+",
        RegexOptions.CultureInvariant);

    private readonly bool _razor;
    public HtmlLexer(bool razor = false) => _razor = razor;
    public string Name => "HTML";

    public (List<Tok> Tokens, int State) Tokenize(string text, int state = 0)
    {
        var output = new List<Tok>();
        int pos = 0, n = text.Length;
        while (true)
        {
            if (state == 1)
            {
                int end = text.IndexOf("-->", pos, StringComparison.Ordinal);
                if (end == -1) { output.Add(new Tok(pos, n, "comment")); return (output, 1); }
                output.Add(new Tok(pos, end + 3, "comment"));
                pos = end + 3; state = 0;
            }
            else if (state is 2 or 3 or 4)
            {
                (pos, bool closed, _) = ScanTag(text, pos, output, atStart: false);
                if (!closed) return (output, state);
                state = state == 2 ? 0 : state == 3 ? 1000 : 2000;
            }
            else if (state >= 1000)
            {
                bool script = state < 2000;
                ILexer sub = script ? Languages.TypeScript : Languages.Css;
                string closer = script ? "</script" : "</style";
                int baseState = script ? 1000 : 2000;
                int end = text.IndexOf(closer, pos, StringComparison.OrdinalIgnoreCase);
                string region = end == -1 ? text.Substring(pos) : text.Substring(pos, end - pos);
                var (toks, subState) = sub.Tokenize(region, state - baseState);
                foreach (var t in toks) output.Add(new Tok(t.Start + pos, t.End + pos, t.Type));
                if (end == -1) return (output, baseState + subState);
                pos = end; state = 0;
            }
            else
            {
                var m = TextRe.Match(text, pos);
                if (!m.Success) return (output, 0);
                int s = m.Index, e = s + m.Length;
                string tok = m.Value;
                if (tok == "<!--") { pos = s; state = 1; }
                else if (tok.StartsWith("<![CDATA[", StringComparison.Ordinal))
                {
                    int end = text.IndexOf("]]>", e, StringComparison.Ordinal);
                    output.Add(new Tok(s, end == -1 ? n : end + 3, "string"));
                    if (end == -1) return (output, 0);
                    pos = end + 3;
                }
                else if (tok.StartsWith("<!", StringComparison.Ordinal)) { output.Add(new Tok(s, e, "keyword")); pos = e; }
                else if (tok.StartsWith("<?", StringComparison.Ordinal)) { output.Add(new Tok(s, e, "preproc")); pos = e; }
                else if (tok == "<")
                {
                    (pos, bool closed, string? name) = ScanTag(text, s, output, atStart: true);
                    string lname = (name ?? "").ToLowerInvariant();
                    bool opening = !(s + 1 < n && text[s + 1] == '/');
                    bool special = opening && (lname == "script" || lname == "style")
                                   && !text.AsSpan(0, pos).EndsWith("/>".AsSpan());
                    if (!closed)
                    {
                        state = special ? (lname == "script" ? 3 : 4) : 2;
                        return (output, state);
                    }
                    if (special) state = lname == "script" ? 1000 : 2000;
                }
                else if (tok[0] == '&') { output.Add(new Tok(s, e, "constant")); pos = e; }
                else if (tok[0] == '@')
                {
                    if (_razor) output.Add(new Tok(s, e, "keyword"));
                    pos = e;
                }
            }
            if (pos >= n) return (output, state);
        }
    }

    private static (int Pos, bool Closed, string? Name) ScanTag(string text, int pos, List<Tok> output, bool atStart)
    {
        int n = text.Length;
        string? name = null;
        bool first = atStart;
        while (pos < n)
        {
            while (pos < n && (text[pos] is ' ' or '\t' or '\r' or '\n')) pos++;
            if (pos >= n) break;
            var m = TagRe.Match(text, pos);
            if (!m.Success) { pos++; continue; }
            var open = m.Groups["open"];
            if (m.Groups["name"].Success || open.Success)
            {
                if (first)
                {
                    output.Add(new Tok(open.Index, open.Index + open.Length, "punct"));
                    var nm = m.Groups["name"];
                    output.Add(new Tok(nm.Index, nm.Index + nm.Length, "tag"));
                    name = nm.Value;
                }
                else output.Add(new Tok(m.Index, m.Index + m.Length, "punct"));
            }
            else if (m.Groups["close"].Success)
            {
                output.Add(new Tok(m.Index, m.Index + m.Length, "punct"));
                return (m.Index + m.Length, true, name);
            }
            else if (m.Groups["str"].Success) output.Add(new Tok(m.Index, m.Index + m.Length, "string"));
            else if (m.Groups["attr"].Success) output.Add(new Tok(m.Index, m.Index + m.Length, "attr"));
            first = false;
            pos = m.Index + m.Length;
        }
        return (n, false, name);
    }
}

public sealed class PlainLexer : ILexer
{
    public string Name => "Plain text";
    public (List<Tok> Tokens, int State) Tokenize(string text, int state = 0) => (new List<Tok>(), 0);
}
