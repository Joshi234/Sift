using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Shell;

namespace Sift.VisualStudio.ToolWindows
{
    [Guid(PackageGuids.ToolWindowString)]
    public sealed class SiftToolWindow : ToolWindowPane
    {
        public SiftToolWindow() : base(null)
        {
            Caption = "Sift Search";
            Control = new SiftToolControl();
            Content = Control;
        }

        public SiftToolControl Control { get; private set; }
    }
}
