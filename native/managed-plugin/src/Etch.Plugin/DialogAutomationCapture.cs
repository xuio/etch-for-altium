using System.Windows.Automation;

namespace Etch.Plugin;

/// <summary>
/// UI Automation capture shared by the dialog monitor (host) and the action dialog driver (Worker),
/// so both see the same element list for the same window. A single <c>FindAll(Descendants)</c> is
/// tried first; if UIA fails for any one element (seen on the Variant Manager:
/// <c>COMException 0x80004005 "Could not open the process token"</c>), the tree is walked element by
/// element and only the failing elements are skipped. Without this, one unreadable element emptied
/// the whole capture on one side, the two structural fingerprints disagreed and a declared dialog
/// was never delegated.
/// </summary>
internal static class DialogAutomationCapture
{
    internal sealed record Element(string Path, string ControlType, string ClassName, string Name, string AutomationId, string FrameworkId, AutomationElement Native);

    private const int MaximumElements = 5000;

    /// <summary>All descendants of <paramref name="window"/>; status is "ok", "partial:&lt;skipped&gt;" or "unavailable:&lt;error&gt;".</summary>
    internal static (string Status, Element[] Elements) Descendants(nint window)
    {
        AutomationElement root;
        try { root = AutomationElement.FromHandle(window); }
        catch (Exception error) { return ("unavailable:" + error.GetType().Name, []); }
        try
        {
            var all = root.FindAll(TreeScope.Descendants, Condition.TrueCondition);
            var elements = new List<Element>(all.Count);
            for (var index = 0; index < all.Count && index < MaximumElements; index++)
                elements.Add(Describe(index.ToString(), all[index]));
            return ("ok", elements.ToArray());
        }
        catch (Exception) { return Walk(root); }
    }

    private static (string Status, Element[] Elements) Walk(AutomationElement root)
    {
        var walker = TreeWalker.RawViewWalker;
        var elements = new List<Element>();
        var skipped = 0;
        // Preorder, the same order FindAll(Descendants) returns.
        var stack = new Stack<AutomationElement>();
        foreach (var child in Enumerable.Reverse(Children(walker, root, ref skipped)))
            stack.Push(child);
        while (stack.Count > 0 && elements.Count < MaximumElements)
        {
            var current = stack.Pop();
            try { elements.Add(Describe(elements.Count.ToString(), current)); }
            catch (Exception) { skipped++; continue; }
            foreach (var child in Enumerable.Reverse(Children(walker, current, ref skipped)))
                stack.Push(child);
        }
        return (skipped == 0 ? "ok" : "partial:" + skipped, elements.ToArray());
    }

    private static List<AutomationElement> Children(TreeWalker walker, AutomationElement parent, ref int skipped)
    {
        var children = new List<AutomationElement>();
        try
        {
            for (var child = walker.GetFirstChild(parent); child is not null && children.Count < MaximumElements; child = walker.GetNextSibling(child))
                children.Add(child);
        }
        catch (Exception) { skipped++; }
        return children;
    }

    private static Element Describe(string path, AutomationElement element)
    {
        var current = element.Current;
        var automationId = current.AutomationId ?? "";
        // Runtime-generated numeric ids are not stable names.
        if (long.TryParse(automationId, out var numeric) && numeric > ushort.MaxValue)
            automationId = "";
        return new(path, current.ControlType.ProgrammaticName, current.ClassName ?? "", current.Name ?? "", automationId, current.FrameworkId ?? "", element);
    }
}
