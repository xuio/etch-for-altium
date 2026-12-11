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
/// Pointer route (static RE of Advpcb 26.12.2, TUNE-HOOK1/2): IPCB_Accordion COM pointer - N = TAccordionObjectAdapter
/// (N from the interface's IMT thunk "add rcx,-N"; TUNE-HOOK3 showed the static 0xc0 was wrong for the live pointer);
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

    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern bool GetModuleHandleExW(uint flags, IntPtr address, out IntPtr module);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] static extern uint GetModuleFileNameW(IntPtr module, char[] name, uint size);

    /// <summary>TUNE-HOOK4: read-only trace of one walk hop (address, owning module + rva, 16 bytes); never throws.</summary>
    static void Hop(List<object>? hops, string what, IntPtr address)
    {
        if (hops is null) return;
        var buffer = new byte[16];
        var ok = address != IntPtr.Zero && ReadProcessMemory(GetCurrentProcess(), address, buffer, 16, out var read) && read == 16;
        string where = "none";
        if (address != IntPtr.Zero && GetModuleHandleExW(0x6, address, out var module) && module != IntPtr.Zero)
        {
            var name = new char[260];
            var length = GetModuleFileNameW(module, name, 260);
            where = System.IO.Path.GetFileName(new string(name, 0, (int)length)) + "+0x" + ((long)address - (long)module).ToString("x");
        }
        hops.Add(new { hop = what, addr = "0x" + ((long)address).ToString("x"), module = where, bytes = ok ? Convert.ToHexString(buffer).ToLowerInvariant() : "unreadable" });
    }

    static (long Base, long End) Advpcb()
    {
        var module = GetModuleHandleW("ADVPCB.DLL");
        if (module == IntPtr.Zero || !GetModuleInformation(GetCurrentProcess(), module, out var info, (uint)Marshal.SizeOf<ModuleInfo>()))
            throw new ApiException(422, "TUNE_HOOK_NO_ADVPCB", "ADVPCB.DLL not loaded");
        return ((long)info.Base, (long)info.Base + info.Size);
    }

    static bool Inside(IntPtr address, (long Base, long End) image) => (long)address >= image.Base && (long)address < image.End;

    /// <summary>Delphi class chain of the object at <paramref name="obj"/> (vmtSelfPtr -0xc8 (Delphi XE+ x64; -0xb0 is vmtInitTable) must point back to the VMT
    /// before vmtClassName -0x88 / vmtParent -0x78 are read).</summary>
    static List<string> Chain(IntPtr obj, (long Base, long End) image, List<object>? hops = null, string what = "obj")
    {
        var names = new List<string>();
        Hop(hops, what, obj);
        var vmt = Ptr(obj);
        while (vmt != IntPtr.Zero && names.Count < 16)
        {
            Hop(hops, what + ".vmt-0xc8", vmt - 0xc8);
            if (!Inside(vmt, image))
            {
                names.Add("<outside ADVPCB>");
                break;
            }
            if (Ptr(vmt - 0xc8) != vmt)
            {
                names.Add("<not a VMT>");
                break;
            }
            var text = Ptr(vmt - 0x88);
            if (!Inside(text, image))
            {
                names.Add("<name outside ADVPCB>");
                break;
            }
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

    /// <summary>Object offset N of a Delphi interface pointer, decoded from its IMT thunk "add rcx,-N"
    /// (48 83 c1 ib or 48 81 c1 id); null when the slot is not such a thunk inside ADVPCB.</summary>
    static long? ThunkOffset(IntPtr vtable, int slot, (long Base, long End) image)
    {
        var thunk = Ptr(vtable + slot * 8);
        if (!Inside(thunk, image)) return null;
        var code = Bytes(thunk, 7);
        if (code[0] != 0x48 || code[2] != 0xc1) return null;
        return code[1] switch { 0x83 => -(long)(sbyte)code[3], 0x81 => -(long)BitConverter.ToInt32(code, 3), _ => null };
    }

    /// <summary>Walks from the SDK accordion to the internal interface with every identity check; throws before any call.
    /// TUNE-HOOK4: the adapter offset comes from the IPCB_Accordion IMT thunks (slots 0-2 must agree), not a constant;
    /// <paramref name="hops"/> receives every read hop, also when the walk fails.</summary>
    internal static Route Walk(object accordion, List<object>? hops = null)
    {
        var file = System.Diagnostics.FileVersionInfo.GetVersionInfo(Environment.ProcessPath!);
        var version = $"{file.FileMajorPart}.{file.FileMinorPart}.{file.FileBuildPart}.{file.FilePrivatePart}";
        if (!version.StartsWith("26.12.2.", StringComparison.Ordinal))
            throw new ApiException(422, "TUNE_HOOK_BUILD", "route is mapped for 26.12.2.x only, running " + version);
        var image = Advpcb();
        var unknown = Marshal.GetIUnknownForObject(accordion);
        IntPtr intf, typed;
        try
        {
            var iid = AccordionIid;
            if (Marshal.QueryInterface(unknown, ref iid, out intf) != 0 || intf == IntPtr.Zero)
                throw new ApiException(422, "TUNE_HOOK_NO_INTERFACE", "QueryInterface(IPCB_Accordion) failed");
            typed = Marshal.GetComInterfaceForObject(accordion, typeof(RT_PCB.IPCB_Accordion));
            Hop(hops, "IUnknown", unknown);
        }
        finally { Marshal.Release(unknown); }
        // The adapter lives as long as the union; the probe holds the RCW for the whole call.
        Marshal.Release(intf);
        Marshal.Release(typed);
        Hop(hops, "IPCB_Accordion(QI)", intf);
        Hop(hops, "IPCB_Accordion(GetComInterfaceForObject)", typed);
        if (typed != intf)
            throw new ApiException(422, "TUNE_HOOK_IDENTITY", $"QI 0x{(long)intf:x} != GetComInterfaceForObject 0x{(long)typed:x}");
        var imt = Ptr(intf);
        Hop(hops, "IPCB_Accordion.vtable", imt);
        if (!Inside(imt, image))
            throw new ApiException(422, "TUNE_HOOK_IDENTITY", "IPCB_Accordion vtable outside ADVPCB");
        var offsets = new long?[3];
        for (var slot = 0; slot < 3; slot++)
        {
            Hop(hops, $"IPCB_Accordion.thunk{slot}", Ptr(imt + slot * 8));
            offsets[slot] = ThunkOffset(imt, slot, image);
        }
        if (offsets[0] is not { } offset || offsets[1] != offset || offsets[2] != offset || offset <= 0)
            throw new ApiException(422, "TUNE_HOOK_IDENTITY", "IPCB_Accordion thunks disagree: " + string.Join(",", offsets.Select(o => o is { } v ? "0x" + v.ToString("x") : "none")));
        var adapter = intf - (nint)offset;
        var adapterChain = Chain(adapter, image, hops, "adapter");
        Require(adapterChain, "TAccordionObjectAdapter", $"IPCB_Accordion - 0x{offset:x}");
        var inner = Ptr(adapter + 0x20);
        var innerChain = Chain(inner, image, hops, "adapter+0x20");
        Require(innerChain, "TAbstractAccordionObject", "adapter+0x20");
        var internalIntf = Ptr(inner + 8);
        Hop(hops, "object+8(c9dd54e4)", internalIntf);
        var implAdapter = internalIntf - 0x70;
        var implAdapterChain = Chain(implAdapter, image, hops, "implAdapter");
        Require(implAdapterChain, "TAbstractAccordionObjectImplementationAdapter", "object+8 - 0x70");
        var impl = Ptr(implAdapter + 0x28);
        var implChain = Chain(impl, image, hops, "impl");
        Require(implChain, "TAbstractAccordionObjectImplementation", "implementation adapter+0x28");
        var vtable = Ptr(internalIntf);
        Hop(hops, "c9dd54e4.vtable", vtable);
        if (!Inside(vtable, image))
            throw new ApiException(422, "TUNE_HOOK_IDENTITY", "c9dd54e4 vtable outside ADVPCB");
        foreach (var slot in Slots)
        {
            var thunk = Ptr(vtable + slot);
            var code = Bytes(thunk, 4);
            if (!Inside(thunk, image) || code[0] != 0x48 || code[1] != 0x83 || code[2] != 0xc1 || code[3] != 0x90)
                throw new ApiException(422, "TUNE_HOOK_IDENTITY", $"slot 0x{slot:x} thunk is not add rcx,-0x70 inside ADVPCB");
        }
        var rva = (long)vtable - image.Base;
        return new Route(internalIntf, vtable, new
        {
            altium = version, accordion_offset = "0x" + offset.ToString("x"), adapter = adapterChain[0], inner = innerChain[0], impl_adapter = implAdapterChain[0], impl = implChain[0],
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
