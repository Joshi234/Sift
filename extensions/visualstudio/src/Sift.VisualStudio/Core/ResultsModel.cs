using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;

namespace Sift.VisualStudio.Core
{
    /// <summary>ObservableCollection with a single-notification bulk replace (used when sorting).</summary>
    public sealed class BulkObservableCollection<T> : ObservableCollection<T>
    {
        public void ReplaceAll(IEnumerable<T> items)
        {
            Items.Clear();
            foreach (T item in items) Items.Add(item);
            OnPropertyChanged(new PropertyChangedEventArgs("Count"));
            OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
            OnCollectionChanged(new System.Collections.Specialized.NotifyCollectionChangedEventArgs(
                System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
        }
    }

    public abstract class ResultNode : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;
        protected void Raise(string name)
        {
            PropertyChangedEventHandler h = PropertyChanged;
            if (h != null) h(this, new PropertyChangedEventArgs(name));
        }

        private bool _isSelected;
        private bool _isExpanded;

        public bool IsSelected
        {
            get { return _isSelected; }
            set { if (_isSelected != value) { _isSelected = value; Raise("IsSelected"); } }
        }

        /// <summary>Bound by the tree item style; only file nodes are ever expanded.</summary>
        public bool IsExpanded
        {
            get { return _isExpanded; }
            set { if (_isExpanded != value) { _isExpanded = value; Raise("IsExpanded"); } }
        }
    }

    /// <summary>One matching line.</summary>
    public sealed class LineNode : ResultNode
    {
        public LineNode(FileNode file, Hit hit)
        {
            File = file;
            Line = hit.Line;
            Col = hit.Col;
            Text = hit.Text ?? "";
            Spans = hit.Spans ?? new int[0][];
        }

        public FileNode File { get; private set; }
        /// <summary>1-based line number.</summary>
        public int Line { get; private set; }
        /// <summary>1-based UTF-16 column of the first match in the original line.</summary>
        public int Col { get; private set; }
        /// <summary>Indentation-stripped / windowed text; Spans are offsets into it.</summary>
        public string Text { get; private set; }
        public int[][] Spans { get; private set; }

        public string Prefix { get { return Line.ToString(CultureInfo.InvariantCulture) + ": "; } }

        /// <summary>0-based column for IVsTextView.SetSelection.</summary>
        public int ZeroBasedColumn { get { return Math.Max(0, Col - 1); } }

        /// <summary>Length of the first match (end - start of the first span), 0 if none.</summary>
        public int FirstMatchLength
        {
            get
            {
                if (Spans.Length == 0 || Spans[0] == null || Spans[0].Length < 2) return 0;
                return Math.Max(0, Spans[0][1] - Spans[0][0]);
            }
        }
    }

    /// <summary>One file with matches.</summary>
    public sealed class FileNode : ResultNode
    {
        private int _matches;
        private bool _truncated;

        public FileNode(string fullPath, string relativePath)
        {
            IsExpanded = true;
            FullPath = fullPath;
            RelativePath = relativePath;
            Lines = new BulkObservableCollection<LineNode>();
        }

        public string FullPath { get; private set; }
        public string RelativePath { get; private set; }
        public BulkObservableCollection<LineNode> Lines { get; private set; }

        public int Matches { get { return _matches; } }
        public bool Truncated { get { return _truncated; } }

        /// <summary>"12" or "12, truncated" (some matching lines of this file were not sent).</summary>
        public string CountText
        {
            get { return _matches.ToString(CultureInfo.InvariantCulture) + (_truncated ? ", truncated" : ""); }
        }

        internal void Update(int matches, bool truncated)
        {
            _matches = matches;
            _truncated = truncated;
            Raise("CountText");
        }
    }

    /// <summary>The result tree plus navigation helpers. No WPF dependency.</summary>
    public sealed class ResultsModel
    {
        private readonly Dictionary<string, FileNode> _byPath = new Dictionary<string, FileNode>(StringComparer.OrdinalIgnoreCase);

        public ResultsModel()
        {
            Files = new BulkObservableCollection<FileNode>();
        }

        public BulkObservableCollection<FileNode> Files { get; private set; }
        public string Root { get; private set; }
        public int LineCount { get; private set; }

        public void Clear(string root)
        {
            Root = root ?? "";
            _byPath.Clear();
            LineCount = 0;
            Files.Clear();
        }

        /// <summary>
        /// Adds a batch from a files event. Stops after <paramref name="maxFiles"/> files (0 = no limit)
        /// and returns false when the limit is reached (further files are dropped).
        /// </summary>
        public bool AddFiles(IEnumerable<FileHits> batch, int maxFiles)
        {
            foreach (FileHits f in batch)
            {
                FileNode node;
                bool isNew = !_byPath.TryGetValue(f.Path, out node);
                if (isNew)
                {
                    if (maxFiles > 0 && _byPath.Count >= maxFiles) return false;
                    node = new FileNode(f.Path, RelativeTo(Root, f.Path));
                    _byPath[f.Path] = node;
                }
                node.Update(f.Matches, f.Truncated);
                foreach (Hit h in f.Hits)
                {
                    node.Lines.Add(new LineNode(node, h));
                    LineCount++;
                }
                // Add after the lines exist so the tree never sees a half-filled node.
                if (isNew) Files.Add(node);
            }
            return maxFiles <= 0 || _byPath.Count < maxFiles;
        }

        public int FileCount { get { return _byPath.Count; } }

        /// <summary>Sorts files by relative path and lines by line number (call once the search is done).</summary>
        public void Sort()
        {
            var files = new List<FileNode>(Files);
            files.Sort((a, b) => string.Compare(a.RelativePath, b.RelativePath, StringComparison.OrdinalIgnoreCase));
            Files.ReplaceAll(files);
            foreach (FileNode f in files)
            {
                bool sorted = true;
                for (int i = 1; i < f.Lines.Count; i++)
                    if (f.Lines[i - 1].Line > f.Lines[i].Line) { sorted = false; break; }
                if (sorted) continue;
                var lines = new List<LineNode>(f.Lines);
                lines.Sort((a, b) => a.Line.CompareTo(b.Line));
                f.Lines.ReplaceAll(lines);
            }
        }

        /// <summary>
        /// Next / previous match line relative to <paramref name="current"/> (a LineNode or FileNode, or
        /// null = start). Wraps around. Returns null when there are no lines.
        /// </summary>
        public LineNode Step(ResultNode current, bool forward)
        {
            var flat = new List<LineNode>(LineCount);
            foreach (FileNode f in Files) flat.AddRange(f.Lines);
            if (flat.Count == 0) return null;

            int idx = -1;
            var cl = current as LineNode;
            var cf = current as FileNode;
            if (cl != null) idx = flat.IndexOf(cl);
            else if (cf != null)
            {
                // From a file header: forward = its first line, backward = the line before it.
                int first = cf.Lines.Count > 0 ? flat.IndexOf(cf.Lines[0]) : -1;
                if (first >= 0) idx = forward ? first - 1 : first;
            }

            if (idx < 0 && !forward && cl == null && cf == null) return flat[flat.Count - 1];
            int next = forward ? idx + 1 : idx - 1;
            if (next >= flat.Count) next = 0;
            if (next < 0) next = flat.Count - 1;
            return flat[next];
        }

        public static string RelativeTo(string root, string path)
        {
            if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(path)) return path ?? "";
            string r = root.TrimEnd('\\', '/');
            if (path.Length > r.Length + 1 &&
                string.Compare(path, 0, r, 0, r.Length, StringComparison.OrdinalIgnoreCase) == 0 &&
                (path[r.Length] == '\\' || path[r.Length] == '/'))
                return path.Substring(r.Length + 1);
            return path;
        }
    }
}
