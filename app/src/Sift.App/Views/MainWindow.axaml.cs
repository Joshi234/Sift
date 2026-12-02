using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Sift.App.Models;
using Sift.App.ViewModels;

namespace Sift.App.Views;

public partial class MainWindow : Window
{
    private MainViewModel? _vm;
    private PreviewController? _preview;
    private bool _syncing;
    private double _splitRatio = 0.4;

    public MainWindow()
    {
        InitializeComponent();
    }

    public MainViewModel? ViewModel => _vm;
    public PreviewController? Preview => _preview;

    /// <summary>Wire the view model, restore the saved window layout and open the initial folder.</summary>
    public void Attach(MainViewModel vm, string? initialFolder)
    {
        _vm = vm;
        DataContext = vm;
        vm.Initialize(initialFolder);
        RestoreLayout(vm.Settings);

        _preview = new PreviewController(Editor, MdView, MessagePane, MessageText, vm.Preview, new SystemShell());

        vm.FocusRequested += OnFocusRequested;
        vm.SettingsRequested += () => _ = OpenSettingsAsync();
        vm.SelectionChangedByCode += () => Dispatcher.UIThread.Post(ApplySelection, DispatcherPriority.Background);
        vm.PropertyChanged += OnVmPropertyChanged;
        vm.Results.Rows.CollectionChanged += OnRowsChanged;

        WireInput();
        BuildEditorMenu();
        Opened += (_, _) => { QueryBox.Focus(); QueryBox.SelectAll(); };
        Closing += OnClosing;
    }

    // ------------------------------------------------------------------ layout persistence

    private void RestoreLayout(AppSettings s)
    {
        Width = s.WindowWidth;
        Height = s.WindowHeight;
        if (s.WindowX is { } x && s.WindowY is { } y)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint((int)x, (int)y);
        }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (s.Maximized) WindowState = WindowState.Maximized;
        _splitRatio = s.SplitRatio;
        SetSplit(_splitRatio);
    }

    private void SetSplit(double ratio)
    {
        ratio = Math.Clamp(ratio, 0.1, 0.9);
        PanelGrid.ColumnDefinitions[0].Width = new GridLength(ratio * 10, GridUnitType.Star);
        PanelGrid.ColumnDefinitions[2].Width = new GridLength((1 - ratio) * 10, GridUnitType.Star);
    }

    private AppSettings CaptureWindow()
    {
        double total = ResultsPanel.Bounds.Width + PreviewPanel.Bounds.Width;
        double ratio = total > 50 ? ResultsPanel.Bounds.Width / total : _splitRatio;
        bool max = WindowState == WindowState.Maximized;
        var s = _vm!.Settings;
        return s with
        {
            Maximized = max,
            WindowWidth = max ? s.WindowWidth : Bounds.Width,
            WindowHeight = max ? s.WindowHeight : Bounds.Height,
            WindowX = max ? s.WindowX : Position.X,
            WindowY = max ? s.WindowY : Position.Y,
            SplitRatio = Math.Clamp(ratio, 0.1, 0.9),
        };
    }

    private void OnClosing(object? sender, WindowClosingEventArgs e) => _vm?.Shutdown(CaptureWindow());

    // ------------------------------------------------------------------ input

    private void WireInput()
    {
        // Enter in any of the four fields starts the search; leaving the folder / filter fields finalizes them.
        foreach (var box in new[] { QueryBox, FolderBox, IncludeBox, SkipBox })
            box.KeyDown += (_, e) =>
            {
                if (e.Key is Key.Enter or Key.Return && e.KeyModifiers == KeyModifiers.None)
                {
                    if (!ReferenceEquals(box, QueryBox)) _vm!.CommitFolder();
                    _vm!.StartSearch();
                    e.Handled = true;
                }
            };
        foreach (var box in new[] { FolderBox, IncludeBox, SkipBox })
            box.LostFocus += (_, _) => _vm?.CommitFolder();

        // Esc and Up/Down are handled before the focused control sees them.
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);

        ResultsList.SelectionChanged += OnListSelectionChanged;
        ResultsList.DoubleTapped += (_, e) =>
        {
            if (RowFrom(e.Source) is { } row) { _vm!.SelectedRow = row; _vm.ActivateRow(row); }
        };
        ResultsList.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Return) { _vm!.OpenSelected(); e.Handled = true; }
        };
        ResultsList.AddHandler(PointerReleasedEvent, OnListPointerReleased, RoutingStrategies.Tunnel);

        BrowseButton.Click += async (_, _) => await BrowseAsync();
        MdPreviewButton.Click += (_, _) => _vm!.MarkdownRendered = true;
        MdSourceButton.Click += (_, _) => _vm!.MarkdownRendered = false;
        // Needed so Esc / shortcuts work even when focus sits on a button; toggles never take focus.
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is null) return;
        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            _vm.Escape(QueryBox.IsKeyboardFocusWithin);
            e.Handled = true;
        }
        else if (e.Key is Key.Up or Key.Down && e.KeyModifiers == KeyModifiers.None && QueryBox.IsKeyboardFocusWithin)
        {
            MoveSelection(e.Key == Key.Down ? 1 : -1);
            e.Handled = true;
        }
    }

    private void MoveSelection(int d)
    {
        int count = _vm!.Results.Rows.Count;
        if (count == 0) return;
        int i = _vm.Results.IndexOf(_vm.SelectedRow);
        i = i < 0 ? (d > 0 ? 0 : count - 1) : Math.Clamp(i + d, 0, count - 1);
        _vm.SelectedRow = _vm.Results.Rows[i];
    }

    private void OnFocusRequested(string target)
    {
        var box = target == "folder" ? FolderBox : QueryBox;
        box.Focus();
        box.SelectAll();
    }

    // ------------------------------------------------------------------ results list <-> view model selection

    private void OnListSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        if (ResultsList.SelectedItem is ResultRow row) _vm!.SelectedRow = row;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedRow)) ApplySelection();
    }

    private void OnRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
            Dispatcher.UIThread.Post(ApplySelection, DispatcherPriority.Loaded);
    }

    private void ApplySelection()
    {
        if (_vm is null) return;
        int idx = _vm.Results.IndexOf(_vm.SelectedRow);
        if (ResultsList.SelectedIndex == idx) return;
        _syncing = true;
        try
        {
            ResultsList.SelectedIndex = idx;
            if (idx >= 0) ResultsList.ScrollIntoView(idx);
        }
        finally { _syncing = false; }
    }

    private static ResultRow? RowFrom(object? source)
    {
        if (source is Visual v)
        {
            var item = v as ListBoxItem ?? v.FindAncestorOfType<ListBoxItem>();
            return item?.DataContext as ResultRow;
        }
        return null;
    }

    // ------------------------------------------------------------------ context menu

    private void OnListPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Right) return;
        var row = RowFrom(e.Source);
        if (row is null) return;
        e.Handled = true;
        BuildContextMenu(row).Open(ResultsList);
    }

    public ContextMenu BuildContextMenu(ResultRow row)
    {
        var vm = _vm!;
        var menu = new ContextMenu();
        var editor = vm.SelectedEditor;
        MenuItem Item(string header, Action act)
        {
            var mi = new MenuItem { Header = header };
            mi.Click += (_, _) => act();
            return mi;
        }
        var items = new List<Control> { Item(editor.IsSystemDefault ? "Open" : $"Open in {editor.Label}", () => vm.OpenRow(row)) };
        if (!editor.IsSystemDefault) items.Add(Item("Open with default app", () => vm.OpenWithDefaultApp(row)));
        items.Add(Item(OperatingSystem.IsWindows() ? "Show in Explorer" : "Show in folder", () => vm.Reveal(row)));
        items.Add(new Separator());
        items.Add(Item("Copy full path", () => _ = vm.CopyFullPath(row)));
        items.Add(Item("Copy relative path", () => _ = vm.CopyRelativePath(row)));
        if (row.Hit is not null)
        {
            items.Add(Item("Copy path:line", () => _ = vm.CopyPathLine(row)));
            items.Add(Item("Copy line", () => _ = vm.CopyLine(row)));
        }
        menu.ItemsSource = items;
        return menu;
    }

    private void BuildEditorMenu()
    {
        var flyout = new MenuFlyout();
        foreach (var ed in _vm!.Editors)
        {
            var mi = new MenuItem { Header = ed.Label };
            mi.Click += (_, _) => _vm.ChooseEditor(ed);
            flyout.Items.Add(mi);
        }
        OpenMenuButton.Flyout = flyout;
    }

    // ------------------------------------------------------------------ folder picking / drag & drop

    private async Task BrowseAsync()
    {
        var start = _vm!.ResolvedFolder();
        IStorageFolder? startFolder = start is null ? null : await StorageProvider.TryGetFolderFromPathAsync(start);
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Folder to search", AllowMultiple = false, SuggestedStartLocation = startFolder,
        });
        if (picked.Count > 0 && picked[0].TryGetLocalPath() is { } path) _vm.SetFolder(Path.GetFullPath(path));
    }

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object? sender, DragEventArgs e)
    {
        var files = e.DataTransfer.TryGetFiles();
        if (files is null) return;
        foreach (var f in files)
        {
            if (f.TryGetLocalPath() is { } p)
            {
                string dir = Directory.Exists(p) ? p : Path.GetDirectoryName(p) ?? p;
                _vm!.SetFolder(Path.GetFullPath(dir));
                break;
            }
        }
        e.Handled = true;
    }

    // ------------------------------------------------------------------ settings

    private async Task OpenSettingsAsync()
    {
        if (_vm is null) return;
        var svm = new SettingsViewModel(_vm);
        var dlg = new SettingsWindow { DataContext = svm };
        _ = svm.RefreshUsageAsync();
        bool ok = await dlg.ShowDialog<bool>(this);
        if (ok) svm.Apply();
    }
}
