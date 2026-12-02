using Sift.App.Protocol;
using Xunit;

namespace Sift.App.Tests;

/// <summary>Round trips against the exact JSON samples of docs/DESIGN.md section 3.</summary>
public class ProtocolTests
{
    [Fact]
    public void OpenFolder_matches_sample()
    {
        var json = ProtocolJson.Serialize(new OpenFolderCommand { Id = 1, Root = @"D:\code\game", Include = "", Skip = ".git node_modules" });
        Assert.Equal("{\"id\":1,\"cmd\":\"open_folder\",\"root\":\"D:\\\\code\\\\game\",\"include\":\"\",\"skip\":\".git node_modules\"}", json);
    }

    [Fact]
    public void Search_matches_sample()
    {
        var json = ProtocolJson.Serialize(new SearchCommand { Id = 2, Root = @"D:\code\game", Query = "Player", Skip = ".git node_modules" });
        Assert.Equal("{\"id\":2,\"cmd\":\"search\",\"root\":\"D:\\\\code\\\\game\",\"query\":\"Player\",\"case\":false,\"word\":false,\"regex\":false,\"include\":\"\",\"skip\":\".git node_modules\",\"max_per_file\":1000,\"max_total\":50000}", json);
    }

    [Fact]
    public void Search_flags_and_limits_are_serialized()
    {
        var json = ProtocolJson.Serialize(new SearchCommand { Id = 9, Root = "/r", Query = "a.b", Case = true, Word = true, Regex = true, Include = "cs,json", MaxPerFile = 5, MaxTotal = 10 });
        Assert.Contains("\"case\":true,\"word\":true,\"regex\":true,\"include\":\"cs,json\"", json);
        Assert.Contains("\"max_per_file\":5,\"max_total\":10", json);
    }

    [Fact] public void Cancel_matches_sample() =>
        Assert.Equal("{\"id\":3,\"cmd\":\"cancel\",\"target\":2}", ProtocolJson.Serialize(new CancelCommand { Id = 3, Target = 2 }));

    [Fact] public void Status_matches_sample() =>
        Assert.Equal("{\"id\":4,\"cmd\":\"status\"}", ProtocolJson.Serialize(new StatusCommand { Id = 4 }));

    [Fact]
    public void Configure_matches_sample_plus_preload_and_persist()
    {
        var json = ProtocolJson.Serialize(new ConfigureCommand { Id = 5 });
        Assert.Equal("{\"id\":5,\"cmd\":\"configure\",\"cache_enabled\":true,\"cache_dir\":null,\"disk_limit_mb\":1024,\"memory_limit_mb\":2048,\"threads\":0,\"zstd_level\":3,\"preload\":true,\"persist\":true}", json);
    }

    [Fact]
    public void Configure_writes_custom_values()
    {
        var json = ProtocolJson.Serialize(new ConfigureCommand
        {
            Id = 5, CacheEnabled = false, CacheDir = @"D:\c", DiskLimitMb = 64, MemoryLimitMb = 512, Threads = 4, ZstdLevel = 9, Preload = false, Persist = false,
        });
        Assert.Contains("\"cache_enabled\":false,\"cache_dir\":\"D:\\\\c\"", json);
        Assert.Contains("\"threads\":4,\"zstd_level\":9,\"preload\":false,\"persist\":false", json);
    }

    [Fact] public void ClearCache_matches_sample() =>
        Assert.Equal("{\"id\":6,\"cmd\":\"clear_cache\"}", ProtocolJson.Serialize(new ClearCacheCommand { Id = 6 }));

    [Fact] public void Shutdown_matches_sample() =>
        Assert.Equal("{\"id\":7,\"cmd\":\"shutdown\"}", ProtocolJson.Serialize(new ShutdownCommand { Id = 7 }));

    [Fact]
    public void Non_ascii_and_markup_characters_stay_readable()
    {
        var json = ProtocolJson.Serialize(new SearchCommand { Id = 1, Root = "r", Query = "<b>é&\"x\"" });
        Assert.Contains("\"query\":\"<b>é&\\\"x\\\"\"", json);
    }

    [Fact]
    public void Files_event_matches_sample()
    {
        const string line = "{\"id\":2,\"ev\":\"files\",\"files\":[{\"path\":\"D:\\\\code\\\\game\\\\Player.cs\",\"matches\":3,\"truncated\":false,\"hits\":[{\"line\":12,\"col\":7,\"text\":\"class Player : MonoBehaviour\",\"spans\":[[6,12]]}]}]}";
        var ev = Assert.IsType<FilesEvent>(ProtocolJson.ParseEvent(line));
        Assert.Equal(2, ev.Id);
        var f = Assert.Single(ev.Files);
        Assert.Equal(@"D:\code\game\Player.cs", f.Path);
        Assert.Equal(3, f.Matches);
        Assert.False(f.Truncated);
        var hit = Assert.Single(f.Hits);
        Assert.Equal(12, hit.Line);
        Assert.Equal(7, hit.Col);
        Assert.Equal("class Player : MonoBehaviour", hit.Text);
        Assert.Equal(new[] { 6, 12 }, Assert.Single(hit.Spans));
        Assert.False(ev.IsTerminal);
    }

    [Fact]
    public void Done_event_matches_sample()
    {
        const string line = "{\"id\":2,\"ev\":\"done\",\"files\":41,\"matches\":120,\"lines_sent\":120,\"elapsed_ms\":8.4,\"plan\":\"index\",\"candidates\":57,\"total_chunks\":9120,\"cancelled\":false}";
        var d = Assert.IsType<DoneEvent>(ProtocolJson.ParseEvent(line));
        Assert.Equal((2, 41L, 120L, 120L), (d.Id, d.Files, d.Matches, d.LinesSent));
        Assert.Equal(8.4, d.ElapsedMs);
        Assert.Equal("index", d.Plan);
        Assert.Equal((57L, 9120L, false), (d.Candidates, d.TotalChunks, d.Cancelled));
        Assert.True(d.IsTerminal);
    }

    [Fact]
    public void Error_event_matches_sample()
    {
        var e = Assert.IsType<ErrorEvent>(ProtocolJson.ParseEvent("{\"id\":2,\"ev\":\"error\",\"message\":\"invalid regex: unclosed group\",\"kind\":\"query\"}"));
        Assert.Equal("invalid regex: unclosed group", e.Message);
        Assert.Equal("query", e.Kind);
        Assert.True(e.IsTerminal);
    }

    [Fact]
    public void IndexProgress_event_matches_sample()
    {
        var e = Assert.IsType<IndexProgressEvent>(ProtocolJson.ParseEvent("{\"id\":1,\"ev\":\"index_progress\",\"root\":\"D:\\\\code\\\\game\",\"files_done\":1200,\"files_total\":5000}"));
        Assert.Equal(@"D:\code\game", e.Root);
        Assert.Equal((1200L, 5000L), (e.FilesDone, e.FilesTotal));
        Assert.False(e.IsTerminal);
    }

    [Fact]
    public void IndexReady_event_matches_sample()
    {
        var e = Assert.IsType<IndexReadyEvent>(ProtocolJson.ParseEvent("{\"id\":1,\"ev\":\"index_ready\",\"root\":\"D:\\\\code\\\\game\",\"files\":5000,\"raw_bytes\":104857600,\"disk_bytes\":20971520,\"tokens\":81234,\"chunks\":9120,\"elapsed_ms\":2100}"));
        Assert.Equal((5000L, 104857600L, 20971520L), (e.Files, e.RawBytes, e.DiskBytes));
        Assert.Equal((81234L, 9120L, 2100.0), (e.Tokens, e.Chunks, e.ElapsedMs));
        Assert.True(e.IsTerminal);
    }

    [Fact]
    public void Status_event_matches_sample()
    {
        var e = Assert.IsType<StatusEvent>(ProtocolJson.ParseEvent("{\"id\":4,\"ev\":\"status\",\"root\":\"D:\\\\code\\\\game\",\"indexed\":true,\"files\":5000,\"raw_bytes\":104857600,\"disk_bytes\":20971520,\"memory_bytes\":31457280,\"disk_usage_bytes\":40000000,\"building\":false}"));
        Assert.True(e.Indexed);
        Assert.Equal((31457280L, 40000000L), (e.MemoryBytes, e.DiskUsageBytes));
        Assert.False(e.Building);
        Assert.Equal(@"D:\code\game", e.Root);
    }

    [Fact]
    public void Ok_event_matches_sample()
    {
        var e = Assert.IsType<OkEvent>(ProtocolJson.ParseEvent("{\"id\":6,\"ev\":\"ok\"}"));
        Assert.Equal(6, e.Id);
        Assert.True(e.IsTerminal);
    }

    [Fact]
    public void Unsolicited_event_has_null_id()
    {
        var e = ProtocolJson.ParseEvent("{\"id\":null,\"ev\":\"index_progress\",\"root\":\"r\",\"files_done\":1,\"files_total\":2}");
        Assert.NotNull(e);
        Assert.Null(e!.Id);
    }

    [Fact]
    public void Event_with_ev_before_id_is_parsed()
    {
        var e = ProtocolJson.ParseEvent("{\"ev\":\"ok\",\"id\":8}");
        Assert.Equal(8, Assert.IsType<OkEvent>(e).Id);
    }

    [Fact]
    public void Unknown_event_is_kept_for_forward_compatibility()
    {
        var e = Assert.IsType<UnknownEvent>(ProtocolJson.ParseEvent("{\"id\":3,\"ev\":\"telemetry\",\"x\":{\"a\":[1,2,3]}}"));
        Assert.Equal("telemetry", e.Ev);
        Assert.Equal(3, e.Id);
    }

    [Fact]
    public void Unknown_properties_are_ignored()
    {
        var e = Assert.IsType<DoneEvent>(ProtocolJson.ParseEvent("{\"id\":1,\"ev\":\"done\",\"files\":1,\"matches\":2,\"future\":{\"k\":1},\"lines_sent\":2,\"elapsed_ms\":1,\"plan\":\"scan\",\"candidates\":0,\"total_chunks\":0,\"cancelled\":true}"));
        Assert.True(e.Cancelled);
        Assert.Equal("scan", e.Plan);
    }

    [Fact]
    public void Missing_fields_get_defaults()
    {
        var e = Assert.IsType<DoneEvent>(ProtocolJson.ParseEvent("{\"id\":1,\"ev\":\"done\"}"));
        Assert.Equal(0, e.Matches);
        Assert.Equal("", e.Plan);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("{\"id\":1}")]
    [InlineData("{\"id\":1,\"ev\":\"files\",\"files\":")]
    [InlineData("{\"id\":\"x\",\"ev\":\"ok\"}")]
    public void Malformed_lines_yield_null(string line) => Assert.Null(ProtocolJson.ParseEvent(line));

    [Fact]
    public void Utf16_spans_and_unicode_text_round_trip()
    {
        const string line = "{\"id\":2,\"ev\":\"files\",\"files\":[{\"path\":\"a.txt\",\"matches\":1,\"truncated\":true,\"hits\":[{\"line\":1,\"col\":3,\"text\":\"\\ud83d\\ude00 x é\",\"spans\":[[3,4],[5,6]]}]}]}";
        var ev = Assert.IsType<FilesEvent>(ProtocolJson.ParseEvent(line));
        var hit = ev.Files[0].Hits[0];
        Assert.Equal("😀 x é", hit.Text);
        Assert.True(ev.Files[0].Truncated);
        Assert.Equal(2, hit.Spans.Length);
        Assert.Equal('x', hit.Text[hit.Spans[0][0]]);
    }

    [Fact]
    public void Large_files_event_parses()
    {
        var files = string.Join(",", Enumerable.Range(0, 500).Select(i =>
            $"{{\"path\":\"f{i}.cs\",\"matches\":1,\"truncated\":false,\"hits\":[{{\"line\":{i + 1},\"col\":1,\"text\":\"abc\",\"spans\":[[0,3]]}}]}}"));
        var ev = Assert.IsType<FilesEvent>(ProtocolJson.ParseEvent("{\"id\":1,\"ev\":\"files\",\"files\":[" + files + "]}"));
        Assert.Equal(500, ev.Files.Count);
        Assert.Equal("f499.cs", ev.Files[^1].Path);
    }

    [Fact]
    public void Command_names_are_exposed()
    {
        Assert.Equal("search", new SearchCommand().Name);
        Assert.Equal("open_folder", new OpenFolderCommand().Name);
        Assert.Equal("configure", new ConfigureCommand().Name);
    }
}
