using System;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.TextManager.Interop;

namespace Sift.VisualStudio.Services
{
    internal static class EditorNavigator
    {
        /// <summary>
        /// Opens <paramref name="path"/> and selects the match. <paramref name="line"/> is 1-based,
        /// <paramref name="column"/> is the engine's 1-based UTF-16 column (VS text views are 0-based, so col-1).
        /// <paramref name="activate"/> false keeps keyboard focus where it is (F8 stepping through results).
        /// </summary>
        public static async Task OpenAsync(SiftPackage package, string path, int line, int column, int length, bool activate)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();

            IVsUIHierarchy hierarchy;
            uint itemId;
            IVsWindowFrame frame;
            VsShellUtilities.OpenDocument(package, path, Guid.Empty, out hierarchy, out itemId, out frame);
            if (frame == null) return;
            ErrorHandler.ThrowOnFailure(activate ? frame.Show() : frame.ShowNoActivate());

            IVsTextView view = VsShellUtilities.GetTextView(frame);
            if (view == null) return; // not a text editor (designer, image, ...)

            int line0 = Math.Max(0, line - 1);
            int col0 = Math.Max(0, column - 1);
            int end0 = col0 + Math.Max(0, length);
            view.SetSelection(line0, col0, line0, end0);
            view.CenterLines(line0, 1);
            var span = new TextSpan { iStartLine = line0, iStartIndex = col0, iEndLine = line0, iEndIndex = end0 };
            view.EnsureSpanVisible(span);
        }
    }
}
