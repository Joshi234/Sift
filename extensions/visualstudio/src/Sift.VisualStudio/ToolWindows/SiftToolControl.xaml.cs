using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.VisualStudio.Shell;
using Sift.VisualStudio.Core;
using Sift.VisualStudio.Services;
using Task = System.Threading.Tasks.Task;

namespace Sift.VisualStudio.ToolWindows
{
    public partial class SiftToolControl : UserControl
    {
        private const int FlushIntervalMs = 100;

        private readonly ResultsModel _model = new ResultsModel();
        private SearchRun _run;
        private ResultNode _selected;
        private string _lastOpenedRoot;
        private string _workspaceRoot;

        /// <summary>
        /// The result row templates, built in code. XAML that names a type from this assembly makes
        /// WPF compile a temporary copy of the project (*_wpftmp.csproj), and that copy does not get
        /// the NuGet build props (VSToolsPath from Microsoft.VSSDK.BuildTools), so the build fails.
        /// </summary>
        private static void AddResultTemplates(ResourceDictionary resources)
        {
            var name = new FrameworkElementFactory(typeof(TextBlock));
            name.SetBinding(TextBlock.TextProperty, new Binding("RelativePath"));
            name.SetBinding(FrameworkElement.ToolTipProperty, new Binding("FullPath"));
            name.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);

            var count = new FrameworkElementFactory(typeof(TextBlock));
            count.SetBinding(TextBlock.TextProperty, new Binding("CountText") { StringFormat = " ({0})" });
            count.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 0, 0, 0));
            count.SetResourceReference(TextBlock.ForegroundProperty, VsBrushes.GrayTextKey);

            var panel = new FrameworkElementFactory(typeof(StackPanel));
            panel.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
            panel.AppendChild(name);
            panel.AppendChild(count);

            var file = new HierarchicalDataTemplate(typeof(FileNode))
            {
                ItemsSource = new Binding("Lines"),
                VisualTree = panel,
            };
            file.Seal();
            resources.Add(new DataTemplateKey(typeof(FileNode)), file);

            var text = new FrameworkElementFactory(typeof(HighlightTextBlock));
            text.SetBinding(HighlightTextBlock.NodeProperty, new Binding());
            var line = new DataTemplate(typeof(LineNode)) { VisualTree = text };
            line.Seal();
            resources.Add(new DataTemplateKey(typeof(LineNode)), line);
        }

        public SiftToolControl()
        {
            InitializeComponent();
            AddResultTemplates(ResultsTree.Resources);
            ResultsTree.ItemsSource = _model.Files;

            SiftPackage package = SiftPackage.Instance;
            if (package != null)
            {
                EngineSettings s = package.Settings;
                IncludeBox.Text = s.Include;
                if (!s.UseDefaultSkip) SkipBox.Text = s.Skip;

                _workspaceRoot = package.GetWorkspaceRoot();
                FolderBox.Text = _workspaceRoot ?? "";
                package.RootChanged += OnWorkspaceRootChanged;
                if (package.Engine != null)
                {
                    package.Engine.IndexChanged += OnIndexChanged;
                    ShowIndexStatus(package.Engine.Status);
                }
            }
            SetSearching(false);
            StatusText.Text = "Type something and press Enter.";
        }

        // ------------------------------------------------------------------ activation

        /// <summary>Called by the package when the window is shown by a command.</summary>
        public void Activate(string folder, string prefill)
        {
            if (!string.IsNullOrEmpty(folder)) SetFolder(folder);
            else if (string.IsNullOrWhiteSpace(FolderBox.Text)) SetFolder(SiftPackage.Instance == null ? null : SiftPackage.Instance.GetWorkspaceRoot());
            if (!string.IsNullOrEmpty(prefill)) QueryBox.Text = prefill;
            QueryBox.Focus();
            QueryBox.SelectAll();
            Keyboard.Focus(QueryBox);
        }

        private void SetFolder(string folder)
        {
            if (string.IsNullOrEmpty(folder)) return;
            FolderBox.Text = folder;
            WarmIndex();
        }

        private void OnWorkspaceRootChanged(string root)
        {
            // Follow the solution unless the user typed another folder.
            string current = FolderBox.Text.Trim();
            if (current.Length == 0 || string.Equals(current, _workspaceRoot, StringComparison.OrdinalIgnoreCase))
                FolderBox.Text = root ?? "";
            _workspaceRoot = root;
        }

        /// <summary>Starts the background index of the folder in the Folder box if it changed.</summary>
        private void WarmIndex()
        {
            SiftPackage package = SiftPackage.Instance;
            string root = FolderBox.Text.Trim();
            if (package == null || package.Engine == null || root.Length == 0 || !Directory.Exists(root)) return;
            if (string.Equals(root, _lastOpenedRoot, StringComparison.OrdinalIgnoreCase)) return;
            _lastOpenedRoot = root;
            package.Engine.OpenFolder(root, IncludeBox.Text.Trim(), package.Settings.EffectiveSkip(SkipBox.Text));
        }

        // ------------------------------------------------------------------ search

        private bool IsSearching { get { return _run != null && !_run.Finished; } }

        private void OnSearchButtonClick(object sender, RoutedEventArgs e)
        {
            if (IsSearching) StopSearch(); else StartSearch();
        }

        private void StartSearch()
        {
            SiftPackage package = SiftPackage.Instance;
            if (package == null || package.Engine == null) { StatusText.Text = "Sift is not loaded."; return; }

            string query = QueryBox.Text;
            if (query.Length == 0) { StatusText.Text = "Type something to search for."; QueryBox.Focus(); return; }
            string root = FolderBox.Text.Trim();
            if (root.Length == 0 || !Directory.Exists(root))
            {
                StatusText.Text = root.Length == 0 ? "Choose a folder to search." : "Folder not found: " + root;
                FolderBox.Focus();
                return;
            }

            EngineSettings settings = package.Settings;
            var p = new SearchParams
            {
                Root = root,
                Query = query,
                MatchCase = CaseToggle.IsChecked == true,
                WholeWord = WordToggle.IsChecked == true,
                Regex = RegexToggle.IsChecked == true,
                Include = IncludeBox.Text.Trim(),
                Skip = settings.EffectiveSkip(SkipBox.Text),
            };

            _lastOpenedRoot = root; // a search loads the index of its folder itself
            var run = new SearchRun(this, settings.MaxFiles);
            _run = run;
            _selected = null;
            _model.Clear(root);
            SetSearching(true);
            StatusText.Text = "Searching...";
            package.Engine.StartSearch(p, run);
        }

        private void StopSearch()
        {
            SiftPackage package = SiftPackage.Instance;
            if (_run != null && !_run.Finished && package != null && package.Engine != null)
            {
                _run.StopRequested = true;
                StatusText.Text = "Stopping...";
                package.Engine.CancelSearch();
            }
        }

        private void SetSearching(bool searching)
        {
            SearchButton.Content = searching ? "Stop" : "Search";
            SearchButton.ToolTip = searching ? "Stop the search (Esc)" : "Search (Enter)";
        }

        /// <summary>One search's event sink: queues engine events and applies them to the UI in ~100 ms batches.</summary>
        private sealed class SearchRun : ISearchListener
        {
            private readonly SiftToolControl _owner;
            private readonly int _maxFiles;
            private readonly object _lock = new object();
            private readonly List<FileHits> _pending = new List<FileHits>();
            private DoneEvent _done;
            private string _errorKind, _errorMessage;
            private bool _scheduled;
            private bool _limitHit;

            public SearchRun(SiftToolControl owner, int maxFiles) { _owner = owner; _maxFiles = maxFiles; }

            public bool Finished;       // UI thread
            public bool StopRequested;  // UI thread

            public void OnFiles(List<FileHits> files)
            {
                lock (_lock) { _pending.AddRange(files); }
                Schedule();
            }

            public void OnDone(DoneEvent done)
            {
                lock (_lock) { _done = done; }
                Schedule();
            }

            public void OnError(string kind, string message)
            {
                lock (_lock) { _errorKind = kind ?? ""; _errorMessage = message ?? ""; }
                Schedule();
            }

            private void Schedule()
            {
                lock (_lock)
                {
                    if (_scheduled) return;
                    _scheduled = true;
                }
                ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
                {
                    await Task.Delay(FlushIntervalMs);
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    Flush();
                });
            }

            private void Flush()
            {
                List<FileHits> batch;
                DoneEvent done;
                string errKind, errMsg;
                lock (_lock)
                {
                    batch = new List<FileHits>(_pending);
                    _pending.Clear();
                    done = _done; errKind = _errorKind; errMsg = _errorMessage;
                    _scheduled = false;
                }
                if (!ReferenceEquals(_owner._run, this) || Finished) return; // superseded by a newer search

                if (batch.Count > 0 && !_limitHit)
                {
                    bool more = _owner._model.AddFiles(batch, _maxFiles);
                    if (!more)
                    {
                        _limitHit = true;
                        SiftPackage package = SiftPackage.Instance;
                        if (package != null && package.Engine != null) package.Engine.CancelSearch();
                    }
                }

                if (errMsg != null)
                {
                    Finished = true;
                    _owner._model.Sort();
                    _owner.SetSearching(false);
                    string text = errKind == "query" ? "Invalid search: " + errMsg : errMsg;
                    _owner.StatusText.Text = text;
                    return;
                }
                if (done != null)
                {
                    Finished = true;
                    _owner._model.Sort();
                    _owner.SetSearching(false);
                    _owner.StatusText.Text = DescribeDone(done);
                    return;
                }
                _owner.StatusText.Text = string.Format("Searching... {0:N0} files, {1:N0} lines", _owner._model.FileCount, _owner._model.LineCount);
            }

            private string DescribeDone(DoneEvent d)
            {
                var m = _owner._model;
                if (_limitHit)
                    return string.Format("Stopped at {0:N0} files ({1:N0} lines). Refine the search, or raise the limit in Tools > Options > Sift.", m.FileCount, m.LineCount);
                if (d.Cancelled)
                    return string.Format("Stopped. {0:N0} files, {1:N0} lines so far.", m.FileCount, m.LineCount);
                if (d.Matches == 0) return string.Format("No matches ({0:N0} ms).", d.ElapsedMs);
                string s = string.Format("{0:N0} matches in {1:N0} files ({2:N0} ms)", d.Matches, d.Files, d.ElapsedMs);
                if (d.LinesSent < d.Matches) s += string.Format("; showing {0:N0} lines", d.LinesSent);
                return s + ".";
            }
        }

        // ------------------------------------------------------------------ index status

        private void OnIndexChanged(IndexStatus status)
        {
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                ShowIndexStatus(status);
            });
        }

        private void ShowIndexStatus(IndexStatus status)
        {
            IndexText.Text = status == null ? "" : status.ToString();
        }

        // ------------------------------------------------------------------ keyboard

        private void OnQueryKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                StartSearch();
                e.Handled = true;
            }
        }

        private void OnFieldKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            StartSearch();
            e.Handled = true;
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                if (IsSearching) { StopSearch(); e.Handled = true; }
                else if (Keyboard.FocusedElement == QueryBox && QueryBox.Text.Length > 0) { QueryBox.Clear(); e.Handled = true; }
                return;
            }
            if (e.Key == Key.F8 && (Keyboard.Modifiers & ~ModifierKeys.Shift) == ModifierKeys.None)
            {
                Step((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.None);
                e.Handled = true;
            }
        }

        private void OnTreeKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && _selected != null)
            {
                OpenNode(_selected, true);
                e.Handled = true;
            }
        }

        // ------------------------------------------------------------------ folder

        private void OnFolderLostFocus(object sender, RoutedEventArgs e) { WarmIndex(); }

        private void OnBrowseClick(object sender, RoutedEventArgs e)
        {
            using (var dialog = new System.Windows.Forms.FolderBrowserDialog())
            {
                dialog.Description = "Folder to search";
                string current = FolderBox.Text.Trim();
                if (current.Length > 0 && Directory.Exists(current)) dialog.SelectedPath = current;
                if (dialog.ShowDialog() == System.Windows.Forms.DialogResult.OK) SetFolder(dialog.SelectedPath);
            }
        }

        // ------------------------------------------------------------------ results: selection, navigation

        private void OnSelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
        {
            _selected = e.NewValue as ResultNode;
        }

        private void OnTreeDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            var fe = e.OriginalSource as FrameworkElement;
            var node = fe == null ? null : fe.DataContext as LineNode;
            if (node == null) return; // file rows keep the default expand / collapse
            OpenNode(node, true);
            e.Handled = true;
        }

        private void OnItemRightClick(object sender, MouseButtonEventArgs e)
        {
            var item = sender as TreeViewItem;
            var node = item == null ? null : item.DataContext as ResultNode;
            if (node == null) return;
            if (_selected != null && !ReferenceEquals(_selected, node)) _selected.IsSelected = false;
            node.IsSelected = true;
            _selected = node;
            e.Handled = true; // do not let parent items re-handle it
        }

        private void Step(bool forward)
        {
            LineNode next = _model.Step(_selected, forward);
            if (next == null) return;
            Select(next);
            OpenNode(next, false); // keep keyboard focus in this window so F8 keeps working
        }

        private void Select(ResultNode node)
        {
            if (_selected != null && !ReferenceEquals(_selected, node)) _selected.IsSelected = false;
            node.IsSelected = true;
            _selected = node;
            ScrollIntoView(node);
        }

        private void OpenNode(ResultNode node, bool activate)
        {
            SiftPackage package = SiftPackage.Instance;
            if (package == null) return;
            string path;
            int line = 1, col = 1, len = 0;
            var ln = node as LineNode;
            var fn = node as FileNode;
            if (ln != null) { path = ln.File.FullPath; line = ln.Line; col = ln.Col; len = ln.FirstMatchLength; }
            else if (fn != null)
            {
                path = fn.FullPath;
                if (fn.Lines.Count > 0) { line = fn.Lines[0].Line; col = fn.Lines[0].Col; len = fn.Lines[0].FirstMatchLength; }
            }
            else return;

            package.JoinableTaskFactory.RunAsync(async () =>
            {
                try { await EditorNavigator.OpenAsync(package, path, line, col, len, activate); }
                catch (Exception ex)
                {
                    await package.JoinableTaskFactory.SwitchToMainThreadAsync();
                    StatusText.Text = "Cannot open " + path + ": " + ex.Message;
                }
            });
        }

        /// <summary>
        /// Scrolls a node into view in the virtualized tree: bring the file row into view (realizing its
        /// container), then the line row inside it.
        /// </summary>
        private void ScrollIntoView(ResultNode node)
        {
            try
            {
                FileNode file = node as FileNode;
                var line = node as LineNode;
                if (line != null) file = line.File;
                if (file == null) return;
                file.IsExpanded = true;

                int fileIndex = _model.Files.IndexOf(file);
                if (fileIndex < 0) return;
                VirtualizingPanel rootPanel = FindVirtualizingPanel(ResultsTree);
                if (rootPanel != null) rootPanel.BringIndexIntoViewPublic(fileIndex);
                ResultsTree.UpdateLayout();
                var fileItem = ResultsTree.ItemContainerGenerator.ContainerFromIndex(fileIndex) as TreeViewItem;
                if (fileItem == null) return;
                if (line == null) { fileItem.BringIntoView(); return; }

                fileItem.UpdateLayout();
                int lineIndex = file.Lines.IndexOf(line);
                VirtualizingPanel linePanel = FindVirtualizingPanel(fileItem);
                if (linePanel != null) linePanel.BringIndexIntoViewPublic(lineIndex);
                fileItem.UpdateLayout();
                var lineItem = fileItem.ItemContainerGenerator.ContainerFromIndex(lineIndex) as TreeViewItem;
                if (lineItem != null) lineItem.BringIntoView();
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                // Scrolling is cosmetic; never break navigation because of it.
            }
        }

        private static VirtualizingPanel FindVirtualizingPanel(DependencyObject root)
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                var panel = child as VirtualizingStackPanel;
                if (panel != null) return panel;
                VirtualizingPanel nested = FindVirtualizingPanel(child);
                if (nested != null) return nested;
            }
            return null;
        }

        // ------------------------------------------------------------------ context menu

        private void OnContextMenuOpened(object sender, RoutedEventArgs e)
        {
            CopyLineItem.IsEnabled = _selected is LineNode;
        }

        private void OnOpenClick(object sender, RoutedEventArgs e)
        {
            if (_selected != null) OpenNode(_selected, true);
        }

        private string SelectedPath()
        {
            var ln = _selected as LineNode;
            if (ln != null) return ln.File.FullPath;
            var fn = _selected as FileNode;
            return fn == null ? null : fn.FullPath;
        }

        private void OnCopyPathClick(object sender, RoutedEventArgs e)
        {
            string path = SelectedPath();
            if (path != null) CopyText(path);
        }

        private void OnCopyLineClick(object sender, RoutedEventArgs e)
        {
            var ln = _selected as LineNode;
            if (ln != null) CopyText(ln.Text);
        }

        private void OnOpenFolderClick(object sender, RoutedEventArgs e)
        {
            string path = SelectedPath();
            if (path == null) return;
            try
            {
                // explorer.exe /select,"path" opens the folder with the file highlighted.
                Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + path + "\"") { UseShellExecute = false });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception || ex is InvalidOperationException)
            {
                StatusText.Text = "Cannot open Explorer: " + ex.Message;
            }
        }

        private void CopyText(string text)
        {
            try { Clipboard.SetText(text); }
            catch (COMException) { StatusText.Text = "The clipboard is busy. Try again."; }
        }
    }
}
