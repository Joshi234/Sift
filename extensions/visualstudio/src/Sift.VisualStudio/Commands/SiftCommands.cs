using System;
using System.ComponentModel.Design;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Sift.VisualStudio.Services;
using Task = System.Threading.Tasks.Task;

namespace Sift.VisualStudio
{
    /// <summary>Menu command handlers: View > Sift Search, and "Search with Sift" in Solution Explorer.</summary>
    internal static class SiftCommands
    {
        public static async Task InitializeAsync(SiftPackage package)
        {
            await package.JoinableTaskFactory.SwitchToMainThreadAsync();
            var commands = await package.GetServiceAsync(typeof(IMenuCommandService)) as OleMenuCommandService;
            if (commands == null) return;

            commands.AddCommand(new MenuCommand(
                (s, e) => Run(package, () => package.ShowSearchAsync(null, true)),
                new CommandID(PackageGuids.CommandSet, PackageIds.ShowToolWindowCommand)));

            commands.AddCommand(new MenuCommand(
                (s, e) =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    string folder = SolutionExplorerSelection.TryGetFolder(package);
                    Run(package, () => package.ShowSearchAsync(folder, false));
                },
                new CommandID(PackageGuids.CommandSet, PackageIds.SearchHereCommand)));
        }

        private static void Run(SiftPackage package, Func<Task> action)
        {
            package.JoinableTaskFactory.RunAsync(async () =>
            {
                try { await action(); }
                catch (Exception ex) { SiftPackage.Log("command failed: " + ex); }
            });
        }
    }
}
