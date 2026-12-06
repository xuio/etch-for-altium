using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Etch.AltiumSurface;

/// <summary>One Altium API item. Absent fields do not apply to the kind (format A of the compatibility contract;
/// arity is written only for generic methods, via only for reflect items).</summary>
public sealed record SurfaceItem(string K, string? Asm = null, string? Type = null, string? Name = null, string[]? Params = null,
    string? Ret = null, string? Value = null, string? Iid = null, string? Via = null, int Arity = 0)
{
    internal static readonly JsonWriterOptions Writer = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public string Canonical()
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, Writer)) Write(w);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    // Keys in ordinal order.
    public void Write(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        if (Arity > 0) w.WriteNumber("arity", Arity);
        if (Asm != null) w.WriteString("asm", Asm);
        if (Iid != null) w.WriteString("iid", Iid);
        w.WriteString("k", K);
        if (Name != null) w.WriteString("name", Name);
        if (Params != null) { w.WriteStartArray("params"); foreach (var p in Params) w.WriteStringValue(p); w.WriteEndArray(); }
        if (Ret != null) w.WriteString("ret", Ret);
        if (Type != null) w.WriteString("type", Type);
        if (Value != null) w.WriteString("value", Value);
        if (Via != null) w.WriteString("via", Via);
        w.WriteEndObject();
    }

    public static SurfaceItem Read(JsonElement e) => new(
        e.GetProperty("k").GetString()!,
        S(e, "asm"), S(e, "type"), S(e, "name"),
        e.TryGetProperty("params", out var p) ? p.EnumerateArray().Select(x => x.GetString()!).ToArray() : null,
        S(e, "ret"), S(e, "value"), S(e, "iid"), S(e, "via"),
        e.TryGetProperty("arity", out var a) ? a.GetInt32() : 0);

    static string? S(JsonElement e, string k) => e.TryGetProperty(k, out var v) ? v.GetString() : null;
}

public sealed record SurfaceDocument(string AltiumVersion, SortedDictionary<string, string> ModulesSha256, List<SurfaceItem> Items,
    Dictionary<string, List<int>> Actions, List<int> Host, List<string> OverlayOnly)
{
    public const string Schema = "org.etch.altium-surface";
    public const string ResourceName = "Etch.AltiumSurface.json.gz";

    /// <summary>Canonical JSON: sorted keys, no timestamps, one line per item and per action (diff-friendly).</summary>
    public byte[] ToJson()
    {
        var sb = new StringBuilder();
        sb.Append("{\"actions\":{");
        var first = true;
        foreach (var (action, idx) in Actions.OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            sb.Append(first ? "\n" : ",\n").Append(JsonSerializer.Serialize(action, Opts)).Append(':').Append('[').Append(string.Join(",", idx)).Append(']');
            first = false;
        }
        sb.Append("},\n\"compiled_against\":{\"altium_version\":").Append(JsonSerializer.Serialize(AltiumVersion, Opts)).Append(",\"modules_sha256\":{");
        sb.Append(string.Join(",", ModulesSha256.Select(kv => JsonSerializer.Serialize(kv.Key, Opts) + ":" + JsonSerializer.Serialize(kv.Value, Opts))));
        sb.Append("}},\n\"host\":[").Append(string.Join(",", Host)).Append("],\n\"items\":[");
        sb.Append(string.Join(",", Items.Select(i => "\n" + i.Canonical())));
        sb.Append("],\n\"overlay_only\":[").Append(string.Join(",", OverlayOnly.Select(x => JsonSerializer.Serialize(x, Opts))));
        sb.Append("],\n\"schema\":\"").Append(Schema).Append("\",\n\"version\":1}\n");
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    static readonly JsonSerializerOptions Opts = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static SurfaceDocument Parse(byte[] json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (r.GetProperty("schema").GetString() != Schema || r.GetProperty("version").GetInt32() != 1)
            throw new InvalidDataException("not an org.etch.altium-surface version 1 document");
        var ca = r.GetProperty("compiled_against");
        return new SurfaceDocument(
            ca.GetProperty("altium_version").GetString()!,
            new SortedDictionary<string, string>(ca.GetProperty("modules_sha256").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!), StringComparer.Ordinal),
            r.GetProperty("items").EnumerateArray().Select(SurfaceItem.Read).ToList(),
            r.GetProperty("actions").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.EnumerateArray().Select(x => x.GetInt32()).ToList(), StringComparer.Ordinal),
            r.GetProperty("host").EnumerateArray().Select(x => x.GetInt32()).ToList(),
            r.TryGetProperty("overlay_only", out var o) ? o.EnumerateArray().Select(x => x.GetString()!).ToList() : []);
    }

    /// <summary>gzip with a fixed header (no file name, mtime 0, OS byte 255) so the bytes depend only on the JSON.</summary>
    public static byte[] Gzip(byte[] data)
    {
        using var ms = new MemoryStream();
        ms.Write([0x1f, 0x8b, 8, 0, 0, 0, 0, 0, 0, 0xff]);
        using (var d = new DeflateStream(ms, CompressionLevel.SmallestSize, leaveOpen: true)) d.Write(data);
        Span<byte> tail = stackalloc byte[8];
        BitConverter.TryWriteBytes(tail[..4], Crc32(data));
        BitConverter.TryWriteBytes(tail[4..], (uint)data.Length);
        ms.Write(tail);
        return ms.ToArray();
    }

    static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++) crc = (crc >> 1) ^ (0xEDB88320u & (uint)-(int)(crc & 1));
        }
        return ~crc;
    }

    public static byte[] Gunzip(byte[] gz)
    {
        using var input = new GZipStream(new MemoryStream(gz), CompressionMode.Decompress);
        using var ms = new MemoryStream();
        input.CopyTo(ms);
        return ms.ToArray();
    }
}
