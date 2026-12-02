using System.Collections.Specialized;
using System.Text.Json.Nodes;
using Sift.App.Models;
using Sift.App.Protocol;
using Sift.App.Services;
using Xunit;

namespace Sift.App.Tests;

public class ResultsModelTests
{
    private static FileHits File(string path, int matches, params int[] lines) => new()
    {
        Path = path, Matches = matches,
        Hits = lines.Select(l => new Hit { Line = l, Col = 1, Text = "t" + l, Spans = new[] { new[] { 0, 1 } } }).ToList(),
    };

    private static ResultsModel Model(params FileHits[] files)
    {
        var m = new ResultsModel();
        m.Reset(@"C:\root");
        m.AddFiles(files);
        return m;
    }

    [Fact]
    public void Rows_are_files_followed_by_their_lines()
    {
        var m = Model(File(@"C:\root\a.cs", 2, 1, 2), File(@"C:\root\sub\b.cs", 1, 9));
        Assert.Equal(5, m.Rows.Count);
        Assert.True(m.Rows[0].IsFile);
        Assert.Equal("a.cs", m.Rows[0].File.Name);
        Assert.Equal(1, m.Rows[1].Hit!.Line);
        Assert.Equal("sub", m.Rows[3].File.Folder);
        Assert.Equal("sub/b.cs", m.Rows[3].File.RelativeName);
    }

    [Theory]
    [InlineData(@"C:\root\a\b.cs", @"C:\root", "a/b.cs")]
    [InlineData(@"C:\ROOT\a.cs", @"c:\root\", "a.cs")]
    [InlineData(@"D:\other\a.cs", @"C:\root", "D:/other/a.cs")]
    [InlineData("/r/x/y.cs", "/r", "x/y.cs")]
    public void RelativePath_cases(string path, string root, string expected) =>
        Assert.Equal(expected, ResultFile.RelativePath(path, root));

    [Fact]
    public void Appending_raises_a_single_add_event_for_the_whole_batch()
    {
        var m = new ResultsModel();
        m.Reset("r");
        var events = new List<NotifyCollectionChangedEventArgs>();
        m.Rows.CollectionChanged += (_, e) => events.Add(e);
        m.AddFiles(Enumerable.Range(0, 100).Select(i => File($"r\\f{i}.cs", 1, 1)));
        var e = Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Add, e.Action);
        Assert.Equal(200, e.NewItems!.Count);
        Assert.Equal(0, e.NewStartingIndex);
    }

    [Fact]
    public void Second_batch_is_appended_after_the_first()
    {
        var m = Model(File(@"C:\root\a.cs", 1, 1));
        NotifyCollectionChangedEventArgs? last = null;
        m.Rows.CollectionChanged += (_, e) => last = e;
        m.AddFiles(new[] { File(@"C:\root\b.cs", 1, 1) });
        Assert.Equal(2, last!.NewStartingIndex);
        Assert.Equal(4, m.Rows.Count);
    }

    [Fact]
    public void New_files_start_collapsed_once_five_thousand_lines_are_listed()
    {
        var m = new ResultsModel();
        m.Reset("r");
        m.AddFiles(new[] { File("r\\a.cs", 4000, Enumerable.Range(1, 4000).ToArray()) });
        Assert.True(m.Files[0].Expanded);
        m.AddFiles(new[] { File("r\\b.cs", 2000, Enumerable.Range(1, 2000).ToArray()) });
        Assert.False(m.Files[1].Expanded);
        Assert.Equal(4000 + 2, m.Rows.Count);
    }

    [Fact]
    public void Totals_count_matches_and_listed_lines_separately()
    {
        var m = Model(File(@"C:\root\a.cs", 500, 1, 2), File(@"C:\root\b.cs", 3, 1));
        Assert.Equal(503, m.TotalMatches);
        Assert.Equal(3, m.ListedLines);
    }

    [Fact]
    public void Reset_clears_everything()
    {
        var m = Model(File(@"C:\root\a.cs", 1, 1));
        m.Reset(@"C:\other");
        Assert.Empty(m.Rows);
        Assert.Empty(m.Files);
        Assert.Equal(0, m.TotalMatches);
        Assert.Equal(@"C:\other", m.Root);
    }

    [Fact]
    public void SortByPath_orders_by_folder_then_name_ignoring_case()
    {
        var m = Model(File(@"C:\root\z.cs", 1, 1), File(@"C:\root\Sub\b.cs", 1, 1), File(@"C:\root\a.cs", 1, 1), File(@"C:\root\sub\A.cs", 1, 1));
        m.SortByPath();
        Assert.Equal(new[] { "a.cs", "z.cs", "A.cs", "b.cs" }, m.Files.Select(f => f.Name));
    }

    [Fact]
    public void Collapse_and_expand_rebuild_the_rows()
    {
        var m = Model(File(@"C:\root\a.cs", 2, 1, 2), File(@"C:\root\b.cs", 1, 1));
        m.SetExpanded(m.Files[0], false);
        Assert.Equal(3, m.Rows.Count);
        m.ToggleExpanded(m.Files[0]);
        Assert.Equal(5, m.Rows.Count);
        m.SetAllExpanded(false);
        Assert.Equal(2, m.Rows.Count);
        m.SetAllExpanded(true);
        Assert.Equal(5, m.Rows.Count);
    }

    [Fact]
    public void FirstRow_is_the_first_line_or_the_header_when_collapsed()
    {
        var m = Model(File(@"C:\root\a.cs", 2, 4, 5));
        Assert.Equal(4, m.FirstRow()!.Hit!.Line);
        m.SetAllExpanded(false);
        Assert.True(m.FirstRow()!.IsFile);
        Assert.Null(new ResultsModel().FirstRow());
    }

    [Fact]
    public void Step_without_selection_starts_at_either_end()
    {
        var m = Model(File(@"C:\root\a.cs", 2, 1, 2), File(@"C:\root\b.cs", 2, 3, 4));
        Assert.Equal(1, m.Step(null, 1)!.Hit!.Line);
        Assert.Equal(4, m.Step(null, -1)!.Hit!.Line);
    }

    [Fact]
    public void Step_skips_files_without_lines()
    {
        var m = Model(File(@"C:\root\a.cs", 1, 1), File(@"C:\root\empty.cs", 5), File(@"C:\root\c.cs", 1, 3));
        var next = m.Step(m.Files[0].HitRows[0], 1);
        Assert.Equal("c.cs", next!.File.Name);
        Assert.Equal("a.cs", m.Step(next, -1)!.File.Name);
    }

    [Fact]
    public void Step_returns_null_at_the_ends()
    {
        var m = Model(File(@"C:\root\a.cs", 1, 1));
        Assert.Null(m.Step(m.Files[0].HitRows[0], 1));
        Assert.Null(m.Step(m.Files[0].HitRows[0], -1));
        Assert.Null(new ResultsModel().Step(null, 1));
    }

    [Fact]
    public void Row_text_and_effective_hit()
    {
        var m = Model(File(@"C:\root\a.cs", 1, 7));
        Assert.Equal("7: t7", m.Files[0].HitRows[0].ToString());
        Assert.Equal(@"C:\root\a.cs", m.Files[0].HeaderRow.ToString());
        Assert.Equal(7, m.Files[0].HeaderRow.EffectiveHit!.Line);
    }

    [Fact]
    public void IndexOf_finds_rows_after_a_rebuild()
    {
        var m = Model(File(@"C:\root\b.cs", 1, 1), File(@"C:\root\a.cs", 1, 1));
        var row = m.Files[1].HitRows[0];
        Assert.Equal(3, m.IndexOf(row));
        m.SortByPath();
        Assert.Equal(1, m.IndexOf(row));
        Assert.Equal(-1, m.IndexOf(null));
    }
}

public class SettingsTests
{
    private static string Temp() => Path.Combine(Path.GetTempPath(), "sift-settings-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Defaults_match_the_design()
    {
        var s = new AppSettings();
        Assert.Equal("", s.Folder);
        Assert.Equal("", s.Include);
        Assert.Contains("node_modules", s.Skip);
        Assert.Contains("Library", s.Skip);
        Assert.True(s.MarkdownRendered);
        var c = s.Cache;
        Assert.True(c.Enabled && c.Preload && c.Persist);
        Assert.Equal((2048, 1024, 3, 0), (c.MemoryMb, c.DiskMb, c.Level, c.Workers));
        Assert.Null(c.CacheDir);
    }

    [Fact]
    public void Default_skip_list_is_the_python_one()
    {
        var expected = ".git .hg .svn .vs .vscode .idea node_modules bin obj packages __pycache__ .mypy_cache .pytest_cache .tox .venv venv env dist build out target .gradle .next .nuxt .cache coverage Library Temp Logs";
        Assert.Equal(AppSettings.DefaultSkip, expected);
    }

    [Fact]
    public void Missing_file_gives_defaults()
    {
        var store = new SettingsStore(Path.Combine(Temp(), "settings.json"));
        Assert.Equal(new AppSettings(), store.Load());
    }

    [Fact]
    public void Round_trip_keeps_every_value()
    {
        var dir = Temp();
        var store = new SettingsStore(Path.Combine(dir, "sub", "settings.json"));
        var s = new AppSettings
        {
            Folder = @"D:\code\my game", Include = "cs, json", Skip = "bin obj", MatchCase = true, WholeWord = true, Regex = true,
            MarkdownRendered = false, Editor = "VS Code", WindowWidth = 1000, WindowHeight = 700, WindowX = 10, WindowY = 20,
            Maximized = true, SplitRatio = 0.55, EnginePath = @"C:\tools\sift-engine.exe",
            Cache = new CacheSettings { Enabled = false, Preload = false, Persist = false, MemoryMb = 512, DiskMb = 64, Level = 7, Workers = 2, CacheDir = @"D:\cache" },
        };
        Assert.True(store.Save(s));
        Assert.Equal(s, store.Load());
        Directory.Delete(dir, true);
    }

    [Fact]
    public void Corrupt_file_gives_defaults()
    {
        var dir = Temp();
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        File.WriteAllText(path, "{ this is not json");
        Assert.Equal(new AppSettings(), new SettingsStore(path).Load());
        File.WriteAllText(path, "[1,2,3]");
        Assert.Equal(new AppSettings(), new SettingsStore(path).Load());
        File.WriteAllBytes(path, new byte[] { 0, 1, 2, 255, 254 });
        Assert.Equal(new AppSettings(), new SettingsStore(path).Load());
        Directory.Delete(dir, true);
    }

    [Fact]
    public void Messy_values_are_coerced_and_clamped()
    {
        var dir = Temp();
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        File.WriteAllText(path, """
            {"case":"true","word":"garbage","regex":1,"folder":42,
             "cache":{"enabled":"false","preload":"garbage","memory_mb":1,"disk_mb":1000000000000,"level":99,"workers":-5,"cache_dir":"   "},
             "split_ratio":7,"window":{"width":"900","height":5}}
            """);
        var s = new SettingsStore(path).Load();
        Assert.True(s.MatchCase);
        Assert.False(s.WholeWord);
        Assert.True(s.Regex);
        Assert.Equal("", s.Folder);                      // wrong type -> default
        Assert.False(s.Cache.Enabled);
        Assert.True(s.Cache.Preload);                    // unparsable -> default
        Assert.Equal(CacheSettings.MemoryMbMin, s.Cache.MemoryMb);
        Assert.Equal(CacheSettings.DiskMbMax, s.Cache.DiskMb);
        Assert.Equal(CacheSettings.LevelMax, s.Cache.Level);
        Assert.Equal(0, s.Cache.Workers);
        Assert.Null(s.Cache.CacheDir);
        Assert.Equal(0.9, s.SplitRatio);
        Assert.Equal(900, s.WindowWidth);
        Assert.Equal(200, s.WindowHeight);
        Directory.Delete(dir, true);
    }

    [Fact]
    public void Unparsable_numbers_fall_back_to_defaults()
    {
        var dir = Temp();
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        File.WriteAllText(path, "{\"cache\":{\"memory_mb\":\"abc\",\"level\":\"0\",\"disk_mb\":null}}");
        var c = new SettingsStore(path).Load().Cache;
        Assert.Equal(2048, c.MemoryMb);
        Assert.Equal(CacheSettings.LevelMin, c.Level);
        Assert.Equal(1024, c.DiskMb);
        Directory.Delete(dir, true);
    }

    [Fact]
    public void Json_with_comments_and_trailing_commas_loads()
    {
        var dir = Temp();
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        File.WriteAllText(path, "{ // hi\n \"include\": \"cs\", }");
        Assert.Equal("cs", new SettingsStore(path).Load().Include);
        Directory.Delete(dir, true);
    }

    [Fact]
    public void Missing_skip_uses_the_default_but_an_empty_skip_is_kept()
    {
        var dir = Temp();
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "settings.json");
        File.WriteAllText(path, "{}");
        Assert.Equal(AppSettings.DefaultSkip, new SettingsStore(path).Load().Skip);
        File.WriteAllText(path, "{\"skip\":\"\"}");
        Assert.Equal("", new SettingsStore(path).Load().Skip);
        Directory.Delete(dir, true);
    }

    [Fact]
    public void Save_overwrites_atomically_without_leaving_temp_files()
    {
        var dir = Temp();
        var store = new SettingsStore(Path.Combine(dir, "settings.json"));
        store.Save(new AppSettings { Include = "a" });
        store.Save(new AppSettings { Include = "b" });
        Assert.Equal("b", store.Load().Include);
        Assert.Equal(new[] { "settings.json" }, Directory.GetFiles(dir).Select(Path.GetFileName));
        Directory.Delete(dir, true);
    }

    [Fact]
    public void Save_to_an_unwritable_location_returns_false()
    {
        var dir = Temp();
        Directory.CreateDirectory(dir);
        var blocker = Path.Combine(dir, "file");
        File.WriteAllText(blocker, "x");
        Assert.False(new SettingsStore(Path.Combine(blocker, "settings.json")).Save(new AppSettings()));
        Directory.Delete(dir, true);
    }

    [Fact]
    public void Saved_json_uses_documented_keys()
    {
        var obj = SettingsStore.ToJson(new AppSettings());
        Assert.NotNull(obj["include"]);
        Assert.NotNull(obj["skip"]);
        Assert.NotNull(obj["md_rendered"]);
        Assert.NotNull(obj["cache"]!["memory_mb"]);
        Assert.NotNull(obj["cache"]!["persist"]);
    }

    [Fact]
    public void Default_path_on_windows_is_appdata_Sift()
    {
        var env = new Dictionary<string, string> { ["APPDATA"] = @"C:\Users\x\AppData\Roaming" };
        var p = SettingsStore.DefaultPath(k => env.GetValueOrDefault(k), "windows");
        Assert.Equal(Path.Combine(@"C:\Users\x\AppData\Roaming", "Sift", "settings.json"), p);
    }

    [Fact]
    public void Default_path_on_linux_honours_xdg_config_home()
    {
        var env = new Dictionary<string, string> { ["XDG_CONFIG_HOME"] = "/xdg", ["HOME"] = "/home/x" };
        Assert.Equal(Path.Combine("/xdg", "sift", "settings.json"), SettingsStore.DefaultPath(k => env.GetValueOrDefault(k), "linux"));
        env.Remove("XDG_CONFIG_HOME");
        Assert.Equal(Path.Combine("/home/x", ".config", "sift", "settings.json"), SettingsStore.DefaultPath(k => env.GetValueOrDefault(k), "linux"));
    }

    [Fact]
    public void Default_path_on_macos_uses_application_support()
    {
        var env = new Dictionary<string, string> { ["HOME"] = "/Users/x" };
        Assert.Equal(Path.Combine("/Users/x", "Library", "Application Support", "Sift", "settings.json"),
            SettingsStore.DefaultPath(k => env.GetValueOrDefault(k), "macos"));
    }

    [Fact]
    public void Cache_normalize_clamps_every_range()
    {
        var c = SettingsStore.Normalize(new CacheSettings { MemoryMb = 99999999, DiskMb = 0, Level = -3, Workers = 10_000_000, CacheDir = "  ", MaxPreloadFiles = 5 });
        Assert.Equal(CacheSettings.MemoryMbMax, c.MemoryMb);
        Assert.Equal(CacheSettings.DiskMbMin, c.DiskMb);
        Assert.Equal(CacheSettings.LevelMin, c.Level);
        Assert.Equal(CacheSettings.MaxWorkers, c.Workers);
        Assert.Null(c.CacheDir);
        Assert.Equal(CacheSettings.PreloadFilesMin, c.MaxPreloadFiles);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("YES", true)]
    [InlineData("on", true)]
    [InlineData("0", false)]
    [InlineData("off", false)]
    public void AsBool_accepts_common_spellings(string raw, bool expected) =>
        Assert.Equal(expected, SettingsStore.AsBool(JsonValue.Create(raw), !expected));
}

public class EditorTests
{
    [Fact]
    public void Nothing_installed_leaves_only_the_system_default()
    {
        var list = EditorCatalog.Detect(new Support.FakePlatform());
        var only = Assert.Single(list);
        Assert.True(only.IsSystemDefault);
        Assert.Equal("System default", only.Label);
        Assert.Equal("Open", only.OpenButtonText);
    }

    [Fact]
    public void Installed_editors_are_found_in_the_documented_order_and_system_default_is_last()
    {
        var p = new Support.FakePlatform();
        p.Environment["LOCALAPPDATA"] = @"C:\Users\x\AppData\Local";
        p.Environment["ProgramFiles"] = @"C:\Program Files";
        p.Environment["ProgramFiles(x86)"] = @"C:\Program Files (x86)";
        p.Files.Add(@"C:\Users\x\AppData\Local\Programs\Microsoft VS Code\Code.exe");
        p.Files.Add(@"C:\Users\x\AppData\Local\Programs\cursor\Cursor.exe");
        p.Files.Add(@"C:\Program Files\VSCodium\VSCodium.exe");
        p.Files.Add(@"C:\Program Files (x86)\Notepad++\notepad++.exe");
        p.Files.Add(@"C:\Program Files\Sublime Text\sublime_text.exe");
        p.OnPath["rider"] = @"C:\jb\rider.cmd";
        p.OnPath["idea"] = @"C:\jb\idea.cmd";
        p.OnPath["clion64.exe"] = @"C:\jb\clion64.exe";
        var labels = EditorCatalog.Detect(p).Select(e => e.Label).ToList();
        Assert.Equal(new[] { "VS Code", "Cursor", "VSCodium", "Notepad++", "Sublime Text", "Rider", "IntelliJ IDEA", "CLion", "System default" }, labels);
    }

    [Fact]
    public void Editors_on_path_are_found_via_which()
    {
        var p = new Support.FakePlatform();
        p.OnPath["code"] = @"C:\bin\code.cmd";
        p.OnPath["subl"] = @"C:\bin\subl.exe";
        var list = EditorCatalog.Detect(p);
        Assert.Equal(@"C:\bin\code.cmd", list[0].Exe);
        Assert.Equal("Sublime Text", list[1].Label);
    }

    [Fact]
    public void Windows_only_editors_are_not_offered_elsewhere()
    {
        var p = new Support.FakePlatform { IsWindows = false };
        p.Environment["ProgramFiles"] = "/pf";
        p.Files.Add(Path.Combine("/pf", "Notepad++", "notepad++.exe"));
        Assert.DoesNotContain(EditorCatalog.Detect(p), e => e.Label == "Notepad++");
    }

    [Fact]
    public void Mac_vscode_cli_inside_the_app_bundle_is_found()
    {
        var p = new Support.FakePlatform { IsWindows = false, IsMac = true };
        p.Files.Add("/Applications/Visual Studio Code.app/Contents/Resources/app/bin/code");
        Assert.Equal("VS Code", EditorCatalog.Detect(p)[0].Label);
    }

    [Theory]
    [InlineData(EditorKind.VsCodeLike, new[] { "-g", @"C:\p\a.cs:12:7" })]
    [InlineData(EditorKind.NotepadPlusPlus, new[] { "-n12", "-c7", @"C:\p\a.cs" })]
    [InlineData(EditorKind.Sublime, new[] { @"C:\p\a.cs:12:7" })]
    [InlineData(EditorKind.JetBrains, new[] { "--line", "12", "--column", "6", @"C:\p\a.cs" })]
    public void Command_line_per_editor(EditorKind kind, string[] args)
    {
        var cmd = EditorCatalog.BuildCommand(new EditorInfo("E", kind, @"C:\e.exe"), @"C:\p\a.cs", 12, 7);
        Assert.Equal(@"C:\e.exe", cmd!.FileName);
        Assert.Equal(args, cmd.Args);
    }

    [Fact]
    public void System_default_has_no_command_line() =>
        Assert.Null(EditorCatalog.BuildCommand(new EditorInfo("System default", EditorKind.SystemDefault, null), "a", 1, 1));

    [Fact]
    public void Line_and_column_are_at_least_one()
    {
        var cmd = EditorCatalog.BuildCommand(new EditorInfo("VS Code", EditorKind.VsCodeLike, "c"), "f", 0, -4);
        Assert.Equal("f:1:1", cmd!.Args[1]);
        var j = EditorCatalog.BuildCommand(new EditorInfo("Rider", EditorKind.JetBrains, "r"), "f", 0, 0);
        Assert.Equal("0", j!.Args[3]);
    }

    [Fact]
    public void Paths_with_spaces_stay_one_argument()
    {
        var cmd = EditorCatalog.BuildCommand(new EditorInfo("N", EditorKind.NotepadPlusPlus, "n"), @"C:\my dir\a b.cs", 3, 2);
        Assert.Equal(@"C:\my dir\a b.cs", cmd!.Args[2]);
        Assert.Equal(3, cmd.Args.Count);
    }

    [Fact]
    public void Open_button_text_names_the_editor() =>
        Assert.Equal("Open in Cursor", new EditorInfo("Cursor", EditorKind.VsCodeLike, "c").OpenButtonText);
}

public class FormattingTests
{
    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1023, "1,023 B")]
    [InlineData(1024, "1 KB")]
    [InlineData(1536, "2 KB")]
    [InlineData(1048576, "1.0 MB")]
    [InlineData(31457280, "30.0 MB")]
    [InlineData(2147483648, "2.0 GB")]
    [InlineData(5.5e12, "5,122.3 GB")]
    public void Size_matches_the_python_formatter(double bytes, string expected) =>
        Assert.Equal(expected, Formatting.Size(bytes));

    [Theory]
    [InlineData(0.84, "0.8 ms")]
    [InlineData(8.4, "8.4 ms")]
    [InlineData(84, "84 ms")]
    [InlineData(999, "999 ms")]
    [InlineData(1000, "1.00 s")]
    [InlineData(12345, "12.35 s")]
    public void Elapsed_formats(double ms, string expected) => Assert.Equal(expected, Formatting.Elapsed(ms));

    [Theory]
    [InlineData(0, 0, "0 matches in 0 files")]
    [InlineData(1, 1, "1 match in 1 file")]
    [InlineData(2, 1, "2 matches in 1 file")]
    [InlineData(1234567, 2000, "1,234,567 matches in 2,000 files")]
    public void MatchSummary_formats(long m, long f, string expected) => Assert.Equal(expected, Formatting.MatchSummary(m, f));
}

public class FolderRulesTests
{
    [Theory]
    [InlineData(@"C:\", true)]
    [InlineData(@"D:\", true)]
    [InlineData(@"\\server\share", true)]
    [InlineData(@"\\server\share\", true)]
    [InlineData(@"\\server\share\dir", false)]
    [InlineData(@"C:\Users\x", true)]
    [InlineData(@"C:\Users\x\code", false)]
    [InlineData("", true)]
    public void IsBroad_cases(string path, bool broad)
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(broad, FolderRules.IsBroad(path, home: @"C:\Users\x"));
    }

    [Fact]
    public void FromArgs_returns_a_folder_or_the_folder_of_a_file()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sift-args-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "a.txt");
        File.WriteAllText(file, "x");
        Assert.Equal(dir, FolderRules.FromArgs(new[] { dir }));
        Assert.Equal(dir, FolderRules.FromArgs(new[] { "\"" + dir + "\"" }));
        Assert.Equal(dir, FolderRules.FromArgs(new[] { file }));
        Assert.Null(FolderRules.FromArgs(new[] { Path.Combine(dir, "nope") }));
        Assert.Null(FolderRules.FromArgs(Array.Empty<string>()));
        Directory.Delete(dir, true);
    }

    [WindowsFact]
    public void FromArgs_joins_unquoted_paths_with_spaces()
    {
        var existing = new HashSet<string> { @"C:\my code\game" };
        var r = FolderRules.FromArgs(new[] { @"C:\my", @"code\game" }, existing.Contains, _ => false);
        Assert.Equal(@"C:\my code\game", r);
    }

    [WindowsFact]
    public void FromArgs_repairs_a_drive_root_mangled_by_the_command_line()
    {
        var r = FolderRules.FromArgs(new[] { "C:\"" }, p => p == @"C:\", _ => false);
        Assert.Equal(@"C:\", r);
        var r2 = FolderRules.FromArgs(new[] { "D:" }, p => p == @"D:\", _ => false);
        Assert.Equal(@"D:\", r2);
    }
}

public class HighlightMapperTests
{
    private static Func<int, string?> Lines(params string[] lines) => n => n >= 1 && n <= lines.Length ? lines[n - 1] : null;

    private static Hit H(int line, int col, string text, params int[][] spans) => new() { Line = line, Col = col, Text = text, Spans = spans };

    [Fact]
    public void Untrimmed_line_maps_spans_directly()
    {
        var r = HighlightMapper.Map(new[] { H(1, 7, "class Player : MonoBehaviour", new[] { 6, 12 }) }, Lines("class Player : MonoBehaviour"));
        Assert.Equal(new[] { new LineSpan(1, 6, 6) }, r);
    }

    [Fact]
    public void Several_spans_in_one_line()
    {
        var r = HighlightMapper.Map(new[] { H(1, 1, "aXbXc", new[] { 1, 2 }, new[] { 3, 4 }) }, Lines("aXbXc"));
        Assert.Equal(new[] { new LineSpan(1, 1, 1), new LineSpan(1, 3, 1) }, r);
    }

    [Fact]
    public void Trimmed_line_is_anchored_by_the_first_match_column()
    {
        string full = new string('a', 600) + "NEEDLE" + new string('b', 600);
        string trimmed = full.Substring(500, 120);          // "…" window around the match
        int s = trimmed.IndexOf("NEEDLE", StringComparison.Ordinal);
        var r = HighlightMapper.Map(new[] { H(1, 601, trimmed, new[] { s, s + 6 }) }, Lines(full));
        Assert.Equal(new[] { new LineSpan(1, 600, 6) }, r);
    }

    [Fact]
    public void Utf16_surrogate_pairs_count_as_two_units()
    {
        string line = "\U0001F600 hit";                    // emoji = 2 UTF-16 units
        var r = HighlightMapper.Map(new[] { H(1, 4, line, new[] { 3, 6 }) }, Lines(line));
        var span = Assert.Single(r);
        Assert.Equal("hit", line.Substring(span.Column, span.Length));
    }

    [Fact]
    public void Lines_that_changed_on_disk_are_skipped()
    {
        var r = HighlightMapper.Map(new[] { H(1, 1, "old text", new[] { 0, 3 }) }, Lines("completely different"));
        Assert.Empty(r);
    }

    [Fact]
    public void Lines_past_the_end_and_hits_without_spans_are_skipped()
    {
        var hits = new[] { H(5, 1, "x", new[] { 0, 1 }), H(1, 1, "x") };
        Assert.Empty(HighlightMapper.Map(hits, Lines("x")));
    }

    [Fact]
    public void Out_of_range_spans_are_dropped()
    {
        var r = HighlightMapper.Map(new[] { H(1, 1, "abc", new[] { 0, 9 }, new[] { -1, 2 }, new[] { 2, 2 }, new[] { 1, 2 }) }, Lines("abc"));
        Assert.Equal(new[] { new LineSpan(1, 1, 1) }, r);
    }

    [Fact]
    public void Limit_caps_the_number_of_ranges()
    {
        var hits = Enumerable.Range(1, 100).Select(i => H(i, 1, "a", new[] { 0, 1 })).ToList();
        var r = HighlightMapper.Map(hits, _ => "a", limit: 10);
        Assert.Equal(10, r.Count);
    }

    [Fact]
    public void Tabs_in_the_line_keep_their_positions()
    {
        string line = "\tfoo bar";
        var r = HighlightMapper.Map(new[] { H(1, 6, line, new[] { 5, 8 }) }, Lines(line));
        Assert.Equal("bar", line.Substring(r[0].Column, r[0].Length));
    }
}

public class FileTextTests
{
    [Fact]
    public void Utf8_with_bom_is_decoded_and_line_endings_normalized()
    {
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(System.Text.Encoding.UTF8.GetBytes("a\r\nb\rc\n")).ToArray();
        Assert.Equal("a\nb\nc\n", FileText.Decode(bytes));
    }

    [Fact]
    public void Nul_in_the_first_8k_means_binary() =>
        Assert.Null(FileText.Decode(new byte[] { 65, 66, 0, 67 }));

    [Fact]
    public void Nul_after_the_probe_window_is_still_text()
    {
        var data = Enumerable.Repeat((byte)'a', 9000).Concat(new byte[] { 0 }).ToArray();
        Assert.NotNull(FileText.Decode(data));
    }

    [Fact]
    public void Mostly_invalid_utf8_falls_back_to_latin1()
    {
        var bytes = new byte[] { 0xE9, 0xE8, 0xE0, (byte)'x' };         // "éèàx" in Latin-1
        Assert.Equal("éèàx", FileText.Decode(bytes));
    }

    [Fact]
    public void A_little_invalid_utf8_is_replaced_not_reinterpreted()
    {
        var bytes = Enumerable.Repeat((byte)'a', 500).Concat(new byte[] { 0xFF }).ToArray();
        var s = FileText.Decode(bytes)!;
        Assert.Contains('\uFFFD', s);
        Assert.Equal(501, s.Length);
    }

    [Fact]
    public void Read_reports_missing_files_and_binary_files()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sift-read-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var bin = Path.Combine(dir, "b.bin");
        File.WriteAllBytes(bin, new byte[] { 1, 0, 2 });
        var txt = Path.Combine(dir, "a.txt");
        File.WriteAllText(txt, "hello");
        Assert.Equal("Binary file - no preview.", FileText.Read(bin).Error);
        Assert.StartsWith("Can't open file", FileText.Read(Path.Combine(dir, "nope")).Error);
        Assert.Equal("hello", FileText.Read(txt).Text);
        Directory.Delete(dir, true);
    }
}
