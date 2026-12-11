using System.Runtime.InteropServices;

namespace Etch.Plugin;

/// <summary>Marks a member that depends on reverse-engineered, non-SDK Altium internals (probe branch only).</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
internal sealed class TuneOptionalReAttribute(string surface) : Attribute
{
    public string Surface { get; } = surface;
    public string Fallback { get; init; } = "";
}

/// <summary>
/// PROBE ONLY (TUNE-HOOK2, ruling main 18:09 under H100 + H229): calls the routine behind the interactive
/// length-tuning click (TAccordionMakerEventHandler: OnStart = PrepareTracks + OnStart, mouse move = SetX/SetY +
/// UpdateObject, OnSuccess = CommitChanges + CommitTracksChange) on an accordion smart union made through the SDK.
/// Pointer route (static RE of Advpcb 26.12.2, TUNE-HOOK1/2): IPCB_Accordion COM pointer - 0xc0 = TAccordionObjectAdapter;
/// its field +0x20 = TAbstractAccordionObject; that object's field +8 = the internal interface
/// c9dd54e4-7fb8-5c23-84c6-4ef7ef9c18e8 (TAbstractAccordionObjectImplementationAdapter + 0x70, whose field +0x28 is the
/// TAbstractAccordionObjectImplementation). Every pointer is read with ReadProcessMemory (a bad pointer is an error, not
/// a fault), every object is identified by its Delphi VMT class chain, every slot thunk must be "add rcx,-0x70" inside
/// ADVPCB's image, and the Altium build must be 26.12.2.x; anything else fails closed. No memory writes: only the
/// called methods change state.
/// </summary>
[TuneOptionalRe("advpcb.accordion.c9dd54e4", Fallback = "fail closed: TUNE_HOOK_* error, no call made")]
internal static class TuneHook
{
    internal const int SlotSetX = 0xfa0, SlotSetY = 0xfa8, SlotPrepareTracks = 0x10a0, SlotCommitTracksChange = 0x10a8,
        SlotOnStart = 0x11d0, SlotCommitChanges = 0x11d8, SlotUpdateObject = 0x11e8;
    static readonly int[] Slots = [SlotSetX, SlotSetY, SlotPrepareTracks, SlotCommitTracksChange, SlotOnStart, SlotCommitChanges, SlotUpdateObject];
    static readonly Guid AccordionIid = new("ca18f5e3-3da1-4608-9042-ec1ab243eea8");

    internal sealed record Route(IntPtr Intf, IntPtr Vtable, object Evidence);

    [StructLayout(LayoutKind.Sequential)]
    struct ModuleInfo { public IntPtr Base; public uint Size; public IntPtr Entry; }
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandleW(string name);
    [DllImport("kernel32")] static extern IntPtr GetCurrentProcess();
    [DllImport("psapi")] static extern bool GetModuleInformation(IntPtr process, IntPtr module, out ModuleInfo info, uint size);
    [DllImport("kernel32", SetLastError = true)] static extern bool ReadProcessMemory(IntPtr process, IntPtr address, byte[] buffer, IntPtr size, out IntPtr read);

    static byte[] Bytes(IntPtr address, int count)
    {
        var buffer = new byte[count];
        if (address == IntPtr.Zero || !ReadProcessMemory(GetCurrentProcess(), address, buffer, count, out var read) || read != count)
            throw new ApiException(422, "TUNE_HOOK_BAD_POINTER", $"unreadable 0x{address:x}");
        return buffer;
    }

    static IntPtr Ptr(IntPtr address) => (IntPtr)BitConverter.ToInt64(Bytes(address, 8));

    static (long Base, long End) Advpcb()
    {
        var module = GetModuleHandleW("ADVPCB.DLL");
        if (module == IntPtr.Zero || !GetModuleInformation(GetCurrentProcess(), module, out var info, (uint)Marshal.SizeOf<ModuleInfo>()))
            throw new ApiException(422, "TUNE_HOOK_NO_ADVPCB", "ADVPCB.DLL not loaded");
        return ((long)info.Base, (long)info.Base + info.Size);
    }

    /// <summary>Delphi class chain of the object at <paramref name="obj"/> (vmtClassName -0x88, vmtParent -0x78).</summary>
    static List<string> Chain(IntPtr obj, (long Base, long End) image)
    {
        var names = new List<string>();
        var vmt = Ptr(obj);
        while (vmt != IntPtr.Zero && names.Count < 16)
        {
            if ((long)vmt < image.Base || (long)vmt >= image.End)
            {
                names.Add("<outside ADVPCB>");
                break;
            }
            var text = Ptr(vmt - 0x88);
            var length = Bytes(text, 1)[0];
            names.Add(System.Text.Encoding.ASCII.GetString(Bytes(text + 1, length)));
            var parent = Ptr(vmt - 0x78);
            vmt = parent == IntPtr.Zero ? IntPtr.Zero : Ptr(parent);
        }
        return names;
    }

    static void Require(List<string> chain, string name, string what)
    {
        if (!chain.Contains(name))
            throw new ApiException(422, "TUNE_HOOK_IDENTITY", $"{what} is not a {name}: {string.Join(" < ", chain.Take(4))}");
    }

    /// <summary>Walks from the SDK accordion to the internal interface with every identity check; throws before any call.</summary>
    internal static Route Walk(object accordion)
    {
        var file = System.Diagnostics.FileVersionInfo.GetVersionInfo(Environment.ProcessPath!);
        var version = $"{file.FileMajorPart}.{file.FileMinorPart}.{file.FileBuildPart}.{file.FilePrivatePart}";
        if (!version.StartsWith("26.12.2.", StringComparison.Ordinal))
            throw new ApiException(422, "TUNE_HOOK_BUILD", "route is mapped for 26.12.2.x only, running " + version);
        var image = Advpcb();
        var unknown = Marshal.GetIUnknownForObject(accordion);
        IntPtr intf;
        try
        {
            var iid = AccordionIid;
            if (Marshal.QueryInterface(unknown, ref iid, out intf) != 0 || intf == IntPtr.Zero)
                throw new ApiException(422, "TUNE_HOOK_NO_INTERFACE", "QueryInterface(IPCB_Accordion) failed");
        }
        finally { Marshal.Release(unknown); }
        // The adapter lives as long as the union; the probe holds the RCW for the whole call.
        Marshal.Release(intf);
        var adapter = intf - 0xc0;
        var adapterChain = Chain(adapter, image);
        Require(adapterChain, "TAccordionObjectAdapter", "IPCB_Accordion - 0xc0");
        var inner = Ptr(adapter + 0x20);
        var innerChain = Chain(inner, image);
        Require(innerChain, "TAbstractAccordionObject", "adapter+0x20");
        var internalIntf = Ptr(inner + 8);
        var implAdapter = internalIntf - 0x70;
        var implAdapterChain = Chain(implAdapter, image);
        Require(implAdapterChain, "TAbstractAccordionObjectImplementationAdapter", "object+8 - 0x70");
        var impl = Ptr(implAdapter + 0x28);
        var implChain = Chain(impl, image);
        Require(implChain, "TAbstractAccordionObjectImplementation", "implementation adapter+0x28");
        var vtable = Ptr(internalIntf);
        if ((long)vtable < image.Base || (long)vtable >= image.End)
            throw new ApiException(422, "TUNE_HOOK_IDENTITY", "c9dd54e4 vtable outside ADVPCB");
        foreach (var slot in Slots)
        {
            var thunk = Ptr(vtable + slot);
            var code = Bytes(thunk, 4);
            if ((long)thunk < image.Base || (long)thunk >= image.End || code[0] != 0x48 || code[1] != 0x83 || code[2] != 0xc1 || code[3] != 0x90)
                throw new ApiException(422, "TUNE_HOOK_IDENTITY", $"slot 0x{slot:x} thunk is not add rcx,-0x70 inside ADVPCB");
        }
        var rva = (long)vtable - image.Base;
        return new Route(internalIntf, vtable, new
        {
            altium = version, adapter = adapterChain[0], inner = innerChain[0], impl_adapter = implAdapterChain[0], impl = implChain[0],
            vtable_rva = "0x" + rva.ToString("x"), x = BitConverter.ToInt32(Bytes(impl + 0x1b0, 4)), y = BitConverter.ToInt32(Bytes(impl + 0x1b4, 4))
        });
    }

    /// <summary>Calls one c9dd54e4 slot (safecall: HRESULT(this[, int])); returns the HRESULT.</summary>
    internal static unsafe int Call(Route route, int slot, int? value = null)
    {
        if (Array.IndexOf(Slots, slot) < 0)
            throw new ApiException(400, "TUNE_HOOK_SLOT", "slot not mapped: 0x" + slot.ToString("x"));
        var target = Ptr(route.Vtable + slot);
        // x64: one calling convention (Delphi safecall = HRESULT in eax, this in rcx, int in edx).
        return value is { } v
            ? ((delegate* unmanaged<IntPtr, int, int>)target)(route.Intf, v)
            : ((delegate* unmanaged<IntPtr, int>)target)(route.Intf);
    }

    /// <summary>Current X/Y in the implementation (fields +0x1b0/+0x1b4, written by SetX/SetY).</summary>
    internal static (int X, int Y) Point(Route route)
    {
        var impl = Ptr(route.Intf - 0x70 + 0x28);
        return (BitConverter.ToInt32(Bytes(impl + 0x1b0, 4)), BitConverter.ToInt32(Bytes(impl + 0x1b4, 4)));
    }
}
