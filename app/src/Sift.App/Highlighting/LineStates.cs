namespace Sift.App.Highlighting;

/// <summary>
/// Lexer state at the start of each line of a document, computed lazily and only as far down as
/// somebody has looked (a 50k-line file opens instantly; jumping deep costs one quick pass).
/// Lines are 0-based here.
/// </summary>
public sealed class LineStates
{
    private readonly ILexer _lexer;
    private readonly Func<int, string> _lineText;
    private readonly int _lineCount;
    private readonly List<int> _states = new() { 0 };
    private readonly object _gate = new();

    public LineStates(ILexer lexer, int lineCount, Func<int, string> lineText)
    {
        _lexer = lexer;
        _lineCount = lineCount;
        _lineText = lineText;
    }

    public ILexer Lexer => _lexer;

    /// <summary>Lexer state at the start of line <paramref name="line"/> (0-based).</summary>
    public int StateAt(int line)
    {
        lock (_gate)
        {
            line = Math.Clamp(line, 0, Math.Max(0, _lineCount - 1));
            while (_states.Count <= line)
            {
                int i = _states.Count - 1;
                _states.Add(_lexer.Tokenize(_lineText(i), _states[i]).State);
            }
            return _states[line];
        }
    }

    public List<Tok> TokenizeLine(int line)
    {
        int st = StateAt(line);
        return _lexer.Tokenize(_lineText(line), st).Tokens;
    }

    /// <summary>Tokenize a whole text at once (tests, small inputs). Returns tokens per line.</summary>
    public static List<List<Tok>> TokenizeAll(ILexer lexer, string text)
    {
        var lines = text.Split('\n');
        var result = new List<List<Tok>>(lines.Length);
        int st = 0;
        foreach (var l in lines)
        {
            var (toks, next) = lexer.Tokenize(l.TrimEnd('\r'), st);
            result.Add(toks);
            st = next;
        }
        return result;
    }
}
