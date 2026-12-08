using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Shell;
using Sift.VisualStudio.Core;

namespace Sift.VisualStudio.Options
{
    /// <summary>Tools > Options > Sift > General.</summary>
    [ComVisible(true)]
    [Guid("5a1d3a40-6b0e-4d0a-9d5e-0a4f6a7c2e11")]
    public class SiftOptionsPage : DialogPage
    {
        [Category("Engine")]
        [DisplayName("Engine path")]
        [Description("Full path of sift-engine.exe. Leave empty to use the engine bundled with the extension, then sift-engine.exe on PATH.")]
        public string EnginePath { get; set; } = "";

        [Category("Search")]
        [DisplayName("Use index")]
        [Description("Keep an index of each folder so repeat searches are fast. When off, every search reads the files from disk.")]
        public bool UseIndex { get; set; } = true;

        [Category("Search")]
        [DisplayName("File types (Files)")]
        [Description("Default for the Files box: file types and names to search, for example \"cs, xaml\". Empty uses the engine's built-in list of source and text files, * searches every non-binary file.")]
        public string Include { get; set; } = "";

        [Category("Search")]
        [DisplayName("Use built-in skip list")]
        [Description("True: skip the engine's built-in folders (.git, node_modules, bin, obj and so on) unless the Skip box says otherwise. False: only skip the folders listed in \"Skip folders\" (an empty list skips nothing).")]
        public bool UseDefaultSkip { get; set; } = true;

        [Category("Search")]
        [DisplayName("Skip folders")]
        [Description("Folder names never entered, separated by spaces or commas. Used when \"Use built-in skip list\" is false.")]
        public string Skip { get; set; } = "";

        [Category("Results")]
        [DisplayName("Max files shown")]
        [Description("The search stops once this many matching files are in the results. 0 means no limit.")]
        public int MaxFiles { get; set; } = 2000;

        internal EngineSettings ToSettings()
        {
            return new EngineSettings
            {
                EnginePath = EnginePath ?? "",
                UseIndex = UseIndex,
                Include = Include ?? "",
                UseDefaultSkip = UseDefaultSkip,
                Skip = Skip ?? "",
                MaxFiles = MaxFiles < 0 ? 0 : MaxFiles,
            };
        }

        protected override void OnApply(PageApplyEventArgs e)
        {
            base.OnApply(e);
            if (e.ApplyBehavior == ApplyKind.Apply)
            {
                SiftPackage package = SiftPackage.Instance;
                if (package != null) package.OnOptionsApplied();
            }
        }
    }
}
