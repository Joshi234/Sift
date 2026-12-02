using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Sift.App.Engine;
using Sift.App.Models;
using Sift.App.Protocol;
using Sift.App.Services;

namespace Sift.App.ViewModels;

/// <summary>Everything the main window does, independent of Avalonia (the view only binds and forwards input).</summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    public const string AppName = "Sift";
    /// <summary>Batches of engine results reach the UI at most this often.</summary>
    public static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(30);
    public const string DefaultPlaceholder = "Pick a folder, type what you're looking for, press Enter.";

    private readonly EngineClient _engine;
    private readonly IUiScheduler _ui;
    private readonly IShell _shell;
    private readonly IClipboardService _clipboard;
    private readonly SettingsStore? _store;
    private readonly Func<string, PreviewText> _readFile;
    private readonly Func<string, bool> _dirExists;

    private readonly ConcurrentQueue<(int Search, EngineEvent Event)> _inbox = new();
    private int _flushScheduled;
    private long _lastFlushTicks;

    private int _activeSearch;          // request id of the running search (0 = none)
    private int _searchSerial;          // bumped for every started search; stale events carry an older id
    private bool _cancelRequested;
    private int _openFolderRequest;
    private string? _openKey;
    private string? _openedRoot;
    private int _previewToken;
    private AppSettings _settings = new();
    private bool _suppressFolderCommit;
    private Stopwatch? _searchWatch;

    public MainViewModel(EngineClient engine, IUiScheduler ui, IShell shell, IClipboardService clipboard,
        IPlatform platform, SettingsStore? store = null, Func<string, PreviewText>? readFile = null,
        Func<string, bool>? dirExists = null)
    {
        _engine = engine;
        _ui = ui;
        _shell = shell;
        _clipboard = clipboard;
        _store = store;
        _readFile = readFile ?? FileText.Read;
        _dirExists = dirExists ?? Directory.Exists;

        Editors = new ObservableCollection<EditorInfo>(EditorCatalog.Detect(platform));
        _selectedEditor = Editors[0];
        Results = new ResultsModel();
        Preview = new PreviewViewModel();

        _engine.Unsolicited += OnUnsolicited;
        _engine.Restarted += OnEngineRestarted;
    }

    // ------------------------------------------------------------------ state

    public ResultsModel Results { get; }
    public PreviewViewModel Preview { get; }
    public ObservableCollection<EditorInfo> Editors { get; }
    public CacheSettings Cache => _settings.Cache;
    public AppSettings Settings => _settings;

    [ObservableProperty] private string _query = "";
    [ObservableProperty] private string _folder = "";
    [ObservableProperty] private string _include = "";
    [ObservableProperty] private string _skip = AppSettings.DefaultSkip;
    [ObservableProperty] private bool _matchCase;
    [ObservableProperty] private bool _wholeWord;
    [ObservableProperty] private bool _regex;

    [ObservableProperty] private bool _isSearching;
    [ObservableProperty] private bool _queryInvalid;
    [ObservableProperty] private string? _queryError;
    [ObservableProperty] private bool _folderInvalid;

    [ObservableProperty] private string _summary = "Results";
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _timingText = "";
    [ObservableProperty] private string _cacheText = "";
    [ObservableProperty] private string _placeholder = DefaultPlaceholder;
    [ObservableProperty] private string _windowTitle = AppName;

    [ObservableProperty] private ResultRow? _selectedRow;
    [ObservableProperty] private EditorInfo _selectedEditor;
    [ObservableProperty] private bool _markdownRendered = true;

    public string OpenButtonText => SelectedEditor.OpenButtonText;
    public bool HasSelection => SelectedRow is not null;
    public string GoButtonText => IsSearching ? "Stop" : "Search";

    /// <summary>The view should move keyboard focus (parameter: "query" or "folder").</summary>
    public event Action<string>? FocusRequested;
    /// <summary>The settings dialog was requested (Ctrl+, / gear button).</summary>
    public event Action? SettingsRequested;
    /// <summary>The set of rows was replaced by something other than an append (view re-applies selection).</summary>
    public event Action? SelectionChangedByCode;

    // ------------------------------------------------------------------ property hooks

    partial void OnQueryChanged(string value)
    {
        if (QueryInvalid) { QueryInvalid = false; QueryError = null; }
    }

    partial void OnFolderChanged(string value)
    {
        if (FolderInvalid) FolderInvalid = false;
        UpdateTitle();
    }

    partial void OnIsSearchingChanged(bool value) => OnPropertyChanged(nameof(GoButtonText));

    partial void OnSelectedEditorChanged(EditorInfo value) => OnPropertyChanged(nameof(OpenButtonText));

    partial void OnMarkdownRenderedChanged(bool value) => Preview.ShowRendered = value;

    partial void OnSelectedRowChanged(ResultRow? value)
    {
        OnPropertyChanged(nameof(HasSelection));
        _ = ShowPreviewAsync(value);
    }

    private void UpdateTitle()
    {
        string p = Folder.Trim().TrimEnd('\\', '/');
        string name = Path.GetFileName(p);
        if (string.IsNullOrEmpty(name)) name = p;
        WindowTitle = name.Length > 0 ? $"{name} – {AppName}" : AppName;
    }

    // ------------------------------------------------------------------ startup / shutdown

    /// <summary>Apply persisted settings, start configuring the engine and open the initial folder.</summary>
    public void Initialize(string? initialFolder = null)
    {
        _settings = _store?.Load() ?? new AppSettings();
        Folder = initialFolder ?? _settings.Folder;
        Include = _settings.Include;
        Skip = _settings.Skip;
        MatchCase = _settings.MatchCase;
        WholeWord = _settings.WholeWord;
        Regex = _settings.Regex;
        MarkdownRendered = _settings.MarkdownRendered;
        SelectedEditor = Editors.FirstOrDefault(e => e.Label == _settings.Editor) ?? Editors[0];
        SendConfigure();
        CommitFolder();
    }

    /// <summary>Remember window geometry etc. and write settings.json.</summary>
    public AppSettings BuildSettings(AppSettings? windowState = null)
    {
        var w = windowState ?? _settings;
        return _settings = _settings with
        {
            Folder = Folder, Include = Include, Skip = Skip,
            MatchCase = MatchCase, WholeWord = WholeWord, Regex = Regex,
            MarkdownRendered = MarkdownRendered, Editor = SelectedEditor.Label,
            WindowWidth = w.WindowWidth, WindowHeight = w.WindowHeight, WindowX = w.WindowX, WindowY = w.WindowY,
            Maximized = w.Maximized, SplitRatio = w.SplitRatio,
        };
    }

    public void SaveSettings(AppSettings? windowState = null) => _store?.Save(BuildSettings(windowState));

    public void Shutdown(AppSettings? windowState = null)
    {
        SaveSettings(windowState);
        try { _engine.Shutdown(TimeSpan.FromMilliseconds(30)); } catch { /* process already gone */ }
    }

    public void Dispose()
    {
        _engine.Unsolicited -= OnUnsolicited;
        _engine.Restarted -= OnEngineRestarted;
    }

    // ------------------------------------------------------------------ engine plumbing

    public static ConfigureCommand ToConfigure(CacheSettings c) => new()
    {
        CacheEnabled = c.Enabled, CacheDir = c.CacheDir, DiskLimitMb = c.DiskMb, MemoryLimitMb = c.MemoryMb,
        Threads = c.Workers, ZstdLevel = c.Level, Preload = c.Preload, Persist = c.Persist,
    };

    private bool TrySend(Func<int, EngineCommand> build, EngineEventHandler? handler, out int id)
    {
        id = 0;
        try
        {
            id = _engine.Send(build, handler);
            return true;
        }
        catch (EngineNotFoundException e)
        {
            StatusText = e.Message + " Build it with `cargo build --release` in rust/.";
            CacheText = "Search engine not found";
            return false;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ObjectDisposedException
                                      or System.ComponentModel.Win32Exception)
        {
            StatusText = "Couldn't talk to the search engine: " + e.Message;
            return false;
        }
    }

    private void SendConfigure() => TrySend(id => ToConfigure(_settings.Cache) with { Id = id }, null, out _);

    private void OnEngineRestarted()
    {
        _ui.Post(() =>
        {
            SendConfigure();
            _openKey = null;
            CommitFolder(force: true);
        });
    }

    // ------------------------------------------------------------------ folder / index

    public string? ResolvedFolder()
    {
        string f = Environment.ExpandEnvironmentVariables(Folder.Trim().Trim('"'));
        if (f.StartsWith("~", StringComparison.Ordinal))
            f = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), f.TrimStart('~', '/', '\\'));
        return f.Length > 0 && _dirExists(f) ? Path.GetFullPath(f) : null;
    }

    /// <summary>
    /// The folder (or the Files / Skip filters) is final: typed + Enter, focus lost, browsed, dropped or given
    /// on the command line. Tells the engine right away so it loads that folder's cache into memory
    /// while the user is still typing the query.
    /// </summary>
    public void CommitFolder(bool force = false)
    {
        if (_suppressFolderCommit) return;
        var root = ResolvedFolder();
        var cache = _settings.Cache;
        if (root is null || !cache.Enabled || !cache.Preload)
        {
            if (root is null || !cache.Enabled || !cache.Preload) CacheText = "";
            return;
        }
        if (FolderRules.IsBroad(root))
        {
            CacheText = "Not preloaded: too broad a folder – searches read from disk";
            _openKey = null;
            return;
        }
        string key = string.Join('\u0001', root, Include.Trim(), NormalizeSkip(Skip));
        if (!force && key == _openKey) return;
        _openKey = key;
        _openedRoot = root;
        if (_openFolderRequest != 0) _engine.Forget(_openFolderRequest);
        CacheText = "Indexing…";
        if (TrySend(id => new OpenFolderCommand { Id = id, Root = root, Include = Include.Trim(), Skip = Skip.Trim() }, OnIndexEvent, out int rid))
            _openFolderRequest = rid;
    }

    private static string NormalizeSkip(string s) =>
        string.Join(' ', s.Split(new[] { ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.ToLowerInvariant()).Order());

    private void OnIndexEvent(EngineEvent ev) => _ui.Post(() => ApplyIndexEvent(ev));

    private void OnUnsolicited(EngineEvent ev)
    {
        if (ev is IndexProgressEvent or IndexReadyEvent) _ui.Post(() => ApplyIndexEvent(ev));
    }

    private void ApplyIndexEvent(EngineEvent ev)
    {
        switch (ev)
        {
            case IndexProgressEvent p:
                if (!IsCurrentRoot(p.Root)) return;
                CacheText = p.FilesTotal > 0
                    ? $"Indexing… {Formatting.N(p.FilesDone)} / {Formatting.N(p.FilesTotal)} files"
                    : $"Indexing… {Formatting.N(p.FilesDone)} files";
                break;
            case IndexReadyEvent r:
                if (!IsCurrentRoot(r.Root)) return;
                CacheText = $"Indexed {Formatting.N(r.Files)} files · {Formatting.Size(r.RawBytes)} · {Formatting.Size(r.DiskBytes)} on disk";
                break;
            case ErrorEvent e:
                CacheText = e.Kind == "engine" ? "Search engine stopped" : "Index error: " + e.Message;
                break;
        }
    }

    private bool IsCurrentRoot(string root) =>
        string.IsNullOrEmpty(root) || _openedRoot is null ||
        string.Equals(root.TrimEnd('\\', '/'), _openedRoot.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ search

    [RelayCommand]
    public void StartSearch()
    {
        if (_activeSearch != 0) AbandonSearch();

        if (Query.Length == 0)
        {
            FocusRequested?.Invoke("query");
            return;
        }
        var root = ResolvedFolder();
        if (root is null)
        {
            FolderInvalid = true;
            StatusText = "That folder doesn't exist.";
            FocusRequested?.Invoke("folder");
            return;
        }
        FolderInvalid = false;
        QueryInvalid = false;
        QueryError = null;

        int serial = ++_searchSerial;
        _cancelRequested = false;
        Results.Reset(root);
        Placeholder = "";
        Preview.Clear();
        SelectedRow = null;
        IsSearching = true;
        Summary = "Searching…";
        StatusText = "Searching…";
        TimingText = "";
        _searchWatch = Stopwatch.StartNew();

        var cmd = new SearchCommand
        {
            Root = root, Query = Query, Case = MatchCase, Word = WholeWord, Regex = Regex,
            Include = Include.Trim(), Skip = Skip.Trim(),
        };
        if (!TrySend(id => cmd with { Id = id }, ev => OnSearchEvent(serial, ev), out int rid))
        {
            IsSearching = false;
            Summary = "Results";
            Placeholder = DefaultPlaceholder;
            return;
        }
        _activeSearch = rid;
        // The engine may have answered before we got here; its events carry the serial and wait in the inbox.
        // Searching the same folder again does not need open_folder, but make sure the engine knows the folder
        // if it was never opened (e.g. preload disabled).
    }

    /// <summary>Drop the running search locally (a new search implicitly cancels it in the engine).</summary>
    private void AbandonSearch()
    {
        _engine.Forget(_activeSearch);
        _activeSearch = 0;
        IsSearching = false;
    }

    [RelayCommand]
    public void SearchOrStop()
    {
        if (IsSearching) CancelSearch();
        else StartSearch();
    }

    /// <summary>Esc: stop a running search; with the query box focused and no search running, clear it.</summary>
    public void Escape(bool queryFocused = false)
    {
        if (IsSearching) CancelSearch();
        else if (queryFocused && Query.Length > 0) Query = "";
    }

    [RelayCommand]
    public void CancelSearch()
    {
        if (!IsSearching || _activeSearch == 0) return;
        _cancelRequested = true;
        StatusText = "Stopping…";
        try { _engine.Cancel(_activeSearch); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        // The engine confirms with a done event (cancelled = true); the handler stays registered until then.
    }

    private void OnSearchEvent(int serial, EngineEvent ev)
    {
        _inbox.Enqueue((serial, ev));
        ScheduleFlush();
    }

    private void ScheduleFlush()
    {
        if (Interlocked.CompareExchange(ref _flushScheduled, 1, 0) != 0) return;
        long since = Stopwatch.GetTimestamp() - Interlocked.Read(ref _lastFlushTicks);
        var elapsed = TimeSpan.FromSeconds((double)since / Stopwatch.Frequency);
        var delay = FlushInterval - elapsed;
        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
        _ui.PostDelayed(Flush, delay);
    }

    /// <summary>UI thread: apply every queued engine event; consecutive files events become one list update.</summary>
    internal void Flush()
    {
        Interlocked.Exchange(ref _flushScheduled, 0);
        Interlocked.Exchange(ref _lastFlushTicks, Stopwatch.GetTimestamp());
        List<FileHits>? pending = null;
        bool firstRows = Results.Files.Count == 0;
        void Publish()
        {
            if (pending is null || pending.Count == 0) return;
            Results.AddFiles(pending);
            pending = null;
        }

        while (_inbox.TryDequeue(out var item))
        {
            if (item.Search != _searchSerial) continue;
            switch (item.Event)
            {
                case FilesEvent f:
                    (pending ??= new()).AddRange(f.Files);
                    break;
                case DoneEvent d:
                    Publish();
                    FinishSearch(d);
                    break;
                case ErrorEvent e:
                    Publish();
                    FailSearch(e);
                    break;
            }
        }
        Publish();
        if (firstRows && Results.Files.Count > 0 && SelectedRow is null)
            SelectedRow = Results.FirstRow();
        if (IsSearching)
        {
            Summary = Results.Files.Count == 0 ? "Searching…" : Formatting.MatchSummary(Results.TotalMatches, Results.Files.Count);
            if (_searchWatch is not null) TimingText = $"{_searchWatch.Elapsed.TotalSeconds:0.0} s";
        }
    }

    private void FinishSearch(DoneEvent d)
    {
        _activeSearch = 0;
        IsSearching = false;
        TimingText = "";
        Results.SortByPath();
        if (SelectedRow is null || Results.IndexOf(SelectedRow) < 0) SelectedRow = Results.FirstRow();
        SelectionChangedByCode?.Invoke();

        long matches = d.Matches > 0 ? d.Matches : Results.TotalMatches;
        long files = d.Files > 0 ? d.Files : Results.Files.Count;
        Summary = files == 0 ? "No results" : Formatting.MatchSummary(matches, files);
        var parts = new List<string>();
        parts.Add(files == 0 ? "No matches" : Formatting.MatchSummary(matches, files));
        parts.Add(Formatting.Elapsed(d.ElapsedMs));
        if (!string.IsNullOrEmpty(d.Plan)) parts.Add(d.Plan);
        string text = string.Join(" · ", parts);
        if (d.Cancelled || _cancelRequested) text = "Stopped. " + text;
        if (d.LinesSent > 0 && d.LinesSent < d.Matches)
            text += $" · showing first {Formatting.N(d.LinesSent)} lines";
        StatusText = text;
        if (Results.Files.Count == 0) Placeholder = d.Cancelled || _cancelRequested ? "Stopped." : "No matches.";
    }

    private void FailSearch(ErrorEvent e)
    {
        _activeSearch = 0;
        IsSearching = false;
        TimingText = "";
        Summary = "Results";
        if (e.Kind == "query")
        {
            QueryInvalid = true;
            QueryError = e.Message;
            StatusText = e.Message;
            Placeholder = DefaultPlaceholder;
        }
        else if (e.Kind == "engine")
        {
            StatusText = e.Message + " It restarts with the next search.";
            Placeholder = DefaultPlaceholder;
        }
        else
        {
            StatusText = "Search failed: " + e.Message;
            Placeholder = DefaultPlaceholder;
        }
        SelectionChangedByCode?.Invoke();
    }

    // ------------------------------------------------------------------ results navigation

    [RelayCommand] public void StepNext() => Step(1);
    [RelayCommand] public void StepPrevious() => Step(-1);

    /// <summary>F8 / Shift+F8: next / previous matching line across files.</summary>
    public void Step(int direction)
    {
        if (Results.Files.Count == 0) return;
        var row = Results.Step(SelectedRow, direction);
        if (row is null) return;
        SelectionChangedByCode?.Invoke();
        SelectedRow = row;
    }

    [RelayCommand] public void ExpandAll() { Results.SetAllExpanded(true); SelectionChangedByCode?.Invoke(); }
    [RelayCommand] public void CollapseAll()
    {
        Results.SetAllExpanded(false);
        // Keep the selection on something visible: the header of the selected file.
        if (SelectedRow is { IsFile: false } r) SelectedRow = r.File.HeaderRow;
        SelectionChangedByCode?.Invoke();
    }

    /// <summary>Double-click on a file header toggles it; on a hit it opens the editor.</summary>
    public void ActivateRow(ResultRow row)
    {
        if (row.IsFile) { Results.ToggleExpanded(row.File); SelectionChangedByCode?.Invoke(); }
        else OpenRow(row);
    }

    // ------------------------------------------------------------------ preview

    private async Task ShowPreviewAsync(ResultRow? row)
    {
        int token = ++_previewToken;
        if (row is null)
        {
            if (Preview.Path is not null) Preview.Clear();
            return;
        }
        var file = row.File;
        string path = file.Path;
        string header = file.RelativeName;
        if (Preview.Path == path && Preview.HasDocument)
        {
            Preview.SetTarget(header, row.EffectiveHit);
            return;
        }
        var loaded = await Task.Run(() => _readFile(path)).ConfigureAwait(false);
        _ui.Post(() =>
        {
            if (token != _previewToken) return;
            if (loaded.Text is null) Preview.SetMessage(path, header, loaded.Error);
            else
            {
                Preview.SetDocument(path, loaded.Text, file);
                Preview.SetTarget(header, row.EffectiveHit);
            }
        });
    }

    // ------------------------------------------------------------------ opening / copying

    [RelayCommand] public void OpenSelected() { if (SelectedRow is { } r) OpenRow(r); }

    public void OpenRow(ResultRow row)
    {
        var hit = row.EffectiveHit;
        int line = hit?.Line ?? 1, col = hit?.Col ?? 1;
        var editor = SelectedEditor;
        try
        {
            var cmd = EditorCatalog.BuildCommand(editor, row.File.Path, line, col);
            if (cmd is null) _shell.OpenWithSystem(row.File.Path);
            else _shell.Run(cmd);
            StatusText = editor.IsSystemDefault ? "Opened" : $"Opened in {editor.Label}";
        }
        catch (Exception e)
        {
            StatusText = $"Couldn't open: {e.Message}";
        }
    }

    public void OpenWithDefaultApp(ResultRow row)
    {
        try { _shell.OpenWithSystem(row.File.Path); }
        catch (Exception e) { StatusText = $"Couldn't open: {e.Message}"; }
    }

    public void Reveal(ResultRow row)
    {
        try { _shell.RevealInFolder(row.File.Path); }
        catch (Exception e) { StatusText = $"Couldn't open: {e.Message}"; }
    }

    [RelayCommand] public void RevealSelected() { if (SelectedRow is { } r) Reveal(r); }

    public Task CopyFullPath(ResultRow row) => _clipboard.SetTextAsync(row.File.Path);
    public Task CopyRelativePath(ResultRow row) => _clipboard.SetTextAsync(row.File.RelativeName);
    public Task CopyPathLine(ResultRow row) =>
        row.Hit is { } h ? _clipboard.SetTextAsync($"{row.File.Path}:{h.Line}") : Task.CompletedTask;
    public Task CopyLine(ResultRow row) =>
        row.Hit is { } h ? _clipboard.SetTextAsync(h.Text) : Task.CompletedTask;

    public void ChooseEditor(EditorInfo editor) => SelectedEditor = editor;

    // ------------------------------------------------------------------ toggles / focus / settings

    [RelayCommand] public void ToggleCase() => MatchCase = !MatchCase;
    [RelayCommand] public void ToggleWholeWord() => WholeWord = !WholeWord;
    [RelayCommand] public void ToggleRegex() => Regex = !Regex;
    [RelayCommand] public void FocusQuery() => FocusRequested?.Invoke("query");
    [RelayCommand] public void FocusFolder() => FocusRequested?.Invoke("folder");
    [RelayCommand] public void OpenSettings() => SettingsRequested?.Invoke();

    /// <summary>Set the folder from browse / drag and drop / command line: commits it at once.</summary>
    public void SetFolder(string path)
    {
        _suppressFolderCommit = true;
        Folder = path;
        _suppressFolderCommit = false;
        CommitFolder();
        FocusRequested?.Invoke("query");
    }

    /// <summary>Apply and persist the settings dialog result: configure the engine and reload the folder.</summary>
    public void ApplyCacheSettings(CacheSettings cache)
    {
        _settings = _settings with { Cache = SettingsStore.Normalize(cache) };
        SaveSettings();
        SendConfigure();
        CommitFolder(force: true);
    }

    public Task<EngineEvent> RequestStatusAsync() => _engine.RequestAsync(id => new StatusCommand { Id = id });

    public Task<EngineEvent> ClearCacheAsync() => _engine.RequestAsync(id => new ClearCacheCommand { Id = id });
}
