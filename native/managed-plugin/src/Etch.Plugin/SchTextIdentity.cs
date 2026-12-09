using System.Text.Json.Nodes;
using Etch.ProviderData;

namespace Etch.Plugin;

/// <summary>Raw-text identity for schematic text-bearing records (shared with the Mac test tool).
/// Altium's IdentifierString and DescriptionString are evaluated: special strings such as =CurrentTime, =CurrentDate
/// or =DocumentFullPathAndName change between two reads of an unchanged sheet. The stored and hashed SCH IR spec of
/// a text-bearing record (ISch_Label family incl. parameters, net labels, power ports; ISch_TextFrame) therefore
/// carries the raw GetState_Text as its identifier and no description, the same rule as the script receipt keys
/// (ScriptReceiptCore.SchKey: raw text, never display/description strings).</summary>
internal static class SchTextIdentity
{
    internal static JsonObject Stabilize(JsonObject spec, string? rawText)
    {
        if (rawText is null)
            return spec;
        spec["identifier"] = ScriptReceiptCore.SchIdentity(spec["identifier"]?.ToString(), rawText);
        spec.Remove("description");
        return spec;
    }

    /// <summary>Schematic label kinds (SCH.TObjectId names) whose GetState_Text may hold special strings.</summary>
    internal static readonly string[] LabelKinds = ["eLabel", "eNetLabel", "ePowerObject"];

    /// <summary>Schematic text frame kinds (SCH.TObjectId names) whose GetState_Text may hold special strings.</summary>
    internal static readonly string[] FrameKinds = ["eTextFrame", "eNote"];

    /// <summary>Every kind whose SCH IR spec carries raw text: labels, frames and parameters (parameters are where
    /// the SCHIR-LIVE2 clock race showed up: =CurrentTime evaluated differently gave two addresses).</summary>
    internal static readonly string[] TextKinds = [.. LabelKinds, .. FrameKinds, "eParameter"];

    /// <summary>Kinds whose script receipt key (ScriptReceiptCore.SchKey) uses the raw stored text: every text kind plus
    /// designators and off-sheet connectors (ISch_Label family). Was SystemScriptActions.RawTextKinds (same set).</summary>
    internal static readonly string[] KeyKinds = [.. TextKinds, "eDesignator", "eCrossSheetConnector"];

    /// <summary>Applies <see cref="Stabilize"/> only to text kinds. The kind must come from Altium's object id:
    /// a .NET type test on an Altium COM object is always true (see AltiumCast).</summary>
    internal static JsonObject StabilizeKind(JsonObject spec, string? kind, string? rawText) =>
        IsTextKind(kind) ? Stabilize(spec, rawText) : spec;

    internal static bool IsTextKind(string? kind) => AltiumKindMatch.Matches(kind, TextKinds);

    internal static string ParameterUniqueId(JsonObject encoded)
    {
        encoded.Remove("unique_id");
        return "parameter:" + ProviderDocuments.Hash(encoded)[..16];
    }
}
