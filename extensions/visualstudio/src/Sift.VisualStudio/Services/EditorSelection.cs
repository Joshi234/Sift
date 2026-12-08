using System;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.TextManager.Interop;

namespace Sift.VisualStudio.Services
{
    internal static class EditorSelection
    {
        /// <summary>Selected text of the focused editor if it is a short single line, else null. UI thread.</summary>
        public static string TryGetSingleLine(IServiceProvider services)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                var textManager = services.GetService(typeof(SVsTextManager)) as IVsTextManager;
                if (textManager == null) return null;
                IVsTextView view;
                if (ErrorHandler.Failed(textManager.GetActiveView(1, null, out view)) || view == null) return null; // 1 = must have focus
                string text;
                if (ErrorHandler.Failed(view.GetSelectedText(out text)) || string.IsNullOrWhiteSpace(text)) return null;
                if (text.Length > 256 || text.IndexOf('\n') >= 0 || text.IndexOf('\r') >= 0) return null;
                return text.Trim();
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException || ex is InvalidCastException)
            {
                return null;
            }
        }
    }
}
