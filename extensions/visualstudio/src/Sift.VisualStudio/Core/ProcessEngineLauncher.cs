using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Sift.VisualStudio.Core
{
    /// <summary>Launches <c>sift-engine serve</c> with redirected UTF-8 stdio, inside a kill-on-close job.</summary>
    public sealed class ProcessEngineLauncher : IEngineLauncher
    {
        private readonly Func<string> _resolve;
        private readonly string _args;

        public ProcessEngineLauncher(Func<string> resolvePath, string arguments = "serve")
        {
            _resolve = resolvePath;
            _args = arguments;
        }

        public IEngineConnection Launch()
        {
            string exe = _resolve();
            if (exe == null) throw new EngineNotFoundException();

            var utf8 = new UTF8Encoding(false); // no BOM: the engine would read it as part of the first line
            var psi = new ProcessStartInfo(exe, _args)
            {
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = utf8,
                StandardErrorEncoding = utf8,
            };
            var tree = new ProcessTree();
            Process proc;
            try
            {
                proc = Process.Start(psi);
                if (proc == null) throw new InvalidOperationException("could not start " + exe);
            }
            catch
            {
                tree.Dispose();
                throw;
            }
            tree.Assign(proc);
            return new ProcessConnection(proc, tree, utf8);
        }

        private sealed class ProcessConnection : IEngineConnection
        {
            private readonly Process _p;
            private readonly ProcessTree _tree;
            private readonly object _tailLock = new object();
            private readonly System.Collections.Generic.Queue<string> _tail = new System.Collections.Generic.Queue<string>();

            public ProcessConnection(Process p, ProcessTree tree, Encoding utf8)
            {
                _p = p;
                _tree = tree;
                // Write through our own BOM-less writer; StandardInputEncoding is not on every framework.
                Input = new StreamWriter(p.StandardInput.BaseStream, utf8) { AutoFlush = false, NewLine = "\n" };
                Output = p.StandardOutput;
                // stderr carries logs only; drain it so the engine never blocks on a full pipe.
                p.ErrorDataReceived += (s, e) =>
                {
                    if (e.Data == null) return;
                    lock (_tailLock)
                    {
                        _tail.Enqueue(e.Data);
                        while (_tail.Count > 8) _tail.Dequeue();
                    }
                };
                p.BeginErrorReadLine();
            }

            public TextWriter Input { get; private set; }
            public TextReader Output { get; private set; }

            public string DiagnosticTail
            {
                get { lock (_tailLock) return string.Join(" | ", _tail.ToArray()); }
            }

            public void Kill() { _tree.Kill(_p); }

            public void Dispose()
            {
                Kill();
                try { _p.Dispose(); } catch { }
                _tree.Dispose();
            }
        }
    }
}
