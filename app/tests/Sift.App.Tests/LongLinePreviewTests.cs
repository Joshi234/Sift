using System.Diagnostics;
using System.Text;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Sift.App.Highlighting;
using Sift.App.Tests.Support;
using Sift.App.Views;
using Xunit;

namespace Sift.App.Tests;

/// <summary>
/// Regression: selecting a result in a minified (one-line) JSON file froze the UI, because coloring
/// a line in the editor gets much slower as the line grows (200 KB took ~13 s).
/// </summary>
public class LongLinePreviewTests
{
    private static string MinifiedJson(int approxBytes)
    {
        var sb = new StringBuilder("[");
        int i = 0;
        while (sb.Length < approxBytes) { sb.Append($"{{\"id\":{i},\"name\":\"item {i}\",\"ok\":true}},"); i++; }
        sb.Append("{}]");
        return sb.ToString();
    }

    [Fact]
    public void Long_lines_are_only_tokenized_up_to_the_limit()
    {
        string line = MinifiedJson(LineStates.MaxTokenizedChars * 5);
        var states = new LineStates(Languages.Json, 1, _ => line);
        var toks = states.TokenizeLine(0);
        Assert.NotEmpty(toks);
        Assert.All(toks, t => Assert.True(t.End <= LineStates.MaxTokenizedChars));
    }

    [Fact]
    public void Short_lines_are_tokenized_completely()
    {
        string line = MinifiedJson(LineStates.MaxTokenizedChars / 2);
        var toks = new LineStates(Languages.Json, 1, _ => line).TokenizeLine(0);
        Assert.Equal(LineStates.TokenizeAll(Languages.Json, line)[0].Count, toks.Count);
    }

    [AvaloniaFact]
    public void Selecting_a_hit_in_a_minified_json_file_does_not_freeze()
    {
        string root = TestPaths.P(@"C:\proj");
        string path = TestPaths.In(root, "data.json");
        var h = new Harness();
        h.Files[path] = MinifiedJson(1_000_000);
        var w = new MainWindow();
        w.Attach(h.Vm, root);
        w.Show();
        using (h)
        {
            h.Vm.Query = "item";
            h.Vm.StartSearch();
            int id = h.WaitRequest("search").GetProperty("id").GetInt32();
            h.Launcher.Current.EmitMany(new[]
            {
                Lines.Files(id, new (string, int, (int, int, string, int[][])[])[]
                {
                    (path, 1, new[] { (1, 18, "[{\"id\":0,\"name\":\"item 0\"", new[] { new[] { 17, 21 } }) }),
                }),
                Lines.Done(id, 1, 1, 1),
            });
            Assert.True(h.PumpUntil(() => !h.Vm.IsSearching));
            var sw = Stopwatch.StartNew();
            h.Vm.SelectedRow = h.Vm.Results.Rows.First(r => !r.IsFile);
            Assert.True(h.PumpUntil(() => h.Vm.Preview.Path == path && h.Vm.Preview.Text is not null, 30000));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            w.CaptureRenderedFrame();
            // Unbounded coloring took well over a minute at this size; generous bound for slow CI.
            Assert.True(sw.ElapsedMilliseconds < 10_000, $"preview took {sw.ElapsedMilliseconds} ms");
            w.Close();
        }
    }
}
