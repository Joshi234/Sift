using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Events;
using Microsoft.VisualStudio.Shell.Interop;
using Sift.VisualStudio.Core;
using Sift.VisualStudio.Options;
using Sift.VisualStudio.Services;
using Sift.VisualStudio.ToolWindows;
using Task = System.Threading.Tasks.Task;

namespace Sift.VisualStudio
{
    /// <summary>
    /// Owns the one long-lived sift-engine process (lazy start, killed with VS through a job object),
    /// warms the index when a solution or folder opens, and shows the tool window.
    /// </summary>
    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [Guid(PackageGuids.PackageString)]
    [ProvideMenuResource("Menus.ctmenu", 1)]
    [ProvideToolWindow(typeof(SiftToolWindow), Style = VsDockStyle.Tabbed, Window = ToolWindowGuids80.Outputwindow)]
    [ProvideOptionPage(typeof(SiftOptionsPage), "Sift", "General", 0, 0, true)]
    [ProvideAutoLoad(UIContextGuids80.SolutionExists, PackageAutoLoadFlags.BackgroundLoad)]
    [ProvideAutoLoad(VSConstants.UICONTEXT.FolderOpened_string, PackageAutoLoadFlags.BackgroundLoad)]
    public sealed class SiftPackage : AsyncPackage
    {
        private volatile EngineSettings _settings = new EngineSettings();
        private string _folderRoot; // set by OnAfterOpenFolder (Open Folder mode)

        public static SiftPackage Instance { get; private set; }

        public EngineService Engine { get; private set; }

        /// <summary>Latest snapshot of Tools > Options > Sift. Safe from any thread.</summary>
        public EngineSettings Settings { get { return _settings; } }

        /// <summary>Raised on the UI thread when the solution / open folder changes. Argument: the new root or null.</summary>
        public event Action<string> RootChanged;

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            Instance = this;
            RefreshSettings();

            string packageDir = Path.GetDirectoryName(typeof(SiftPackage).Assembly.Location);
            Engine = new EngineService(() => _settings, packageDir);

            await SiftCommands.InitializeAsync(this);

            SolutionEvents.OnAfterOpenSolution += OnSolutionOpened;
            SolutionEvents.OnAfterOpenFolder += OnFolderOpened;
            SolutionEvents.OnAfterCloseFolder += OnFolderClosed;

            // The package auto-loads when a solution already exists: warm the index right away.
            OnWorkspaceChanged();
        }

        // ------------------------------------------------------------------ workspace

        private void OnSolutionOpened(object sender, OpenSolutionEventArgs e)
        {
            _folderRoot = null;
            OnWorkspaceChanged();
        }

        private void OnFolderOpened(object sender, FolderEventArgs e)
        {
            _folderRoot = e.FolderPath;
            OnWorkspaceChanged();
        }

        private void OnFolderClosed(object sender, FolderEventArgs e)
        {
            _folderRoot = null;
        }

        private void OnWorkspaceChanged()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            string root = GetWorkspaceRoot();
            if (root != null)
            {
                try { Engine.OpenFolder(root, _settings.Include, _settings.EffectiveSkip("")); }
                catch (Exception ex) { Log("open_folder failed: " + ex.Message); }
            }
            Action<string> h = RootChanged;
            if (h != null) h(root);
        }

        /// <summary>The open folder (Open Folder mode) or the solution directory, or null.</summary>
        public string GetWorkspaceRoot()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (!string.IsNullOrEmpty(_folderRoot) && Directory.Exists(_folderRoot)) return _folderRoot;
            var solution = GetService(typeof(SVsSolution)) as IVsSolution;
            if (solution != null)
            {
                string dir, file, opts;
                if (ErrorHandler.Succeeded(solution.GetSolutionInfo(out dir, out file, out opts)) &&
                    !string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    return dir.TrimEnd('\\', '/');
            }
            return null;
        }

        // ------------------------------------------------------------------ tool window

        /// <summary>Shows the tool window, optionally rooted at <paramref name="folder"/>, optionally prefilled from the editor selection.</summary>
        public async Task ShowSearchAsync(string folder, bool prefillFromEditor)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync();
            var window = FindToolWindow(typeof(SiftToolWindow), 0, true) as SiftToolWindow;
            if (window == null || window.Frame == null)
                throw new NotSupportedException("Cannot create the Sift tool window.");

            // Read the editor selection before the tool window takes focus.
            string prefill = prefillFromEditor ? EditorSelection.TryGetSingleLine(this) : null;
            ErrorHandler.ThrowOnFailure(((IVsWindowFrame)window.Frame).Show());
            window.Control.Activate(folder, prefill);
        }

        // ------------------------------------------------------------------ options

        public void RefreshSettings()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var page = GetDialogPage(typeof(SiftOptionsPage)) as SiftOptionsPage;
            if (page != null) _settings = page.ToSettings();
        }

        internal void OnOptionsApplied()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            RefreshSettings();
            if (Engine != null) Engine.ApplySettings();
        }

        // ------------------------------------------------------------------ misc

        internal static void Log(string message)
        {
            try { ActivityLog.TryLogError("Sift", message); } catch { }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                SolutionEvents.OnAfterOpenSolution -= OnSolutionOpened;
                SolutionEvents.OnAfterOpenFolder -= OnFolderOpened;
                SolutionEvents.OnAfterCloseFolder -= OnFolderClosed;
                EngineService engine = Engine;
                Engine = null;
                if (engine != null) engine.Shutdown(); // sends "shutdown", then kills; the job object is the backstop
                if (ReferenceEquals(Instance, this)) Instance = null;
            }
            base.Dispose(disposing);
        }
    }
}
