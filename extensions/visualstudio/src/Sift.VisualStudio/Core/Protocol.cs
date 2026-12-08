using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Sift.VisualStudio.Core
{
    // Engine protocol (docs/PROTOCOL.md): JSON lines. This file is the net472 / dependency-free
    // counterpart of app/src/Sift.App/Protocol.

    // ------------------------------------------------------------------ requests

    public abstract class EngineCommand
    {
        public int Id;
        protected abstract string Name { get; }

        /// <summary>One compact JSON object, no line break.</summary>
        public string ToJson()
        {
            var sb = new StringBuilder(128);
            sb.Append("{\"id\":").Append(Id.ToString(CultureInfo.InvariantCulture)).Append(",\"cmd\":");
            MiniJson.AppendQuoted(sb, Name);
            WriteFields(sb);
            sb.Append('}');
            return sb.ToString();
        }

        protected abstract void WriteFields(StringBuilder sb);

        protected static void Field(StringBuilder sb, string name, string value)
        {
            sb.Append(",\"").Append(name).Append("\":");
            MiniJson.AppendQuoted(sb, value ?? "");
        }

        protected static void Field(StringBuilder sb, string name, bool value)
        {
            sb.Append(",\"").Append(name).Append("\":").Append(value ? "true" : "false");
        }

        protected static void Field(StringBuilder sb, string name, long value)
        {
            sb.Append(",\"").Append(name).Append("\":").Append(value.ToString(CultureInfo.InvariantCulture));
        }
    }

    public sealed class OpenFolderCommand : EngineCommand
    {
        public string Root = "";
        public string Include = "";
        /// <summary>null = field omitted (engine's built-in skip list); "" = skip nothing.</summary>
        public string Skip;
        protected override string Name { get { return "open_folder"; } }
        protected override void WriteFields(StringBuilder sb)
        {
            Field(sb, "root", Root);
            Field(sb, "include", Include);
            if (Skip != null) Field(sb, "skip", Skip);
        }
    }

    public sealed class SearchCommand : EngineCommand
    {
        public string Root = "";
        public string Query = "";
        public bool Case;
        public bool Word;
        public bool Regex;
        public string Include = "";
        /// <summary>null = field omitted (engine's built-in skip list); "" = skip nothing.</summary>
        public string Skip;
        public int MaxPerFile = 1000;
        public int MaxTotal = 50000;
        protected override string Name { get { return "search"; } }
        protected override void WriteFields(StringBuilder sb)
        {
            Field(sb, "root", Root);
            Field(sb, "query", Query);
            Field(sb, "case", Case);
            Field(sb, "word", Word);
            Field(sb, "regex", Regex);
            Field(sb, "include", Include);
            if (Skip != null) Field(sb, "skip", Skip);
            Field(sb, "max_per_file", MaxPerFile);
            Field(sb, "max_total", MaxTotal);
        }
    }

    public sealed class CancelCommand : EngineCommand
    {
        public int Target;
        protected override string Name { get { return "cancel"; } }
        protected override void WriteFields(StringBuilder sb) { Field(sb, "target", Target); }
    }

    public sealed class ConfigureCommand : EngineCommand
    {
        public bool CacheEnabled = true;
        public bool Preload = true;
        public bool Persist = true;
        protected override string Name { get { return "configure"; } }
        protected override void WriteFields(StringBuilder sb)
        {
            Field(sb, "cache_enabled", CacheEnabled);
            Field(sb, "preload", Preload);
            Field(sb, "persist", Persist);
        }
    }

    public sealed class ShutdownCommand : EngineCommand
    {
        protected override string Name { get { return "shutdown"; } }
        protected override void WriteFields(StringBuilder sb) { }
    }

    // ------------------------------------------------------------------ events

    public abstract class EngineEvent
    {
        public int? Id;
        /// <summary>True when this event ends the request it belongs to.</summary>
        public virtual bool IsTerminal { get { return false; } }
    }

    public sealed class Hit
    {
        public int Line;   // 1-based
        public int Col;    // 1-based UTF-16 column in the original line
        public string Text = "";
        /// <summary>[start,end) UTF-16 offsets into Text.</summary>
        public int[][] Spans = new int[0][];
    }

    public sealed class FileHits
    {
        public string Path = "";
        public int Matches;
        public bool Truncated;
        public List<Hit> Hits = new List<Hit>();
    }

    public sealed class FilesEvent : EngineEvent
    {
        public List<FileHits> Files = new List<FileHits>();
    }

    public sealed class DoneEvent : EngineEvent
    {
        public override bool IsTerminal { get { return true; } }
        public long Files;
        public long Matches;
        public long LinesSent;
        public double ElapsedMs;
        public string Plan = "";
        public bool Cancelled;
    }

    public sealed class ErrorEvent : EngineEvent
    {
        public override bool IsTerminal { get { return true; } }
        public string Kind = "";
        public string Message = "";
    }

    public sealed class IndexProgressEvent : EngineEvent
    {
        public string Root = "";
        public long FilesDone;
        public long FilesTotal;
    }

    public sealed class IndexReadyEvent : EngineEvent
    {
        public override bool IsTerminal { get { return true; } }
        public string Root = "";
        public long Files;
        public double ElapsedMs;
    }

    public sealed class StatusEvent : EngineEvent
    {
        public override bool IsTerminal { get { return true; } }
        public bool Indexed;
        public long Files;
        public bool Building;
        public bool Loading;
    }

    public sealed class OkEvent : EngineEvent
    {
        public override bool IsTerminal { get { return true; } }
    }

    public sealed class UnknownEvent : EngineEvent
    {
        public string Ev = "";
    }

    // ------------------------------------------------------------------ parsing

    public static class ProtocolJson
    {
        /// <summary>Parses one protocol line. Returns null for blank or malformed lines.</summary>
        public static EngineEvent ParseEvent(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return null;
            Dictionary<string, object> d;
            try { d = MiniJson.Parse(line) as Dictionary<string, object>; }
            catch (FormatException) { return null; }
            if (d == null) return null;

            string ev = MiniJson.Str(d, "ev", null);
            if (ev == null) return null;

            EngineEvent result;
            switch (ev)
            {
                case "files": result = ParseFiles(d); break;
                case "done":
                    result = new DoneEvent
                    {
                        Files = MiniJson.Long(d, "files"),
                        Matches = MiniJson.Long(d, "matches"),
                        LinesSent = MiniJson.Long(d, "lines_sent"),
                        ElapsedMs = MiniJson.Dbl(d, "elapsed_ms"),
                        Plan = MiniJson.Str(d, "plan"),
                        Cancelled = MiniJson.Bool(d, "cancelled"),
                    };
                    break;
                case "error":
                    result = new ErrorEvent { Kind = MiniJson.Str(d, "kind"), Message = MiniJson.Str(d, "message") };
                    break;
                case "index_progress":
                    result = new IndexProgressEvent
                    {
                        Root = MiniJson.Str(d, "root"),
                        FilesDone = MiniJson.Long(d, "files_done"),
                        FilesTotal = MiniJson.Long(d, "files_total"),
                    };
                    break;
                case "index_ready":
                    result = new IndexReadyEvent
                    {
                        Root = MiniJson.Str(d, "root"),
                        Files = MiniJson.Long(d, "files"),
                        ElapsedMs = MiniJson.Dbl(d, "elapsed_ms"),
                    };
                    break;
                case "status":
                    result = new StatusEvent
                    {
                        Indexed = MiniJson.Bool(d, "indexed"),
                        Files = MiniJson.Long(d, "files"),
                        Building = MiniJson.Bool(d, "building"),
                        Loading = MiniJson.Bool(d, "loading"),
                    };
                    break;
                case "ok": result = new OkEvent(); break;
                default: result = new UnknownEvent { Ev = ev }; break;
            }

            object idv;
            if (d.TryGetValue("id", out idv) && idv is double) result.Id = (int)(double)idv;
            return result;
        }

        private static FilesEvent ParseFiles(Dictionary<string, object> d)
        {
            var fe = new FilesEvent();
            var files = MiniJson.List(d, "files");
            if (files == null) return fe;
            foreach (object fo in files)
            {
                var fd = fo as Dictionary<string, object>;
                if (fd == null) continue;
                var f = new FileHits
                {
                    Path = MiniJson.Str(fd, "path"),
                    Matches = MiniJson.Int(fd, "matches"),
                    Truncated = MiniJson.Bool(fd, "truncated"),
                };
                var hits = MiniJson.List(fd, "hits");
                if (hits != null)
                {
                    foreach (object ho in hits)
                    {
                        var hd = ho as Dictionary<string, object>;
                        if (hd == null) continue;
                        var h = new Hit
                        {
                            Line = MiniJson.Int(hd, "line"),
                            Col = MiniJson.Int(hd, "col"),
                            Text = MiniJson.Str(hd, "text"),
                        };
                        var spans = MiniJson.List(hd, "spans");
                        if (spans != null)
                        {
                            var arr = new List<int[]>(spans.Count);
                            foreach (object so in spans)
                            {
                                var sp = so as List<object>;
                                if (sp != null && sp.Count >= 2 && sp[0] is double && sp[1] is double)
                                    arr.Add(new[] { (int)(double)sp[0], (int)(double)sp[1] });
                            }
                            h.Spans = arr.ToArray();
                        }
                        f.Hits.Add(h);
                    }
                }
                fe.Files.Add(f);
            }
            return fe;
        }
    }
}
