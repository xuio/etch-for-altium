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
        spec["identifier"] = rawText;
        spec.Remove("description");
        return spec;
    }

    internal static string ParameterUniqueId(JsonObject encoded)
    {
        encoded.Remove("unique_id");
        return "parameter:" + ProviderDocuments.Hash(encoded)[..16];
    }
}
