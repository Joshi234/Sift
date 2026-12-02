namespace Sift.App.Highlighting;

/// <summary>Language definitions ported one-to-one from the Sift 1 (Python, see git history) highlighter.</summary>
public static class Languages
{
    private const string Ident = RegexLexer.Ident;
    private const string Q3 = "\"\"\"";

    // Shared patterns (regex source, .NET flavour)
    private const string DQ = @"""(?:[^""\\\n]|\\.)*""?";
    private const string SQ = @"'(?:[^'\\\n]|\\.)*'?";
    private const string NUM = @"\b(?:0[xX][\da-fA-F_]+|0[bB][01_]+|\d[\d_]*(?:\.\d[\d_]*)?(?:[eE][+-]?\d+)?)[a-zA-Z]{0,3}\b";
    private const string OPS = @"[+\-*/%=<>!&|^~?:]+";
    private const string WORD = @"[A-Za-z_][\w]*";
    private static readonly (string, string, string) BlockComment = (@"/\*", @".*?\*/", "comment");

    public static readonly RegexLexer CSharp = new("C#",
        multiline: new[]
        {
            BlockComment,
            (@"\$*" + Q3, ".*?" + Q3, "string"),                                  // raw string literal
            (@"(?:\$@|@\$|@)""", @"(?:[^""]|"""")*""", "string"),               // verbatim string
        },
        rules: new (string, string?)[]
        {
            (@"//.*", "comment"),
            (@"^\s*#\s*\w+.*", "preproc"),
            (@"\$""(?:[^""\\\n]|\\.)*""?", "string"),
            (DQ, "string"),
            (@"'(?:[^'\\\n]|\\.)'", "string"),
            (NUM, "number"),
            (@"@?" + WORD, Ident),
            (OPS, "operator"),
        },
        keywords: "abstract as base break case catch checked class const continue default delegate do " +
                  "else enum event explicit extern finally fixed for foreach goto if implicit in interface " +
                  "internal is lock namespace new operator out override params private protected public " +
                  "readonly ref return sealed sizeof stackalloc static struct switch this throw try typeof " +
                  "unchecked unsafe using virtual volatile while async await get set init record yield when " +
                  "where nameof partial add remove global required file scoped with and or not managed " +
                  "unmanaged notnull from select orderby group into join let on equals by ascending descending",
        storage: "bool byte sbyte char decimal double float int uint long ulong short ushort object string " +
                 "void var dynamic nint nuint",
        constants: "true false null value",
        identDefault: "variable");

    private const string TsKeywords =
        "break case catch class const continue debugger default delete do else export extends finally for " +
        "function if import in instanceof let new return super switch this throw try typeof var void while " +
        "with yield async await of static get set from as interface type enum implements namespace declare " +
        "abstract private public protected readonly keyof infer is satisfies override module accessor";

    public static readonly RegexLexer TypeScript = new("TypeScript",
        multiline: new[]
        {
            BlockComment,
            ("`", @"(?:[^`\\]|\\.)*`", "string"),
        },
        rules: new (string, string?)[]
        {
            (@"//.*", "comment"),
            (DQ, "string"),
            (SQ, "string"),
            (NUM, "number"),
            (@"@" + WORD, "function"),
            (@"[A-Za-z_$][\w$]*", Ident),
            (@"=>", "storage"),
            (OPS, "operator"),
        },
        keywords: TsKeywords,
        storage: "any unknown never string number boolean symbol bigint object",
        constants: "true false null undefined NaN Infinity",
        builtins: "console window document globalThis process require",
        identDefault: "variable");

    public static readonly RegexLexer Sql = new("SQL",
        multiline: new[] { BlockComment },
        rules: new (string, string?)[]
        {
            (@"--.*", "comment"),
            (@"[nN]?'(?:[^']|'')*'?", "string"),
            (@"""[^""\n]*""?", "variable"),
            (@"\[[^\]\n]*\]", null),
            (@"@@?\w+", "variable"),
            (NUM, "number"),
            (WORD, Ident),
            (@"[+\-*/%=<>!|]+", "operator"),
        },
        keywords:
            "select from where and or not insert into values update set delete create alter drop table view " +
            "index procedure proc function trigger database schema as on join inner left right full outer cross " +
            "apply group by order having union all distinct top limit offset fetch next rows only is null like " +
            "in between exists case when then else end begin commit rollback transaction tran declare exec " +
            "execute return if while primary key foreign references constraint default check unique identity " +
            "asc desc with nolock go use grant revoke over partition merge output inserted deleted returns " +
            "cursor open close deallocate print raiserror throw try catch truncate add column collate cascade " +
            "temporary temp replace returning conflict do nothing lateral recursive window filter within",
        storage: "int integer bigint smallint tinyint bit decimal numeric money float real date datetime " +
                 "datetime2 datetimeoffset time timestamp char varchar nchar nvarchar text ntext binary " +
                 "varbinary uniqueidentifier xml json jsonb boolean bool serial uuid blob clob double",
        constants: "true false null",
        builtins: "count sum avg min max coalesce isnull ifnull nullif cast convert getdate getutcdate now " +
                  "current_timestamp upper lower len length substring substr trim ltrim rtrim round floor ceiling " +
                  "abs datediff dateadd datepart year month day concat string_agg row_number rank dense_rank " +
                  "lag lead format replace charindex newid scope_identity object_id",
        ci: true, memberProps: false, pascalTypes: false, capsConstants: false);

    public static readonly RegexLexer Python = new("Python",
        multiline: new[]
        {
            (@"\b[rRbBuUfF]{0,2}" + Q3, ".*?" + Q3, "string"),
            (@"\b[rRbBuUfF]{0,2}'''", ".*?'''", "string"),
            (@"(?<![\w])" + Q3, ".*?" + Q3, "string"),
            (@"(?<![\w])'''", ".*?'''", "string"),
        },
        rules: new (string, string?)[]
        {
            (@"#.*", "comment"),
            (@"\b[rRbBuUfF]{1,2}" + DQ, "string"),
            (@"\b[rRbBuUfF]{1,2}" + SQ, "string"),
            (DQ, "string"),
            (SQ, "string"),
            (@"^\s*@[\w.]+", "function"),
            (NUM, "number"),
            (WORD, Ident),
            (@"[+\-*/%=<>!&|^~@]+", "operator"),
        },
        keywords: "and as assert async await break class continue def del elif else except finally for from " +
                  "global if import in is lambda nonlocal not or pass raise return try while with yield match case",
        constants: "True False None self cls",
        builtins: "print len range open isinstance str int float list dict set tuple bool super type object " +
                  "enumerate zip map filter sorted reversed min max sum any all abs repr hasattr getattr setattr " +
                  "iter next id hash input round format vars dir callable classmethod staticmethod property");

    public static readonly RegexLexer CLike = new("C-like",
        multiline: new[]
        {
            BlockComment,
            (@"r#*""", @".*?""#*", "string"),
        },
        rules: new (string, string?)[]
        {
            (@"//.*", "comment"),
            (@"^\s*#\s*\w+.*", "preproc"),
            (DQ, "string"),
            (@"'(?:[^'\\\n]|\\.)'", "string"),
            (@"`[^`\n]*`?", "string"),
            (NUM, "number"),
            (@"@" + WORD, "type"),
            (@"[A-Za-z_$][\w$]*", Ident),
            (OPS, "operator"),
        },
        keywords:
            "abstract break case catch class const continue default do else enum extends final finally for " +
            "goto if implements import instanceof interface native new package private protected public return " +
            "static super switch synchronized this throw throws transient try volatile while namespace using " +
            "template typename struct union typedef sizeof inline extern virtual override friend operator " +
            "constexpr noexcept delete auto register explicit mutable func go defer chan select range map type " +
            "var fn let mut impl trait pub mod use crate match loop where as dyn move ref unsafe async await " +
            "fun val object companion data sealed when is in out internal lateinit suspend init deinit guard " +
            "extension protocol self Self def end module require include echo foreach elseif",
        storage: "void int long short char float double bool boolean byte string String unsigned signed " +
                 "i8 i16 i32 i64 u8 u16 u32 u64 usize isize f32 f64 str size_t uint8_t int32_t uint32_t int64_t",
        constants: "true false null nullptr nil None NULL");

    public static readonly RegexLexer Json = new("JSON",
        multiline: new[] { BlockComment },
        rules: new (string, string?)[]
        {
            (@"//.*", "comment"),
            (@"""(?:[^""\\\n]|\\.)*""(?=\s*:)", "key"),
            (DQ, "string"),
            (@"-?" + NUM, "number"),
            (@"\b(?:true|false|null)\b", "constant"),
        });

    public static readonly RegexLexer Css = new("CSS",
        multiline: new[] { BlockComment },
        rules: new (string, string?)[]
        {
            (@"//.*", "comment"),
            (DQ, "string"),
            (SQ, "string"),
            (@"#[0-9a-fA-F]{3,8}\b(?![\w-])", "number"),
            (@"@[\w-]+", "keyword"),
            (@"\$[\w-]+|--[\w-]+", "variable"),
            (@"\.[A-Za-z_-][\w-]*", "selclass"),
            (@"#[A-Za-z_-][\w-]*", "selid"),
            (@"-?\d*\.?\d+(?:px|em|rem|%|vh|vw|vmin|vmax|s|ms|deg|fr|pt|ch|ex)?\b", "number"),
            (@"!important", "keyword"),
            (@"[\w-]+(?=\s*\()", "function"),
            (@"[a-z][\w-]*(?=\s*:[^:])", null),
            (@"\b(?:a|abbr|article|aside|body|button|canvas|code|div|em|footer|form|h[1-6]|header|html|i|img|" +
             @"input|label|li|main|nav|ol|p|pre|section|select|span|strong|svg|table|tbody|td|textarea|th|" +
             @"thead|tr|ul|video)\b(?=[^;{}]*[{,])", "tag"),
        });

    public static readonly RegexLexer Yaml = new("YAML",
        rules: new (string, string?)[]
        {
            (@"(?:^|\s)#.*", "comment"),
            (@"^\s*(?:-\s+)?[^\s:#'""][^:#]*?(?=\s*:(?:\s|$))", "key"),
            (@"^\s*-(?=\s)", "listmark"),
            (DQ, "string"),
            (SQ, "string"),
            (@"[&*][\w-]+", "constant"),
            (@"-?" + NUM, "number"),
            (@"\b(?:true|false|null|yes|no|on|off|~)\b", "constant"),
            (@"^---|^\.\.\.", "comment"),
        });

    public static readonly RegexLexer Ini = new("INI",
        rules: new (string, string?)[]
        {
            (@"^\s*[;#].*", "comment"),
            (@"^\s*\[[^\]\n]*\]", "type"),
            (@"^\s*[\w.\-""' ]+?(?=\s*[=:])", "key"),
            (DQ, "string"),
            (SQ, "string"),
            (@"-?" + NUM, "number"),
            (@"\b(?:true|false|null)\b", "constant"),
        });

    public static readonly RegexLexer Shell = new("Shell",
        rules: new (string, string?)[]
        {
            (@"(?:^|\s)#.*", "comment"),
            (@"^\s*(?:@?rem\b|::).*", "comment"),
            (DQ, "string"),
            (SQ, "string"),
            (@"\$\{[^}\n]*\}|\$[\w:]+|%~?\w+%|%%\w", "variable"),
            (NUM, "number"),
            (@"[A-Za-z_][\w-]*", Ident),
            (@"[|&;<>]+", "operator"),
        },
        keywords: "if then else elif fi for in do done while until case esac function return local export " +
                  "set echo exit foreach param begin process end try catch finally throw switch call goto " +
                  "setlocal endlocal not exist errorlevel defined",
        constants: "true false null",
        ci: true, memberProps: false, pascalTypes: false, capsConstants: false);

    public static readonly RegexLexer MarkdownSource = new("Markdown",
        multiline: new[]
        {
            (@"^[ \t]*```.*", @"[ \t]*```+[ \t]*$", "code"),
            (@"^[ \t]*~~~.*", @"[ \t]*~~~+[ \t]*$", "code"),
            (@"<!--", @".*?-->", "comment"),
        },
        rules: new (string, string?)[]
        {
            (@"^#{1,6}\s.*", "heading"),
            (@"^\s*>.*", "quote"),
            (@"^\s*(?:[-*+]|\d+[.)])(?=\s)", "listmark"),
            (@"`[^`\n]+`", "code"),
            (@"\*\*[^*\n]+\*\*|__[^_\n]+__", "bold"),
            (@"(?<![*\w])\*[^*\s][^*\n]*\*(?!\*)|(?<![_\w])_[^_\s][^_\n]*_(?!\w)", "italic"),
            (@"!?\[[^\]\n]*\]\([^)\n]*\)|<https?://[^>\s]+>", "link"),
            (@"^\s*(?:-{3,}|\*{3,}|_{3,})\s*$", "comment"),
        });

    public static readonly HtmlLexer Html = new();
    public static readonly HtmlLexer Razor = new(razor: true);
    public static readonly PlainLexer Plain = new();

    private static readonly Dictionary<string, ILexer> ByExt = BuildExtensions();
    private static readonly Dictionary<string, ILexer> ByName = new(StringComparer.Ordinal)
    {
        ["dockerfile"] = Shell, ["makefile"] = Shell, ["cmakelists.txt"] = Shell,
    };

    private static Dictionary<string, ILexer> BuildExtensions()
    {
        var d = new Dictionary<string, ILexer>(StringComparer.Ordinal);
        void Add(ILexer l, string exts)
        {
            foreach (var e in exts.Split(' ', StringSplitOptions.RemoveEmptyEntries)) d[e] = l;
        }
        Add(CSharp, "cs csx");
        Add(TypeScript, "ts tsx mts cts js jsx mjs cjs vue svelte astro");
        Add(Html, "html htm xhtml xml xaml axaml csproj vbproj fsproj vcxproj props targets config resx " +
                  "nuspec manifest plist xsd xsl xslt svg settings ejs hbs handlebars");
        Add(Razor, "razor cshtml vbhtml");
        Add(Sql, "sql");
        Add(Python, "py pyi pyw");
        Add(Json, "json jsonc json5 avsc");
        Add(Css, "css scss sass less styl");
        Add(Yaml, "yaml yml");
        Add(Ini, "ini cfg conf toml properties editorconfig env");
        Add(Shell, "sh bash zsh fish ksh ps1 psm1 psd1 bat cmd");
        Add(MarkdownSource, "md markdown mdx");
        Add(CLike, "c h cpp cc cxx hpp hh hxx inl ipp java kt kts groovy gradle scala go rs swift m mm dart " +
                   "php hlsl glsl vert frag shader compute cginc wgsl metal cu cuh d zig nim v proto");
        return d;
    }

    public static ILexer ForPath(string path)
    {
        string name = Path.GetFileName(path.Replace('\\', '/')).ToLowerInvariant();
        if (ByName.TryGetValue(name, out var byName)) return byName;
        int dot = name.LastIndexOf('.');
        return dot >= 0 && ByExt.TryGetValue(name[(dot + 1)..], out var l) ? l : Plain;
    }

    private static readonly Dictionary<string, ILexer> Aliases = new(StringComparer.Ordinal)
    {
        ["cs"] = CSharp, ["csharp"] = CSharp, ["c#"] = CSharp,
        ["ts"] = TypeScript, ["typescript"] = TypeScript, ["js"] = TypeScript, ["javascript"] = TypeScript,
        ["jsx"] = TypeScript, ["tsx"] = TypeScript, ["json"] = Json, ["jsonc"] = Json,
        ["html"] = Html, ["xml"] = Html, ["xaml"] = Html, ["svg"] = Html, ["razor"] = Razor, ["cshtml"] = Razor,
        ["sql"] = Sql, ["tsql"] = Sql, ["mysql"] = Sql, ["postgres"] = Sql, ["postgresql"] = Sql, ["sqlite"] = Sql,
        ["py"] = Python, ["python"] = Python, ["css"] = Css, ["scss"] = Css, ["less"] = Css,
        ["yaml"] = Yaml, ["yml"] = Yaml, ["ini"] = Ini, ["toml"] = Ini,
        ["sh"] = Shell, ["bash"] = Shell, ["shell"] = Shell, ["powershell"] = Shell, ["ps1"] = Shell,
        ["bat"] = Shell, ["cmd"] = Shell,
        ["md"] = MarkdownSource, ["markdown"] = MarkdownSource,
        ["c"] = CLike, ["cpp"] = CLike, ["c++"] = CLike, ["java"] = CLike, ["go"] = CLike, ["rust"] = CLike,
        ["rs"] = CLike, ["kotlin"] = CLike, ["swift"] = CLike, ["php"] = CLike, ["dart"] = CLike,
        ["hlsl"] = CLike, ["glsl"] = CLike,
    };

    public static ILexer ForLanguage(string? lang) =>
        Aliases.TryGetValue((lang ?? "").Trim().ToLowerInvariant(), out var l) ? l : Plain;
}
