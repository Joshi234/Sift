using Sift.App.Models;
using Sift.App.Protocol;
using Sift.App.Tests.Support;
using Sift.App.ViewModels;
using Xunit;

namespace Sift.App.Tests;

public class MainViewModelTests
{
    private static readonly string Root = TestPaths.P(@"C:\proj");

    private static Harness Started(string? folder = null, Action<Harness>? before = null)
    {
        var h = new Harness();
        before?.Invoke(h);
        h.Vm.Initialize(folder ?? Root);
        return h;
    }

    /// <summary>Starts a search and returns its request id (the engine has received it).</summary>
    private static int Search(Harness h, string query = "Player", int nth = 1)
    {
        h.Vm.Query = query;
        h.Vm.StartSearch();
        return h.WaitRequest("search", nth).GetProperty("id").GetInt32();
    }

    private static void Emit(Harness h, params string[] lines) => h.Launcher.Current.EmitMany(lines);

    private static (int, int, string, int[][]) Hit(int line, string text, int s, int e) => (line, s + 1, text, new[] { new[] { s, e } });

    private static void Finish(Harness h, int id, params (string path, int matches, (int line, int col, string text, int[][] spans)[] hits)[] files)
    {
        Emit(h, Lines.Files(id, files), Lines.Done(id, files.Length, files.Sum(f => f.matches), files.Sum(f => f.hits.Length)));
        Assert.True(h.PumpUntil(() => !h.Vm.IsSearching), "search did not finish");
    }

    private static (string, int, (int, int, string, int[][])[]) F(string name, params (int line, string text)[] lines) =>
        (TestPaths.In(Root, name), lines.Length, lines.Select(l => Hit(l.line, l.text, 0, 3)).ToArray());

    // ------------------------------------------------------------------ start up

    [Fact]
    public void Initialize_configures_the_engine_before_opening_the_folder()
    {
        using var h = Started();
        var conn = h.Launcher.Current;
        var cmds = conn.RequestDocs().Select(d => d.GetProperty("cmd").GetString()).ToList();
        Assert.Equal(new[] { "configure", "open_folder" }, cmds);
    }

    [Fact]
    public void Configure_carries_cache_settings_including_preload_and_persist()
    {
        using var h = Started();
        var cfg = h.WaitRequest("configure");
        Assert.True(cfg.GetProperty("cache_enabled").GetBoolean());
        Assert.True(cfg.GetProperty("preload").GetBoolean());
        Assert.True(cfg.GetProperty("persist").GetBoolean());
        Assert.Equal(2048, cfg.GetProperty("memory_limit_mb").GetInt32());
        Assert.Equal(1024, cfg.GetProperty("disk_limit_mb").GetInt32());
        Assert.Equal(JsonValueKindNull, cfg.GetProperty("cache_dir").ValueKind.ToString());
    }

    private const string JsonValueKindNull = "Null";

    [Fact]
    public void Initialize_with_a_folder_sends_open_folder_right_away_with_filters()
    {
        using var h = Started();
        var open = h.WaitRequest("open_folder");
        Assert.Equal(Root, open.GetProperty("root").GetString());
        Assert.Equal("", open.GetProperty("include").GetString());
        Assert.Contains("node_modules", open.GetProperty("skip").GetString());
    }

    [Fact]
    public void Initialize_without_a_folder_does_not_open_anything()
    {
        using var h = new Harness();
        h.Vm.Initialize(null);
        Assert.Empty(h.Requests("open_folder"));
        Assert.Single(h.Requests("configure"));
    }

    [Fact]
    public void Command_line_folder_wins_over_the_saved_one()
    {
        using var h = new Harness(useStore: true);
        h.Store.Save(new AppSettings { Folder = TestPaths.P(@"C:\proj2") });
        h.Vm.Initialize(Root);
        Assert.Equal(Root, h.Vm.Folder);
        Assert.Equal(Root, h.WaitRequest("open_folder").GetProperty("root").GetString());
    }

    [Fact]
    public void Saved_folder_is_used_when_there_is_no_argument()
    {
        using var h = new Harness(useStore: true);
        h.Store.Save(new AppSettings { Folder = TestPaths.P(@"C:\proj2") });
        h.Vm.Initialize(null);
        Assert.Equal(TestPaths.P(@"C:\proj2"), h.WaitRequest("open_folder").GetProperty("root").GetString());
    }

    [Fact]
    public void Missing_engine_is_reported_in_the_status_bar()
    {
        using var h = new Harness();
        h.Launcher.Fail = true;
        h.Vm.Initialize(Root);
        Assert.Contains("not found", h.Vm.StatusText);
        Assert.Contains("not found", h.Vm.CacheText);
    }

    // ------------------------------------------------------------------ folder -> open_folder

    [Fact]
    public void SetFolder_sends_open_folder_immediately_and_focuses_the_query()
    {
        using var h = Started(folder: "");
        string? focus = null;
        h.Vm.FocusRequested += f => focus = f;
        h.Vm.SetFolder(Root);
        Assert.Equal(Root, h.WaitRequest("open_folder").GetProperty("root").GetString());
        Assert.Equal("query", focus);
        Assert.Equal(Root, h.Vm.Folder);
    }

    [Fact]
    public void Changing_the_folder_opens_the_new_one()
    {
        using var h = Started();
        h.Vm.SetFolder(TestPaths.P(@"C:\proj2"));
        Assert.Equal(TestPaths.P(@"C:\proj2"), h.WaitRequest("open_folder", 2).GetProperty("root").GetString());
    }

    [Fact]
    public void Committing_an_unchanged_folder_does_not_resend()
    {
        using var h = Started();
        h.Vm.CommitFolder();
        h.Vm.CommitFolder();
        Assert.Single(h.Requests("open_folder"));
    }

    [Fact]
    public void Typing_without_committing_sends_nothing()
    {
        using var h = Started(folder: "");
        h.Vm.Folder = TestPaths.P(@"C:\pro");
        h.Vm.Folder = TestPaths.P(@"C:\proj");
        Assert.Empty(h.Requests("open_folder"));
        h.Vm.CommitFolder();
        Assert.Single(h.Requests("open_folder"));
    }

    [Fact]
    public void Nonexistent_folder_is_not_opened()
    {
        using var h = Started(folder: "");
        h.Vm.Folder = TestPaths.P(@"C:\nope");
        h.Vm.CommitFolder();
        Assert.Empty(h.Requests("open_folder"));
    }

    [Fact]
    public void Changing_include_or_skip_and_committing_reopens_the_folder()
    {
        using var h = Started();
        h.Vm.Include = "cs, json";
        h.Vm.CommitFolder();
        var second = h.WaitRequest("open_folder", 2);
        Assert.Equal("cs, json", second.GetProperty("include").GetString());
        h.Vm.Skip = "bin obj";
        h.Vm.CommitFolder();
        Assert.Equal("bin obj", h.WaitRequest("open_folder", 3).GetProperty("skip").GetString());
    }

    [Fact]
    public void Reordering_skip_names_does_not_count_as_a_change()
    {
        using var h = Started();
        h.Vm.Skip = "bin obj";
        h.Vm.CommitFolder();
        h.Vm.Skip = "obj, BIN";
        h.Vm.CommitFolder();
        Assert.Equal(2, h.Requests("open_folder").Count());
    }

    [Theory]
    [InlineData(@"C:\")]
    public void Drive_roots_are_never_preloaded(string root)
    {
        using var h = new Harness();
        root = TestPaths.P(root);
        h.Dirs.Add(root);
        h.Vm.Initialize(root);
        Assert.Empty(h.Requests("open_folder"));
        Assert.Contains("too broad", h.Vm.CacheText);
    }

    [Fact]
    public void Disabled_preload_means_no_open_folder()
    {
        using var h = Started(folder: "");
        h.Vm.ApplyCacheSettings(h.Vm.Cache with { Preload = false });
        h.Vm.SetFolder(Root);
        Assert.Empty(h.Requests("open_folder"));
        Assert.Equal("", h.Vm.CacheText);
    }

    [Fact]
    public void Disabled_cache_means_no_open_folder()
    {
        using var h = Started(folder: "");
        h.Vm.ApplyCacheSettings(h.Vm.Cache with { Enabled = false });
        h.Vm.SetFolder(Root);
        Assert.Empty(h.Requests("open_folder"));
    }

    [Fact]
    public void Index_progress_and_ready_show_in_the_status_bar()
    {
        using var h = Started();
        int id = h.WaitRequest("open_folder").GetProperty("id").GetInt32();
        Assert.Equal("Indexing\u2026", h.Vm.CacheText);
        Emit(h, Lines.Progress(id, Root, 1200, 5000));
        Assert.True(h.PumpUntil(() => h.Vm.CacheText.Contains("1,200 / 5,000")));
        Emit(h, Lines.Ready(id, Root));
        Assert.True(h.PumpUntil(() => h.Vm.CacheText.StartsWith("Indexed 5,000 files")));
        Assert.Contains("100.0 MB", h.Vm.CacheText);
        Assert.Contains("20.0 MB on disk", h.Vm.CacheText);
    }

    [Fact]
    public void Unsolicited_background_index_events_update_the_status()
    {
        using var h = Started();
        int id = h.WaitRequest("open_folder").GetProperty("id").GetInt32();
        Emit(h, Lines.Ready(id, Root, 10));
        Assert.True(h.PumpUntil(() => h.Vm.CacheText.StartsWith("Indexed 10")));
        Emit(h, Lines.Progress(id, Root, 3, 10));   // handler is gone: arrives as unsolicited
        Assert.True(h.PumpUntil(() => h.Vm.CacheText.Contains("3 / 10")));
    }

    [Fact]
    public void Index_events_of_another_folder_are_ignored()
    {
        using var h = Started();
        int id = h.WaitRequest("open_folder").GetProperty("id").GetInt32();
        Emit(h, Lines.Progress(id, TestPaths.P(@"C:\other"), 1, 2), Lines.Progress(id, Root, 7, 9));
        Assert.True(h.PumpUntil(() => h.Vm.CacheText.Contains("7 / 9")));
    }

    [Fact]
    public void Index_error_is_shown()
    {
        using var h = Started();
        int id = h.WaitRequest("open_folder").GetProperty("id").GetInt32();
        Emit(h, Lines.Error(id, "disk full", "index"));
        Assert.True(h.PumpUntil(() => h.Vm.CacheText.Contains("disk full")));
    }

    // ------------------------------------------------------------------ search

    [Fact]
    public void Search_request_carries_query_flags_and_filters()
    {
        using var h = Started();
        h.Vm.MatchCase = true; h.Vm.WholeWord = true; h.Vm.Regex = true;
        h.Vm.Include = " cs "; h.Vm.Skip = "bin";
        Search(h, "a.b");
        var req = h.WaitRequest("search");
        Assert.Equal(Root, req.GetProperty("root").GetString());
        Assert.Equal("a.b", req.GetProperty("query").GetString());
        Assert.True(req.GetProperty("case").GetBoolean());
        Assert.True(req.GetProperty("word").GetBoolean());
        Assert.True(req.GetProperty("regex").GetBoolean());
        Assert.Equal("cs", req.GetProperty("include").GetString());
        Assert.Equal("bin", req.GetProperty("skip").GetString());
        Assert.Equal(1000, req.GetProperty("max_per_file").GetInt32());
        Assert.Equal(50000, req.GetProperty("max_total").GetInt32());
    }

    [Fact]
    public void Search_groups_results_by_file_and_selects_the_first_line()
    {
        using var h = Started();
        int id = Search(h);
        Finish(h, id, F("b.cs", (3, "class B"), (9, "B()")), F("a.cs", (1, "class A")));
        Assert.Equal(2, h.Vm.Results.Files.Count);
        // sorted by path after the search finished
        Assert.Equal(new[] { "a.cs", "b.cs" }, h.Vm.Results.Files.Select(f => f.Name));
        Assert.Equal(5, h.Vm.Results.Rows.Count);                      // 2 headers + 3 lines
        Assert.False(h.Vm.IsSearching);
        Assert.NotNull(h.Vm.SelectedRow);
        Assert.Equal(1, h.Vm.SelectedRow!.Hit!.Line);
        Assert.Equal("a.cs", h.Vm.SelectedRow.File.Name);
    }

    [Fact]
    public void Status_line_shows_matches_files_time_and_plan()
    {
        using var h = Started();
        int id = Search(h);
        Emit(h, Lines.Files(id, F("a.cs", (1, "abc")), F("b.cs", (2, "abc"))), Lines.Done(id, 2, 2, 2, ms: 8.4, plan: "index"));
        Assert.True(h.PumpUntil(() => !h.Vm.IsSearching));
        Assert.Equal("2 matches in 2 files \u00b7 8.4 ms \u00b7 index", h.Vm.StatusText);
        Assert.Equal("2 matches in 2 files", h.Vm.Summary);
    }

    [Theory]
    [InlineData(1, 1, "1 match in 1 file")]
    [InlineData(1200, 41, "1,200 matches in 41 files")]
    public void Summary_uses_singular_and_grouping(long matches, long files, string expected)
    {
        using var h = Started();
        int id = Search(h);
        Emit(h, Lines.Files(id, F("a.cs", (1, "abc"))), Lines.Done(id, files, matches, 1, ms: 1500, plan: "scan"));
        Assert.True(h.PumpUntil(() => !h.Vm.IsSearching));
        Assert.Equal(expected, h.Vm.Summary);
        Assert.StartsWith(expected + " \u00b7 1.50 s \u00b7 scan", h.Vm.StatusText);
    }

    [Fact]
    public void Truncation_is_shown_when_fewer_lines_were_sent_than_matched()
    {
        using var h = Started();
        int id = Search(h);
        Emit(h, Lines.Files(id, F("a.cs", (1, "abc"))), Lines.Done(id, 1, 120000, 50000));
        Assert.True(h.PumpUntil(() => !h.Vm.IsSearching));
        Assert.Contains("120,000 matches in 1 file", h.Vm.StatusText);
        Assert.EndsWith("showing first 50,000 lines", h.Vm.StatusText);
    }

    [Fact]
    public void File_with_more_matches_than_listed_lines_keeps_the_exact_count()
    {
        using var h = Started();
        int id = Search(h);
        var trunc = (TestPaths.In(Root, "big.cs"), 4321, new[] { Hit(1, "abc", 0, 3) });
        Finish(h, id, trunc);
        Assert.Equal(4321, h.Vm.Results.Files[0].Matches);
        Assert.Single(h.Vm.Results.Files[0].Hits);
        Assert.Equal(4321, h.Vm.Results.TotalMatches);
    }

    [Fact]
    public void No_matches_shows_a_placeholder_and_status()
    {
        using var h = Started();
        int id = Search(h);
        Emit(h, Lines.Done(id, 0, 0, 0, ms: 3));
        Assert.True(h.PumpUntil(() => !h.Vm.IsSearching));
        Assert.Equal("No matches", h.Vm.StatusText.Split(" \u00b7 ")[0]);
        Assert.Equal("No matches.", h.Vm.Placeholder);
        Assert.Equal("No results", h.Vm.Summary);
        Assert.Null(h.Vm.SelectedRow);
    }

    [Fact]
    public void Empty_query_does_not_search_and_focuses_the_query_box()
    {
        using var h = Started();
        string? focus = null;
        h.Vm.FocusRequested += f => focus = f;
        h.Vm.Query = "";
        h.Vm.StartSearch();
        Assert.Empty(h.Requests("search"));
        Assert.Equal("query", focus);
    }

    [Fact]
    public void Missing_folder_marks_the_field_invalid_and_does_not_search()
    {
        using var h = Started(folder: "");
        string? focus = null;
        h.Vm.FocusRequested += f => focus = f;
        h.Vm.Folder = TestPaths.P(@"C:\does-not-exist");
        h.Vm.Query = "x";
        h.Vm.StartSearch();
        Assert.True(h.Vm.FolderInvalid);
        Assert.Equal("That folder doesn't exist.", h.Vm.StatusText);
        Assert.Equal("folder", focus);
        Assert.Empty(h.Requests("search"));
        h.Vm.Folder = Root;
        Assert.False(h.Vm.FolderInvalid);
    }

    [Fact]
    public void Starting_a_search_sets_running_state_and_clears_old_results()
    {
        using var h = Started();
        int id = Search(h);
        Finish(h, id, F("a.cs", (1, "abc")));
        int id2 = Search(h, "other", 2);
        Assert.True(h.Vm.IsSearching);
        Assert.Equal("Stop", h.Vm.GoButtonText);
        Assert.Empty(h.Vm.Results.Rows);
        Assert.Null(h.Vm.SelectedRow);
        Assert.Equal("Searching\u2026", h.Vm.StatusText);
        Assert.NotEqual(id, id2);
    }

    [Fact]
    public void Streaming_results_appear_before_done_and_first_line_is_selected()
    {
        using var h = Started();
        int id = Search(h);
        Emit(h, Lines.Files(id, F("a.cs", (1, "abc"))));
        Assert.True(h.PumpUntil(() => h.Vm.Results.Files.Count == 1));
        Assert.True(h.Vm.IsSearching);
        Assert.NotNull(h.Vm.SelectedRow);
        Assert.Equal("1 match in 1 file", h.Vm.Summary);
        Emit(h, Lines.Files(id, F("b.cs", (2, "abc"))), Lines.Done(id, 2, 2, 2));
        Assert.True(h.PumpUntil(() => !h.Vm.IsSearching));
        Assert.Equal(2, h.Vm.Results.Files.Count);
    }

    [Fact]
    public void Many_engine_batches_reach_the_ui_in_few_updates()
    {
        using var h = Started();
        int id = Search(h);
        int before = h.Ui.PostedCount;
        int collectionEvents = 0;
        h.Vm.Results.Rows.CollectionChanged += (_, _) => collectionEvents++;
        for (int i = 0; i < 500; i++) Emit(h, Lines.Files(id, F($"f{i}.cs", (1, "abc"))));
        Emit(h, Lines.Done(id, 500, 500, 500));
        Assert.True(h.PumpUntil(() => !h.Vm.IsSearching));
        Assert.Equal(500, h.Vm.Results.Files.Count);
        Assert.True(collectionEvents < 60, $"{collectionEvents} collection events for 500 batches");
        Assert.True(h.Ui.PostedCount - before < 100, "too many dispatcher posts");
    }

    [Fact]
    public void Flushes_are_throttled_to_the_flush_interval()
    {
        using var h = Started();
        int id = Search(h);
        Emit(h, Lines.Files(id, F("a.cs", (1, "x"))));
        h.PumpUntil(() => h.Vm.Results.Files.Count == 1);
        Emit(h, Lines.Files(id, F("b.cs", (1, "x"))));
        h.PumpUntil(() => h.Vm.Results.Files.Count == 2);
        lock (h.Ui.Delays) Assert.Contains(h.Ui.Delays, d => d > TimeSpan.Zero && d <= MainViewModel.FlushInterval);
    }

    [Fact]
    public void A_new_search_replaces_the_old_one_and_ignores_its_events()
    {
        using var h = Started();
        int a = Search(h, "one");
        int b = Search(h, "two", 2);
        Emit(h, Lines.Files(a, F("stale.cs", (1, "x"))), Lines.Done(a, 1, 1, 1));
        Emit(h, Lines.Files(b, F("fresh.cs", (1, "x"))), Lines.Done(b, 1, 1, 1));
        Assert.True(h.PumpUntil(() => !h.Vm.IsSearching));
        Assert.Equal(new[] { "fresh.cs" }, h.Vm.Results.Files.Select(f => f.Name));
    }

    [Fact]
    public void Late_events_of_a_replaced_search_never_end_the_new_one()
    {
        using var h = Started();
        int a = Search(h, "one");
        int b = Search(h, "two", 2);
        Emit(h, Lines.Done(a, 0, 0, 0, cancelled: true));
        h.Pump();
        Thread.Sleep(30);
        h.Pump();
        Assert.True(h.Vm.IsSearching);
        Emit(h, Lines.Done(b, 0, 0, 0));
        Assert.True(h.PumpUntil(() => !h.Vm.IsSearching));
    }

    [Fact]
    public void Escape_cancels_a_running_search_and_reports_Stopped()
    {
        using var h = Started();
        int id = Search(h);
        h.Vm.Escape();
        var cancel = h.WaitRequest("cancel");
        Assert.Equal(id, cancel.GetProperty("target").GetInt32());
        Emit(h, Lines.Files(id, F("a.cs", (1, "x"))), Lines.Done(id, 1, 1, 1, cancelled: true));
        Assert.True(h.PumpUntil(() => !h.Vm.IsSearching));
        Assert.StartsWith("Stopped. ", h.Vm.StatusText);
        Assert.Equal("Search", h.Vm.GoButtonText);
    }

    [Fact]
    public void Cancelled_search_with_no_results_shows_Stopped_placeholder()
    {
        using var h = Started();
        int id = Search(h);
        h.Vm.CancelSearch();
        Emit(h, Lines.Done(id, 0, 0, 0, cancelled: true));
        Assert.True(h.PumpUntil(() => !h.Vm.IsSearching));
        Assert.Equal("Stopped.", h.Vm.Placeholder);
    }

    [Fact]
    public void Escape_clears_the_query_only_when_idle_and_focused()
    {
        using var h = Started();
        h.Vm.Query = "abc";
        h.Vm.Escape(queryFocused: false);
        Assert.Equal("abc", h.Vm.Query);
        h.Vm.Escape(queryFocused: true);
        Assert.Equal("", h.Vm.Query);
    }

    [Fact]
    public void Search_button_toggles_between_search_and_stop()
    {
        using var h = Started();
        h.Vm.Query = "x";
        h.Vm.SearchOrStop();
        Assert.True(h.Vm.IsSearching);
        int id = h.WaitRequest("search").GetProperty("id").GetInt32();
        h.Vm.SearchOrStop();
        h.WaitRequest("cancel");
        Emit(h, Lines.Done(id, 0, 0, 0, cancelled: true));
        Assert.True(h.PumpUntil(() => !h.Vm.IsSearching));
    }

    // ------------------------------------------------------------------ errors

    [Fact]
    public void Invalid_regex_marks_the_query_and_keeps_the_engine_message()
    {
        using var h = Started();
        h.Vm.Regex = true;
        int id = Search(h, "(");
        Emit(h, Lines.Error(id, "invalid regex: unclosed group"));
        Assert.True(h.PumpUntil(() => !h.Vm.IsSearching));
        Assert.True(h.Vm.QueryInvalid);
        Assert.Equal("invalid regex: unclosed group", h.Vm.QueryError);
        Assert.Equal("invalid regex: unclosed group", h.Vm.StatusText);
        Assert.Empty(h.Vm.Results.Rows);
    }

    [Fact]
    public void Editing_the_query_clears_the_invalid_state()
    {
        using var h = Started();
        int id = Search(h, "(");
        Emit(h, Lines.Error(id, "bad"));
        Assert.True(h.PumpUntil(() => h.Vm.QueryInvalid));
        h.Vm.Query = "()";
        Assert.False(h.Vm.QueryInvalid);
        Assert.Null(h.Vm.QueryError);
    }

    [Fact]
    public void A_new_search_clears_the_invalid_state_before_the_answer()
    {
        using var h = Started();
        int id = Search(h, "(");
        Emit(h, Lines.Error(id, "bad"));
        Assert.True(h.PumpUntil(() => h.Vm.QueryInvalid));
        h.Vm.StartSearch();
        Assert.False(h.Vm.QueryInvalid);
    }

    [Fact]
    public void Other_engine_errors_are_shown_as_search_failures()
    {
        using var h = Started();
        int id = Search(h);
        Emit(h, Lines.Error(id, "disk on fire", "io"));
        Assert.True(h.PumpUntil(() => !h.Vm.IsSearching));
        Assert.False(h.Vm.QueryInvalid);
        Assert.Equal("Search failed: disk on fire", h.Vm.StatusText);
    }

    [Fact]
    public void Engine_crash_ends_the_search_and_the_next_one_restarts_and_reopens()
    {
        using var h = Started();
        int id = Search(h);
        h.Launcher.Current.Crash();
        Assert.True(h.PumpUntil(() => !h.Vm.IsSearching));
        Assert.Contains("stopped unexpectedly", h.Vm.StatusText);

        int id2 = Search(h, "again", 2);
        Assert.Equal(2, h.Launcher.Count);
        Assert.NotEqual(id, id2);
        // Restarted -> configure + open_folder are re-sent to the new process
        Assert.True(h.PumpUntil(() => h.Launcher.Current.Commands("open_folder").Any() && h.Launcher.Current.Commands("configure").Any()));
        Emit(h, Lines.Files(id2, F("a.cs", (1, "x"))), Lines.Done(id2, 1, 1, 1));
        Assert.True(h.PumpUntil(() => !h.Vm.IsSearching));
        Assert.Single(h.Vm.Results.Files);
    }

    [Fact]
    public void Missing_engine_at_search_time_does_not_leave_the_ui_running()
    {
        using var h = Started();
        h.Launcher.Fail = true;
        h.Launcher.Current.Crash();
        h.PumpUntil(() => !h.Engine.IsRunning);
        h.Vm.Query = "x";
        h.Vm.StartSearch();
        Assert.False(h.Vm.IsSearching);
        Assert.Contains("not found", h.Vm.StatusText);
    }

    // ------------------------------------------------------------------ navigation

    private static Harness ThreeFiles(out int id)
    {
        var h = Started();
        id = Search(h);
        Finish(h, id, F("a.cs", (1, "aaa"), (5, "aaa")), F("b.cs", (2, "bbb")), F("c.cs", (7, "ccc"), (8, "ccc")));
        return h;
    }

    [Fact]
    public void F8_walks_all_lines_across_files_in_order()
    {
        using var h = ThreeFiles(out _);
        var seen = new List<string> { Id(h.Vm.SelectedRow!) };
        for (int i = 0; i < 4; i++) { h.Vm.StepNext(); seen.Add(Id(h.Vm.SelectedRow!)); }
        Assert.Equal(new[] { "a.cs:1", "a.cs:5", "b.cs:2", "c.cs:7", "c.cs:8" }, seen);
    }

    [Fact]
    public void F8_stops_at_the_last_line()
    {
        using var h = ThreeFiles(out _);
        for (int i = 0; i < 10; i++) h.Vm.StepNext();
        Assert.Equal("c.cs:8", Id(h.Vm.SelectedRow!));
    }

    [Fact]
    public void ShiftF8_walks_backwards_across_files()
    {
        using var h = ThreeFiles(out _);
        for (int i = 0; i < 4; i++) h.Vm.StepNext();
        var seen = new List<string>();
        for (int i = 0; i < 4; i++) { h.Vm.StepPrevious(); seen.Add(Id(h.Vm.SelectedRow!)); }
        Assert.Equal(new[] { "c.cs:7", "b.cs:2", "a.cs:5", "a.cs:1" }, seen);
        h.Vm.StepPrevious();
        Assert.Equal("a.cs:1", Id(h.Vm.SelectedRow!));
    }

    [Fact]
    public void F8_expands_collapsed_files_it_lands_in()
    {
        using var h = ThreeFiles(out _);
        h.Vm.CollapseAll();
        Assert.Equal(3, h.Vm.Results.Rows.Count);
        h.Vm.StepNext();
        Assert.True(h.Vm.Results.Files[0].Expanded);
        Assert.Equal("a.cs:1", Id(h.Vm.SelectedRow!));
        Assert.Contains(h.Vm.SelectedRow!, h.Vm.Results.Rows);
    }

    [Fact]
    public void F8_from_a_file_header_goes_to_its_first_line()
    {
        using var h = ThreeFiles(out _);
        h.Vm.SelectedRow = h.Vm.Results.Files[1].HeaderRow;
        h.Vm.StepNext();
        Assert.Equal("b.cs:2", Id(h.Vm.SelectedRow!));
        h.Vm.SelectedRow = h.Vm.Results.Files[2].HeaderRow;
        h.Vm.StepPrevious();
        Assert.Equal("b.cs:2", Id(h.Vm.SelectedRow!));
    }

    [Fact]
    public void F8_without_results_does_nothing()
    {
        using var h = Started();
        h.Vm.StepNext();
        h.Vm.StepPrevious();
        Assert.Null(h.Vm.SelectedRow);
    }

    private static string Id(ResultRow r) => $"{r.File.Name}:{r.Hit?.Line}";

    [Fact]
    public void ExpandAll_and_CollapseAll_change_the_row_list()
    {
        using var h = ThreeFiles(out _);
        Assert.Equal(8, h.Vm.Results.Rows.Count);
        h.Vm.CollapseAll();
        Assert.Equal(3, h.Vm.Results.Rows.Count);
        Assert.True(h.Vm.SelectedRow!.IsFile);               // selection moved to a visible row
        h.Vm.ExpandAll();
        Assert.Equal(8, h.Vm.Results.Rows.Count);
    }

    [Fact]
    public void Activating_a_file_row_toggles_it_and_a_hit_row_opens_the_editor()
    {
        using var h = ThreeFiles(out _);
        h.Vm.ActivateRow(h.Vm.Results.Files[0].HeaderRow);
        Assert.False(h.Vm.Results.Files[0].Expanded);
        h.Vm.ActivateRow(h.Vm.Results.Files[0].HeaderRow);
        Assert.True(h.Vm.Results.Files[0].Expanded);
        h.Vm.ActivateRow(h.Vm.Results.Files[1].HitRows[0]);
        Assert.Single(h.Shell.Opened);               // default editor = system default
    }

    // ------------------------------------------------------------------ preview

    [Fact]
    public void Selecting_a_row_loads_the_preview_with_matches_and_target()
    {
        using var h = Started();
        h.Files[TestPaths.In(Root, "a.cs")] = "using System;\nclass Player { }\nvar p = new Player();\n";
        int id = Search(h);
        var f = (TestPaths.In(Root, "a.cs"), 2, new[]
        {
            (2, 7, "class Player { }", new[] { new[] { 6, 12 } }),
            (3, 13, "var p = new Player();", new[] { new[] { 12, 18 } }),
        });
        Finish(h, id, f);
        Assert.True(h.PumpUntil(() => h.Vm.Preview.HasDocument));
        Assert.Equal(h.Files[TestPaths.In(Root, "a.cs")], h.Vm.Preview.Text);
        Assert.Equal(2, h.Vm.Preview.Matches.Count);
        Assert.Equal(new Services.LineSpan(2, 6, 6), h.Vm.Preview.Target);
        Assert.Equal("a.cs", h.Vm.Preview.HeaderPath);
        Assert.Equal(":2", h.Vm.Preview.HeaderLine);

        h.Vm.SelectedRow = h.Vm.Results.Files[0].HitRows[1];
        Assert.Equal(new Services.LineSpan(3, 12, 6), h.Vm.Preview.Target);
        Assert.Equal(":3", h.Vm.Preview.HeaderLine);
    }

    [Fact]
    public void Unreadable_file_shows_a_message_in_the_preview()
    {
        using var h = Started();
        int id = Search(h);
        Finish(h, id, F("gone.cs", (1, "abc")));
        Assert.True(h.PumpUntil(() => h.Vm.Preview.Message is not null));
        Assert.StartsWith("Can't open file", h.Vm.Preview.Message);
        Assert.False(h.Vm.Preview.HasDocument);
    }

    [Fact]
    public void Markdown_files_are_flagged_and_follow_the_rendered_toggle()
    {
        using var h = Started();
        h.Files[TestPaths.In(Root, "README.md")] = "# Title\n\nhello world\n";
        int id = Search(h, "hello");
        Finish(h, id, (TestPaths.In(Root, "README.md"), 1, new[] { (3, 1, "hello world", new[] { new[] { 0, 5 } }) }));
        Assert.True(h.PumpUntil(() => h.Vm.Preview.HasDocument));
        Assert.True(h.Vm.Preview.IsMarkdown);
        Assert.True(h.Vm.Preview.RenderMarkdown);
        h.Vm.MarkdownRendered = false;
        Assert.False(h.Vm.Preview.RenderMarkdown);
        h.Vm.MarkdownRendered = true;
        Assert.True(h.Vm.Preview.RenderMarkdown);
    }

    [Fact]
    public void Switching_between_hits_of_one_file_does_not_reload_the_document()
    {
        using var h = Started();
        h.Files[TestPaths.In(Root, "a.cs")] = "x\ny\nz\n";
        int id = Search(h);
        Finish(h, id, F("a.cs", (1, "x"), (2, "y")));
        Assert.True(h.PumpUntil(() => h.Vm.Preview.HasDocument));
        int docChanges = 0, targetChanges = 0;
        h.Vm.Preview.DocumentChanged += () => docChanges++;
        h.Vm.Preview.TargetChanged += () => targetChanges++;
        h.Vm.SelectedRow = h.Vm.Results.Files[0].HitRows[1];
        Assert.Equal(0, docChanges);
        Assert.Equal(1, targetChanges);
    }

    [Fact]
    public void A_new_search_clears_the_preview()
    {
        using var h = Started();
        h.Files[TestPaths.In(Root, "a.cs")] = "abc";
        int id = Search(h);
        Finish(h, id, F("a.cs", (1, "abc")));
        Assert.True(h.PumpUntil(() => h.Vm.Preview.HasDocument));
        Search(h, "zzz", 2);
        Assert.False(h.Vm.Preview.HasDocument);
        Assert.Equal("", h.Vm.Preview.HeaderPath);
    }

    // ------------------------------------------------------------------ opening / copying

    private static EditorInfo VsCode => new("VS Code", EditorKind.VsCodeLike, @"C:\vs\Code.exe");

    [Fact]
    public void OpenSelected_uses_the_chosen_editor_with_line_and_column()
    {
        using var h = ThreeFiles(out _);
        h.Vm.Editors.Add(VsCode);
        h.Vm.ChooseEditor(VsCode);
        h.Vm.SelectedRow = h.Vm.Results.Files[0].HitRows[1];
        h.Vm.OpenSelected();
        var run = Assert.Single(h.Shell.Runs);
        Assert.Equal(@"C:\vs\Code.exe", run.FileName);
        Assert.Equal(new[] { "-g", TestPaths.In(Root, "a.cs") + ":5:1" }, run.Args);
        Assert.Equal("Opened in VS Code", h.Vm.StatusText);
        Assert.Equal("Open in VS Code", h.Vm.OpenButtonText);
    }

    [Fact]
    public void OpenSelected_with_the_system_default_opens_the_file()
    {
        using var h = ThreeFiles(out _);
        h.Vm.OpenSelected();
        Assert.Equal(new[] { TestPaths.In(Root, "a.cs") }, h.Shell.Opened);
        Assert.Equal("Opened", h.Vm.StatusText);
        Assert.Equal("Open", h.Vm.OpenButtonText);
    }

    [Fact]
    public void OpenSelected_on_a_file_row_opens_at_the_first_hit()
    {
        using var h = ThreeFiles(out _);
        h.Vm.Editors.Add(VsCode);
        h.Vm.ChooseEditor(VsCode);
        h.Vm.SelectedRow = h.Vm.Results.Files[2].HeaderRow;
        h.Vm.OpenSelected();
        Assert.Equal(TestPaths.In(Root, "c.cs") + ":7:1", h.Shell.Runs[0].Args[1]);
    }

    [Fact]
    public void Open_failure_is_reported_not_thrown()
    {
        using var h = ThreeFiles(out _);
        h.Shell.Throw = new InvalidOperationException("no app");
        h.Vm.OpenSelected();
        Assert.Equal("Couldn't open: no app", h.Vm.StatusText);
    }

    [Fact]
    public void OpenSelected_without_selection_does_nothing()
    {
        using var h = Started();
        h.Vm.OpenSelected();
        Assert.Empty(h.Shell.Opened);
        Assert.Empty(h.Shell.Runs);
    }

    [Fact]
    public void Context_menu_actions_open_reveal_and_copy()
    {
        using var h = ThreeFiles(out _);
        var row = h.Vm.Results.Files[1].HitRows[0];
        h.Vm.OpenWithDefaultApp(row);
        h.Vm.Reveal(row);
        _ = h.Vm.CopyFullPath(row);
        _ = h.Vm.CopyRelativePath(row);
        _ = h.Vm.CopyPathLine(row);
        _ = h.Vm.CopyLine(row);
        Assert.Equal(new[] { TestPaths.In(Root, "b.cs") }, h.Shell.Opened);
        Assert.Equal(new[] { TestPaths.In(Root, "b.cs") }, h.Shell.Revealed);
        Assert.Equal(new[] { TestPaths.In(Root, "b.cs"), "b.cs", TestPaths.In(Root, "b.cs") + ":2", "bbb" }, h.Clipboard.Texts);
    }

    [Fact]
    public void Copy_path_line_and_line_do_nothing_for_file_rows()
    {
        using var h = ThreeFiles(out _);
        var row = h.Vm.Results.Files[1].HeaderRow;
        _ = h.Vm.CopyPathLine(row);
        _ = h.Vm.CopyLine(row);
        Assert.Empty(h.Clipboard.Texts);
    }

    [Fact]
    public void Reveal_selected_command_reveals_the_selected_file()
    {
        using var h = ThreeFiles(out _);
        h.Vm.RevealSelectedCommand.Execute(null);
        Assert.Equal(new[] { TestPaths.In(Root, "a.cs") }, h.Shell.Revealed);
    }

    // ------------------------------------------------------------------ toggles, titles, focus

    [Fact]
    public void Toggle_commands_flip_the_option_flags()
    {
        using var h = Started();
        h.Vm.ToggleCaseCommand.Execute(null);
        h.Vm.ToggleWholeWordCommand.Execute(null);
        h.Vm.ToggleRegexCommand.Execute(null);
        Assert.True(h.Vm.MatchCase && h.Vm.WholeWord && h.Vm.Regex);
        h.Vm.ToggleCaseCommand.Execute(null);
        Assert.False(h.Vm.MatchCase);
    }

    [Fact]
    public void Focus_and_settings_commands_raise_events()
    {
        using var h = Started();
        var focus = new List<string>();
        int settings = 0;
        h.Vm.FocusRequested += focus.Add;
        h.Vm.SettingsRequested += () => settings++;
        h.Vm.FocusQueryCommand.Execute(null);
        h.Vm.FocusFolderCommand.Execute(null);
        h.Vm.OpenSettingsCommand.Execute(null);
        Assert.Equal(new[] { "query", "folder" }, focus);
        Assert.Equal(1, settings);
    }

    [Theory]
    [InlineData(@"C:\proj", "proj \u2013 Sift")]
    [InlineData(@"C:\proj\", "proj \u2013 Sift")]
    [InlineData("", "Sift")]
    public void Window_title_shows_the_folder_name(string folder, string expected)
    {
        using var h = Started(folder: "");
        h.Vm.Folder = folder.Length > 0 ? TestPaths.P(folder) : folder;
        Assert.Equal(expected, h.Vm.WindowTitle);
    }

    [WindowsFact]
    public void Window_title_of_a_drive_root_is_the_drive()
    {
        using var h = Started(folder: "");
        h.Vm.Folder = @"C:\";
        Assert.Equal("C: \u2013 Sift", h.Vm.WindowTitle);
    }

    // ------------------------------------------------------------------ settings

    [Fact]
    public void Include_and_skip_fields_persist_between_runs()
    {
        using var h = new Harness(useStore: true);
        h.Vm.Initialize(Root);
        h.Vm.Include = "cs, json";
        h.Vm.Skip = "bin obj";
        h.Vm.MatchCase = true;
        h.Vm.Regex = true;
        h.Vm.MarkdownRendered = false;
        h.Vm.Shutdown();

        using var h2 = new Harness(useStore: true);
        File.Copy(h.Store.Path, h2.Store.Path, true);
        h2.Vm.Initialize(null);
        Assert.Equal("cs, json", h2.Vm.Include);
        Assert.Equal("bin obj", h2.Vm.Skip);
        Assert.True(h2.Vm.MatchCase);
        Assert.False(h2.Vm.WholeWord);
        Assert.True(h2.Vm.Regex);
        Assert.False(h2.Vm.MarkdownRendered);
        Assert.Equal(Root, h2.Vm.Folder);
    }

    [Fact]
    public void An_emptied_skip_field_stays_empty_after_a_restart()
    {
        using var h = new Harness(useStore: true);
        h.Vm.Initialize(Root);
        h.Vm.Skip = "";
        h.Vm.Shutdown();
        var loaded = h.Store.Load();
        Assert.Equal("", loaded.Skip);
    }

    [Fact]
    public void Chosen_editor_persists_by_label()
    {
        using var h = new Harness(useStore: true);
        h.Vm.Editors.Insert(0, VsCode);
        h.Vm.Initialize(Root);
        h.Vm.ChooseEditor(VsCode);
        h.Vm.Shutdown();
        Assert.Equal("VS Code", h.Store.Load().Editor);
    }

    [Fact]
    public void Shutdown_saves_settings_and_stops_the_engine()
    {
        using var h = new Harness(useStore: true);
        h.Vm.Initialize(Root);
        var conn = h.Launcher.Current;
        h.Vm.Shutdown();
        Assert.True(File.Exists(h.Store.Path));
        Assert.Single(conn.Commands("shutdown"));
        Assert.True(conn.Killed);
    }

    [Fact]
    public void Applying_cache_settings_reconfigures_saves_and_reopens_the_folder()
    {
        using var h = new Harness(useStore: true);
        h.Vm.Initialize(Root);
        h.Vm.ApplyCacheSettings(new CacheSettings { MemoryMb = 512, DiskMb = 64, Level = 9, Workers = 2, Persist = false, Preload = true, CacheDir = @"D:\c" });
        var cfg = h.WaitRequest("configure", 2);
        Assert.Equal(512, cfg.GetProperty("memory_limit_mb").GetInt32());
        Assert.Equal(64, cfg.GetProperty("disk_limit_mb").GetInt32());
        Assert.Equal(9, cfg.GetProperty("zstd_level").GetInt32());
        Assert.Equal(2, cfg.GetProperty("threads").GetInt32());
        Assert.False(cfg.GetProperty("persist").GetBoolean());
        Assert.True(cfg.GetProperty("preload").GetBoolean());
        Assert.Equal(@"D:\c", cfg.GetProperty("cache_dir").GetString());
        Assert.Equal(2, h.Requests("open_folder").Count());
        var saved = h.Store.Load().Cache;
        Assert.Equal(512, saved.MemoryMb);
        Assert.False(saved.Persist);
    }

    [Fact]
    public void Settings_dialog_values_are_clamped_and_applied()
    {
        using var h = Started();
        var s = new SettingsViewModel(h.Vm) { MemoryMb = 1, DiskMb = 99999999999, Level = 0, Workers = 100000, CacheDir = "   " };
        var c = s.ToSettings();
        Assert.Equal(CacheSettings.MemoryMbMin, c.MemoryMb);
        Assert.Equal(CacheSettings.DiskMbMax, c.DiskMb);
        Assert.Equal(CacheSettings.LevelMin, c.Level);
        Assert.Equal(CacheSettings.MaxWorkers, c.Workers);
        Assert.Null(c.CacheDir);
    }

    [Fact]
    public void Settings_dialog_enables_fields_depending_on_cache_and_persist()
    {
        using var h = Started();
        var s = new SettingsViewModel(h.Vm);
        Assert.True(s.MemoryEnabled);
        Assert.True(s.DiskEnabled);
        s.Persist = false;
        Assert.True(s.MemoryEnabled);
        Assert.False(s.DiskEnabled);
        s.Enabled = false;
        Assert.False(s.MemoryEnabled);
    }

    [Fact]
    public void Settings_dialog_ResetCacheDir_goes_back_to_the_default()
    {
        using var h = Started();
        var s = new SettingsViewModel(h.Vm) { CacheDir = @"D:\x" };
        s.ResetCacheDir();
        Assert.Equal("", s.CacheDir);
        Assert.Null(s.ToSettings().CacheDir);
    }

    [Fact]
    public async Task Settings_dialog_shows_usage_from_the_engine_status()
    {
        var h = Started();
        using var _ = h;
        h.Launcher.Current.RequestReceived += line =>
        {
            if (!line.Contains("\"status\"")) return;
            int id = System.Text.Json.JsonDocument.Parse(line).RootElement.GetProperty("id").GetInt32();
            h.Launcher.Current.Emit("{\"id\":" + id + ",\"ev\":\"status\",\"indexed\":true,\"files\":5000,\"memory_bytes\":31457280,\"disk_usage_bytes\":40000000}");
        };
        var s = new SettingsViewModel(h.Vm);
        await s.RefreshUsageAsync();
        Assert.Equal("In use: 30.0 MB in memory (5,000 files) \u00b7 38.1 MB on disk", s.Usage);
    }

    [Fact]
    public async Task Settings_dialog_clear_cache_sends_clear_cache_and_refreshes_usage()
    {
        var h = Started();
        using var _ = h;
        h.Launcher.Current.RequestReceived += line =>
        {
            var doc = System.Text.Json.JsonDocument.Parse(line).RootElement;
            int id = doc.GetProperty("id").GetInt32();
            switch (doc.GetProperty("cmd").GetString())
            {
                case "clear_cache": h.Launcher.Current.Emit("{\"id\":" + id + ",\"ev\":\"ok\"}"); break;
                case "status": h.Launcher.Current.Emit("{\"id\":" + id + ",\"ev\":\"status\",\"indexed\":false,\"files\":0,\"memory_bytes\":0,\"disk_usage_bytes\":0}"); break;
            }
        };
        var s = new SettingsViewModel(h.Vm);
        await s.ClearDiskCacheAsync();
        Assert.Single(h.Requests("clear_cache"));
        Assert.Equal("In use: 0 B in memory (0 files) \u00b7 0 B on disk", s.Usage);
        Assert.False(s.Busy);
    }

    [Fact]
    public void Settings_dialog_Apply_goes_through_the_main_view_model()
    {
        using var h = Started();
        var s = new SettingsViewModel(h.Vm) { MemoryMb = 777, Preload = false };
        s.Apply();
        Assert.Equal(777, h.Vm.Cache.MemoryMb);
        Assert.False(h.Vm.Cache.Preload);
        var cfg = h.WaitRequest("configure", 2);
        Assert.False(cfg.GetProperty("preload").GetBoolean());
    }
}
