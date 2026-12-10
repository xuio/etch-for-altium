using System.Text.Json.Nodes;

namespace Etch.ProviderData;

/// <summary>INSPECT-DIRTY: watches a document's modified flag during a read-only walk and records, once, the first
/// primitive (index, object id) and getter step after which the flag became set. Evidence only: it never clears the
/// flag; the read-only guard still fails the read.</summary>
public sealed class ModifiedFlagProbe
{
    public const string EvidenceKey = "first_modified_flag_step";
    private readonly Func<bool> modified;
    private readonly Action<string, JsonNode?> note;
    private string? previous;

    public ModifiedFlagProbe(Func<bool> modified, Action<string, JsonNode?> note)
    {
        this.modified = modified;
        this.note = note;
    }

    public bool Fired { get; private set; }

    /// <summary>Call after each read step; the first call that sees the flag set records where it happened.</summary>
    public void Check(int index, int objectId, string step)
    {
        if (Fired)
            return;
        var here = index + ":" + step;
        if (!modified())
        {
            previous = here;
            return;
        }
        Fired = true;
        note(EvidenceKey, new JsonObject
        {
            ["primitive_index"] = index,
            ["object_id"] = objectId,
            ["step"] = step,
            ["last_clean_step"] = previous
        });
    }
}
