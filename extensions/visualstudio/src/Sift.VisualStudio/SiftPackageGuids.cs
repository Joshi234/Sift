using System;

namespace Sift.VisualStudio
{
    /// <summary>GUIDs and command ids. Keep in sync with SiftPackage.vsct.</summary>
    internal static class PackageGuids
    {
        public const string PackageString = "c82b8505-ad07-4b71-b6a1-4a9f7b4e4c14";
        public const string CommandSetString = "f8e70b3f-20a2-4ef7-88c5-3aa3ce574c14";
        public const string ToolWindowString = "99fec10f-1a4f-4a50-b3d8-f8a717566589";

        public static readonly Guid CommandSet = new Guid(CommandSetString);
    }

    internal static class PackageIds
    {
        /// <summary>View > Other Windows > Sift Search (and Ctrl+Shift+Alt+F).</summary>
        public const int ShowToolWindowCommand = 0x0100;
        /// <summary>"Search with Sift" on solution / project / folder context menus.</summary>
        public const int SearchHereCommand = 0x0101;
        public const int ContextMenuGroup = 0x1020;
    }
}
