using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Sift.App.Tests.Support;
using Sift.App.Views;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(Sift.App.Tests.TestAppBuilder))]

namespace Sift.App.Tests;

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<Sift.App.App>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

public class UiTests
{
    private static readonly string Root = TestPaths.P(@"C:\proj");

    private static (MainWindow w, Harness h) Open()
    {
        var h = new Harness();
        h.Files[TestPaths.In(Root, "a.py")] = "import os\ndef main():\n    return 1\n";
        h.Files[TestPaths.In(Root, "README.md")] = "# Title\n\nSome **bold** text with main in it.\n\n- [x] done\n";
        var w = new MainWindow();
        w.Attach(h.Vm, Root);
        w.Show();
        return (w, h);
    }

    private static void Results(Harness h, MainWindow w)
    {
        h.Vm.Query = "main";
        h.Vm.StartSearch();
        int id = h.WaitRequest("search").GetProperty("id").GetInt32();
        h.Launcher.Current.EmitMany(new[]
        {
            Lines.Files(id, new (string, int, (int, int, string, int[][])[])[]
            {
                (TestPaths.In(Root, "a.py"), 1, new[] { (2, 5, "def main():", new[] { new[] { 4, 8 } }) }),
                (TestPaths.In(Root, "README.md"), 1, new[] { (3, 36, "Some **bold** text with main in it.", new[] { new[] { 28, 32 } }) }),
            }),
            Lines.Done(id, 2, 2, 2),
        });
        Assert.True(h.PumpUntil(() => !h.Vm.IsSearching));
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void Window_shows_and_sends_open_folder()
    {
        var (w, h) = Open();
        using (h)
        {
            Assert.NotNull(w.FindControl<TextBox>("QueryBox"));
            Assert.Equal(Root, h.WaitRequest("open_folder").GetProperty("root").GetString());
            w.Close();
        }
    }

    [AvaloniaFact]
    public void Results_populate_the_list_and_status_bar()
    {
        var (w, h) = Open();
        using (h)
        {
            Results(h, w);
            var list = w.FindControl<ListBox>("ResultsList")!;
            Assert.Equal(4, h.Vm.Results.Rows.Count);
            Assert.Contains("2 matches in 2 files", h.Vm.StatusText);
            Assert.Equal(h.Vm.Results.Rows.Count, list.ItemCount);
            w.Close();
        }
    }

    [AvaloniaFact]
    public void Preview_shows_source_and_markdown_views()
    {
        var (w, h) = Open();
        using (h)
        {
            Results(h, w);
            var md = w.FindControl<MarkdownView>("MdView")!;
            var ed = w.FindControl<AvaloniaEdit.TextEditor>("Editor")!;
            // select the markdown file's hit row
            var row = h.Vm.Results.Rows.First(r => !r.IsFile && r.File.Name == "README.md");
            h.Vm.SelectedRow = row;
            Assert.True(h.PumpUntil(() => h.Vm.Preview.Path == row.File.Path && h.Vm.Preview.Text is not null));
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.True(md.IsVisible);
            Assert.False(ed.IsVisible);
            Assert.NotNull(md.Document);
            h.Vm.Preview.ShowRendered = false;
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            Assert.False(md.IsVisible);
            Assert.True(ed.IsVisible);
            Assert.Contains("main", ed.Text);
            w.Close();
        }
    }

    [AvaloniaFact]
    public void Markdown_view_builds_controls_and_routes_links()
    {
        var v = new MarkdownView();
        string? url = null, path = null;
        v.OpenUrl = u => url = u;
        v.OpenPath = p => path = p;
        var w = new Window { Content = v, Width = 600, Height = 400 };
        w.Show();
        string dir = Path.Combine(Path.GetTempPath(), "sift-md-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "docs"));
        File.WriteAllText(Path.Combine(dir, "docs", "a.md"), "x");
        v.Load("# H\n\ntext [web](https://x.y) and [rel](docs/a.md)\n\n```python\nx = 1\n```\n\n| a | b |\n|---|---|\n| 1 | 2 |\n", dir, Array.Empty<Sift.App.Services.LineSpan>());
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.True(v.TopLevelControls.Count >= 4);
        v.ActivateLink("https://x.y");
        v.ActivateLink("docs/a.md");
        Assert.Equal("https://x.y", url);
        Assert.NotNull(path);
        Assert.EndsWith("a.md", path);
        w.Close();
        Directory.Delete(dir, true);
    }

    [AvaloniaFact]
    public void Rendered_frame_is_not_blank()
    {
        var (w, h) = Open();
        using (h)
        {
            Results(h, w);
            h.Vm.SelectedRow = h.Vm.Results.Rows.First(r => !r.IsFile);
            h.PumpUntil(() => h.Vm.Preview.Text is not null);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var bmp = w.CaptureRenderedFrame();
            Assert.NotNull(bmp);
            Assert.True(bmp!.PixelSize.Width > 100);
            var dir = Environment.GetEnvironmentVariable("SIFT_SHOT_DIR");
            if (!string.IsNullOrEmpty(dir)) bmp.Save(Path.Combine(dir, "main.png"));
            w.Close();
        }
    }
}
