using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sift.App.Protocol;

[JsonSerializable(typeof(OpenFolderCommand))]
[JsonSerializable(typeof(SearchCommand))]
[JsonSerializable(typeof(CancelCommand))]
[JsonSerializable(typeof(StatusCommand))]
[JsonSerializable(typeof(ConfigureCommand))]
[JsonSerializable(typeof(ClearCacheCommand))]
[JsonSerializable(typeof(ShutdownCommand))]
[JsonSerializable(typeof(FilesEvent))]
[JsonSerializable(typeof(DoneEvent))]
[JsonSerializable(typeof(ErrorEvent))]
[JsonSerializable(typeof(IndexProgressEvent))]
[JsonSerializable(typeof(IndexReadyEvent))]
[JsonSerializable(typeof(StatusEvent))]
[JsonSerializable(typeof(OkEvent))]
internal sealed partial class ProtocolContext : JsonSerializerContext
{
}

/// <summary>JSON-lines encoding of the engine protocol (docs/DESIGN.md section 3).</summary>
public static class ProtocolJson
{
    // Relaxed escaping keeps non-ASCII text and characters like &lt; &gt; &amp; readable on the wire
    // (both forms are valid JSON).
    private static readonly ProtocolContext Ctx = new(new JsonSerializerOptions
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    });

    public static string Serialize(EngineCommand cmd) => cmd switch
    {
        OpenFolderCommand c => JsonSerializer.Serialize(c, Ctx.OpenFolderCommand),
        SearchCommand c => JsonSerializer.Serialize(c, Ctx.SearchCommand),
        CancelCommand c => JsonSerializer.Serialize(c, Ctx.CancelCommand),
        StatusCommand c => JsonSerializer.Serialize(c, Ctx.StatusCommand),
        ConfigureCommand c => JsonSerializer.Serialize(c, Ctx.ConfigureCommand),
        ClearCacheCommand c => JsonSerializer.Serialize(c, Ctx.ClearCacheCommand),
        ShutdownCommand c => JsonSerializer.Serialize(c, Ctx.ShutdownCommand),
        _ => throw new ArgumentException("unknown command " + cmd.GetType().Name),
    };

    /// <summary>
    /// Parse one protocol line. Returns null for blank or malformed lines. Unknown event names
    /// yield <see cref="UnknownEvent"/>. The "ev" discriminator is located with a cheap token scan
    /// (it is not the first property, so System.Text.Json polymorphism can't be used).
    /// </summary>
    public static EngineEvent? ParseEvent(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            string? ev = FindEv(line, out int? id);
            if (ev is null) return null;
            return ev switch
            {
                "files" => JsonSerializer.Deserialize(line, Ctx.FilesEvent),
                "done" => JsonSerializer.Deserialize(line, Ctx.DoneEvent),
                "error" => JsonSerializer.Deserialize(line, Ctx.ErrorEvent),
                "index_progress" => JsonSerializer.Deserialize(line, Ctx.IndexProgressEvent),
                "index_ready" => JsonSerializer.Deserialize(line, Ctx.IndexReadyEvent),
                "status" => JsonSerializer.Deserialize(line, Ctx.StatusEvent),
                "ok" => JsonSerializer.Deserialize(line, Ctx.OkEvent),
                _ => new UnknownEvent { Id = id, Ev = ev, Raw = line },
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? FindEv(string line, out int? id)
    {
        id = null;
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(line));
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
        string? ev = null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("ev"u8))
            {
                reader.Read();
                if (reader.TokenType == JsonTokenType.String) ev = reader.GetString();
            }
            else if (reader.ValueTextEquals("id"u8))
            {
                reader.Read();
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int v)) id = v;
            }
            else
            {
                reader.Read();
                reader.TrySkip();
            }
            if (ev is not null && id is not null) break;
        }
        return ev;
    }
}
