using System;
using System.IO;

namespace Sift.VisualStudio.Core
{
    /// <summary>
    /// Finds sift-engine.exe: Tools > Options override, then the extension's own Engine folder,
    /// then PATH.
    /// </summary>
    public static class EngineLocator
    {
        public const string ExeName = "sift-engine.exe";

        public static string Resolve(string configuredPath, string packageDir, string pathEnv = null,
            Func<string, bool> fileExists = null, string exeName = ExeName)
        {
            if (fileExists == null) fileExists = File.Exists;
            if (pathEnv == null) pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";

            if (!string.IsNullOrWhiteSpace(configuredPath))
            {
                string c = configuredPath.Trim().Trim('"');
                if (fileExists(c)) return c;
                // A folder is accepted too.
                try { string inDir = Path.Combine(c, exeName); if (fileExists(inDir)) return inDir; }
                catch (ArgumentException) { }
            }

            if (!string.IsNullOrEmpty(packageDir))
            {
                string bundled = Path.Combine(packageDir, "Engine", exeName);
                if (fileExists(bundled)) return bundled;
                string beside = Path.Combine(packageDir, exeName);
                if (fileExists(beside)) return beside;
            }

            foreach (string part in pathEnv.Split(new[] { Path.PathSeparator }, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string p = Path.Combine(part.Trim().Trim('"'), exeName);
                    if (fileExists(p)) return p;
                }
                catch (ArgumentException) { }
            }
            return null;
        }
    }

    public sealed class EngineNotFoundException : Exception
    {
        public EngineNotFoundException()
            : base("sift-engine.exe was not found. Set its path in Tools > Options > Sift, or reinstall the extension.") { }
    }
}
