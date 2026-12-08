using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace Sift.VisualStudio.Services
{
    internal static class SolutionExplorerSelection
    {
        /// <summary>
        /// Folder of the single selected Solution Explorer item (solution, project or folder node), or null.
        /// Must run on the UI thread.
        /// </summary>
        public static string TryGetFolder(IServiceProvider services)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var monitor = services.GetService(typeof(SVsShellMonitorSelection)) as IVsMonitorSelection;
            if (monitor == null) return null;

            IntPtr hierPtr = IntPtr.Zero, containerPtr = IntPtr.Zero;
            try
            {
                uint itemId;
                IVsMultiItemSelect multi;
                if (ErrorHandler.Failed(monitor.GetCurrentSelection(out hierPtr, out itemId, out multi, out containerPtr)) ||
                    hierPtr == IntPtr.Zero || itemId == VSConstants.VSITEMID_SELECTION)
                    return null;

                var hierarchy = Marshal.GetObjectForIUnknown(hierPtr) as IVsHierarchy;
                if (hierarchy == null) return null;

                string name;
                if (ErrorHandler.Succeeded(hierarchy.GetCanonicalName(itemId, out name)) && !string.IsNullOrEmpty(name))
                {
                    string folder = ToFolder(name);
                    if (folder != null) return folder;
                }

                // Project root whose canonical name is not a path (e.g. web sites): ask for the project directory.
                object dir;
                if (ErrorHandler.Succeeded(hierarchy.GetProperty(itemId, (int)__VSHPROPID.VSHPROPID_ProjectDir, out dir)))
                    return ToFolder(dir as string);
                return null;
            }
            catch (Exception ex) when (ex is COMException || ex is ArgumentException || ex is InvalidCastException)
            {
                return null;
            }
            finally
            {
                if (hierPtr != IntPtr.Zero) Marshal.Release(hierPtr);
                if (containerPtr != IntPtr.Zero) Marshal.Release(containerPtr);
            }
        }

        private static string ToFolder(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            try
            {
                string p = path.TrimEnd('\\', '/');
                if (p.Length == 2 && p[1] == ':') p += "\\"; // drive root
                if (Directory.Exists(p)) return p;
                if (File.Exists(p)) return Path.GetDirectoryName(p); // .sln / .csproj -> its folder
            }
            catch (ArgumentException) { }
            return null;
        }
    }
}
