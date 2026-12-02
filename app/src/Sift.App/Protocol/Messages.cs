using System.Text.Json.Serialization;

namespace Sift.App.Protocol;

// ---------------------------------------------------------------------------
// Requests (frontend -> engine). Property order matches docs/DESIGN.md section 3.
// ---------------------------------------------------------------------------

public abstract record EngineCommand
{
    [JsonPropertyOrder(-2)]
    [JsonPropertyName("id")] public int Id { get; init; }

    [JsonIgnore] public abstract string Name { get; }
}

public sealed record OpenFolderCommand : EngineCommand
{
    [JsonPropertyOrder(-1)] [JsonPropertyName("cmd")] public string Cmd => "open_folder";
    [JsonIgnore] public override string Name => "open_folder";
    [JsonPropertyName("root")] public string Root { get; init; } = "";
    [JsonPropertyName("include")] public string Include { get; init; } = "";
    [JsonPropertyName("skip")] public string Skip { get; init; } = "";
}

public sealed record SearchCommand : EngineCommand
{
    [JsonPropertyOrder(-1)] [JsonPropertyName("cmd")] public string Cmd => "search";
    [JsonIgnore] public override string Name => "search";
    [JsonPropertyName("root")] public string Root { get; init; } = "";
    [JsonPropertyName("query")] public string Query { get; init; } = "";
    [JsonPropertyName("case")] public bool Case { get; init; }
    [JsonPropertyName("word")] public bool Word { get; init; }
    [JsonPropertyName("regex")] public bool Regex { get; init; }
    [JsonPropertyName("include")] public string Include { get; init; } = "";
    [JsonPropertyName("skip")] public string Skip { get; init; } = "";
    [JsonPropertyName("max_per_file")] public int MaxPerFile { get; init; } = 1000;
    [JsonPropertyName("max_total")] public int MaxTotal { get; init; } = 50000;
}

public sealed record CancelCommand : EngineCommand
{
    [JsonPropertyOrder(-1)] [JsonPropertyName("cmd")] public string Cmd => "cancel";
    [JsonIgnore] public override string Name => "cancel";
    [JsonPropertyName("target")] public int Target { get; init; }
}

public sealed record StatusCommand : EngineCommand
{
    [JsonPropertyOrder(-1)] [JsonPropertyName("cmd")] public string Cmd => "status";
    [JsonIgnore] public override string Name => "status";
}

/// <summary>
/// "cache_dir": null is written explicitly (engine default). preload / persist were added to the
/// protocol after the original sample (see DESIGN.md, "Caching and memory"); they come last.
/// </summary>
public sealed record ConfigureCommand : EngineCommand
{
    [JsonPropertyOrder(-1)] [JsonPropertyName("cmd")] public string Cmd => "configure";
    [JsonIgnore] public override string Name => "configure";
    [JsonPropertyName("cache_enabled")] public bool CacheEnabled { get; init; } = true;
    [JsonPropertyName("cache_dir")] public string? CacheDir { get; init; }
    [JsonPropertyName("disk_limit_mb")] public long DiskLimitMb { get; init; } = 1024;
    [JsonPropertyName("memory_limit_mb")] public long MemoryLimitMb { get; init; } = 2048;
    [JsonPropertyName("threads")] public int Threads { get; init; }
    [JsonPropertyName("zstd_level")] public int ZstdLevel { get; init; } = 3;
    [JsonPropertyName("preload")] public bool Preload { get; init; } = true;
    [JsonPropertyName("persist")] public bool Persist { get; init; } = true;
}

public sealed record ClearCacheCommand : EngineCommand
{
    [JsonPropertyOrder(-1)] [JsonPropertyName("cmd")] public string Cmd => "clear_cache";
    [JsonIgnore] public override string Name => "clear_cache";
}

public sealed record ShutdownCommand : EngineCommand
{
    [JsonPropertyOrder(-1)] [JsonPropertyName("cmd")] public string Cmd => "shutdown";
    [JsonIgnore] public override string Name => "shutdown";
}

// ---------------------------------------------------------------------------
// Events (engine -> frontend)
// ---------------------------------------------------------------------------

public abstract record EngineEvent
{
    [JsonPropertyName("id")] public int? Id { get; set; }

    /// <summary>True when this event ends the request it belongs to.</summary>
    [JsonIgnore] public virtual bool IsTerminal => false;
}

public sealed record Hit
{
    [JsonPropertyName("line")] public int Line { get; set; }
    [JsonPropertyName("col")] public int Col { get; set; }
    [JsonPropertyName("text")] public string Text { get; set; } = "";
    /// <summary>[start,end) UTF-16 offsets into <see cref="Text"/>.</summary>
    [JsonPropertyName("spans")] public int[][] Spans { get; set; } = Array.Empty<int[]>();
}

public sealed record FileHits
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("matches")] public int Matches { get; set; }
    [JsonPropertyName("truncated")] public bool Truncated { get; set; }
    [JsonPropertyName("hits")] public List<Hit> Hits { get; set; } = new();
}

public sealed record FilesEvent : EngineEvent
{
    [JsonPropertyName("files")] public List<FileHits> Files { get; set; } = new();
}

public sealed record DoneEvent : EngineEvent
{
    public override bool IsTerminal => true;
    [JsonPropertyName("files")] public long Files { get; set; }
    [JsonPropertyName("matches")] public long Matches { get; set; }
    [JsonPropertyName("lines_sent")] public long LinesSent { get; set; }
    [JsonPropertyName("elapsed_ms")] public double ElapsedMs { get; set; }
    [JsonPropertyName("plan")] public string Plan { get; set; } = "";
    [JsonPropertyName("candidates")] public long Candidates { get; set; }
    [JsonPropertyName("total_chunks")] public long TotalChunks { get; set; }
    [JsonPropertyName("cancelled")] public bool Cancelled { get; set; }
}

public sealed record ErrorEvent : EngineEvent
{
    public override bool IsTerminal => true;
    [JsonPropertyName("message")] public string Message { get; set; } = "";
    /// <summary>"query" (bad regex etc.), "protocol", or anything else the engine adds.
    /// The client also synthesizes kind "engine" when the process dies.</summary>
    [JsonPropertyName("kind")] public string Kind { get; set; } = "";
}

public sealed record IndexProgressEvent : EngineEvent
{
    [JsonPropertyName("root")] public string Root { get; set; } = "";
    [JsonPropertyName("files_done")] public long FilesDone { get; set; }
    [JsonPropertyName("files_total")] public long FilesTotal { get; set; }
}

public sealed record IndexReadyEvent : EngineEvent
{
    public override bool IsTerminal => true;
    [JsonPropertyName("root")] public string Root { get; set; } = "";
    [JsonPropertyName("files")] public long Files { get; set; }
    [JsonPropertyName("raw_bytes")] public long RawBytes { get; set; }
    [JsonPropertyName("disk_bytes")] public long DiskBytes { get; set; }
    [JsonPropertyName("tokens")] public long Tokens { get; set; }
    [JsonPropertyName("chunks")] public long Chunks { get; set; }
    [JsonPropertyName("elapsed_ms")] public double ElapsedMs { get; set; }
}

public sealed record StatusEvent : EngineEvent
{
    public override bool IsTerminal => true;
    [JsonPropertyName("root")] public string? Root { get; set; }
    [JsonPropertyName("indexed")] public bool Indexed { get; set; }
    [JsonPropertyName("files")] public long Files { get; set; }
    [JsonPropertyName("raw_bytes")] public long RawBytes { get; set; }
    [JsonPropertyName("disk_bytes")] public long DiskBytes { get; set; }
    [JsonPropertyName("memory_bytes")] public long MemoryBytes { get; set; }
    [JsonPropertyName("disk_usage_bytes")] public long DiskUsageBytes { get; set; }
    [JsonPropertyName("building")] public bool Building { get; set; }
}

public sealed record OkEvent : EngineEvent
{
    public override bool IsTerminal => true;
}

/// <summary>An event name this client does not know (forward compatibility). Ignored by consumers.</summary>
public sealed record UnknownEvent : EngineEvent
{
    public string Ev { get; set; } = "";
    public string Raw { get; set; } = "";
}
