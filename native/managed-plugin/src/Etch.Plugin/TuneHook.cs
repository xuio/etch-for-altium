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
/// (live: the derived 54cd664a interface of TAccordionObjectImplementationAdapter at +0x78, whose base
/// TAbstractAccordionObjectImplementationAdapter holds c9dd54e4 at +0x70; offset N decoded from the IMT thunks; field +0x28 is
/// the TAbstractAccordionObjectImplementation). Every pointer is read with ReadProcessMemory (a bad pointer is an error, not
/// a fault), every object is identified by its Delphi VMT class chain, every slot thunk must be "add rcx,-N" inside
/// ADVPCB's image and jump to its mapped static RVA, and the Altium build must be 26.12.2.x; anything else fails closed. No memory writes: only the
/// called methods change state.
/// </summary>
[TuneOptionalRe("advpcb.accordion.c9dd54e4", Fallback = "fail closed: TUNE_HOOK_* error, no call made")]
internal static class TuneHook
{
    internal const int SlotSetX = 0xfa0, SlotSetY = 0xfb0, SlotPrepareTracks = 0x10a0, SlotCommitTracksChange = 0x10a8,
        SlotOnStart = 0x11d0, SlotCommitChanges = 0x11d8, SlotUpdateObject = 0x11e8, SlotRebuild = 0x1108, SlotCalculateAccordion = 0x11b8,
        SlotSetStartX = 0xf80, SlotSetStartY = 0xf90;
    static readonly int[] Slots = [SlotSetX, SlotSetY, SlotPrepareTracks, SlotCommitTracksChange, SlotOnStart, SlotCommitChanges, SlotUpdateObject,
        SlotRebuild, SlotCalculateAccordion, SlotSetStartX, SlotSetStartY];
    static readonly Guid AccordionIid = new("ca18f5e3-3da1-4608-9042-ec1ab243eea8");

    /// <summary>Static jmp target RVAs of the mapped slots in Advpcb 26.12.2 (same bodies in the c9dd54e4 IMT at +0x70 and the
    /// derived 54cd664a IMT of TAccordionObjectImplementationAdapter at +0x78; TUNE-HOOK5, re/hook5/cmp.out). Slots alternate
    /// get/set: 0xfa8 (0x486eb30) is GetY (stores impl+0x1b4 to [rdx]), SetY is 0xfb0 (0x486ebd0, writes impl+0x1b4); TUNE-HOOK6.</summary>
    static readonly Dictionary<int, long> SlotTargets = new()
    {
        [SlotSetX] = 0x486ea90, [SlotSetY] = 0x486ebd0, [SlotPrepareTracks] = 0x486ff80, [SlotCommitTracksChange] = 0x4870020,
        [SlotOnStart] = 0x48719e0, [SlotCommitChanges] = 0x4871a70, [SlotUpdateObject] = 0x4871bb0,
        // TUNE-HOOK7: slot names from the TAccordionObject wrappers (0x2b3e730 Rebuild -> 0x1108, 0x2b3f100 CalculateAccordion -> 0x11b8).
        // Native Rebuild (0x28f91c0): if impl+0x30 != nil: PrepareTracks(True); CalculateAccordion (0x28f71b0); CommitTracksChange.
        [SlotRebuild] = 0x4870810, [SlotCalculateAccordion] = 0x4871820,
        // TUNE-HOOK9: start point. CalculateAccordion hit-tests the board at impl+0x1a8/+0x1ac (0x157da10) for its source track; the
        // interactive Create (0x4874c10) sets start = click point, the API accordion never does. 0xf80/0xf90 write +0x1a8/+0x1ac.
        [SlotSetStartX] = 0x486e810, [SlotSetStartY] = 0x486e950,
    };

    internal sealed record Route(IntPtr Intf, IntPtr Vtable, long Offset, object Evidence);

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
    static long? ThunkOffset(IntPtr vtable, int slot, (long Base, long End) image) => Thunk(Ptr(vtable + slot * 8), image)?.Offset;

    /// <summary>Decodes "add rcx,-N" at <paramref name="thunk"/>; Next = address after the add (null outside ADVPCB).</summary>
    static (long Offset, IntPtr Next)? Thunk(IntPtr thunk, (long Base, long End) image)
    {
        if (!Inside(thunk, image)) return null;
        var code = Bytes(thunk, 7);
        if (code[0] != 0x48 || code[2] != 0xc1) return null;
        return code[1] switch
        {
            0x83 => (-(long)(sbyte)code[3], thunk + 4),
            0x81 => (-(long)BitConverter.ToInt32(code, 3), thunk + 7),
            _ => null,
        };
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
        // TUNE-HOOK5: object+8 is the derived 54cd664a interface of TAccordionObjectImplementationAdapter (+0x78), not c9dd54e4
        // (+0x70); decode the offset from its IMT thunks 0-2 like the adapter hop.
        var vtable = Ptr(internalIntf);
        Hop(hops, "object+8.vtable", vtable);
        if (!Inside(vtable, image))
            throw new ApiException(422, "TUNE_HOOK_IDENTITY", "object+8 vtable outside ADVPCB");
        var innerOffsets = new long?[3];
        for (var slot = 0; slot < 3; slot++)
        {
            Hop(hops, $"object+8.thunk{slot}", Ptr(vtable + slot * 8));
            innerOffsets[slot] = ThunkOffset(vtable, slot, image);
        }
        if (innerOffsets[0] is not { } implOffset || innerOffsets[1] != implOffset || innerOffsets[2] != implOffset || implOffset <= 0)
            throw new ApiException(422, "TUNE_HOOK_IDENTITY", "object+8 thunks disagree: " + string.Join(",", innerOffsets.Select(o => o is { } v ? "0x" + v.ToString("x") : "none")));
        var implAdapter = internalIntf - (nint)implOffset;
        var implAdapterChain = Chain(implAdapter, image, hops, "implAdapter");
        Require(implAdapterChain, "TAbstractAccordionObjectImplementationAdapter", $"object+8 - 0x{implOffset:x}");
        var impl = Ptr(implAdapter + 0x28);
        var implChain = Chain(impl, image, hops, "impl");
        Require(implChain, "TAbstractAccordionObjectImplementation", "implementation adapter+0x28");
        foreach (var slot in Slots)
        {
            var thunk = Ptr(vtable + slot);
            Hop(hops, $"slot 0x{slot:x}", thunk);
            if (Thunk(thunk, image) is not { } t || t.Offset != implOffset)
                throw new ApiException(422, "TUNE_HOOK_IDENTITY", $"slot 0x{slot:x} thunk is not add rcx,-0x{implOffset:x} inside ADVPCB");
            var jmp = Bytes(t.Next, 5);
            var target = jmp[0] == 0xe9 ? (long)t.Next + 5 + BitConverter.ToInt32(jmp, 1) - image.Base : -1;
            if (target != SlotTargets[slot])
                throw new ApiException(422, "TUNE_HOOK_IDENTITY", $"slot 0x{slot:x} jumps to rva 0x{target:x}, mapped 0x{SlotTargets[slot]:x}");
        }
        var rva = (long)vtable - image.Base;
        return new Route(internalIntf, vtable, implOffset, new
        {
            altium = version, accordion_offset = "0x" + offset.ToString("x"), impl_offset = "0x" + implOffset.ToString("x"), adapter = adapterChain[0], inner = innerChain[0], impl_adapter = implAdapterChain[0], impl = implChain[0],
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

    /// <summary>Pointer fields the native Rebuild/CalculateAccordion path reads (TUNE-HOOK7, Advpcb 26.12.2): +0x30 Rebuild gate,
    /// +0xd0 PrepareTracks source, +0x1a0 interface CalculateAccordion calls without a nil check, +0x148 primitive list, +0x1e0 track list.</summary>
    internal static object Fields(Route route)
    {
        var impl = Ptr(route.Intf - (nint)route.Offset + 0x28);
        string P(int o) => "0x" + ((long)Ptr(impl + o)).ToString("x");
        int I(int o) => BitConverter.ToInt32(Bytes(impl + o, 4));
        return new { gate_30 = P(0x30), source_d0 = P(0xd0), sink_1a0 = P(0x1a0), prims_148 = P(0x148), tracks_1e0 = P(0x1e0), prepared_204 = Bytes(impl + 0x204, 1)[0],
            start_x_1a8 = I(0x1a8), start_y_1ac = I(0x1ac), cursor_x_1b0 = I(0x1b0), cursor_y_1b4 = I(0x1b4), source_track_1c8 = P(0x1c8),
            restore_1b8 = P(0x1b8), path_1f0 = P(0x1f0) };
    }

    /// <summary>TUNE-HOOK14: the inputs of the maker-build gate in 0x4879110 (Advpcb 26.12.2). n = sink[0x160] (GetState_OldLength),
    /// len = drag 0x28f7de0: sink[0xd0] (ClipToTargetLength) ? sink[0xa0] (TargetLength) - n : 999990000; len &lt;= 0 or a start/end
    /// index of -1 in the +0x180 item scan (item flags 0x2b3d290/0x2b3d2e0) returns -1 and skips the build. Read-only getters only.</summary>
    internal static unsafe object Gate(Route route, object? settings)
    {
        var image = Advpcb();
        var impl = Ptr(route.Intf - (nint)route.Offset + 0x28);
        string H(IntPtr p) => "0x" + ((long)p).ToString("x");
        string Rva(IntPtr p) => Inside(p, image) ? "0x" + ((long)p - image.Base).ToString("x") : H(p);
        IntPtr Fn(long rva) => (IntPtr)(image.Base + rva);
        var sink = Ptr(impl + 0x1a0);
        string? settingsPtr = null;
        if (settings is not null)
        {
            var p = Marshal.GetComInterfaceForObject(settings, typeof(RT_PCB.IPCB_AccordionMakerSettings));
            settingsPtr = H(p);
            Marshal.Release(p);
        }
        object? sinkRead = null;
        int? target = null, old = null; bool? clip = null;
        if (sink != IntPtr.Zero)
        {
            var vt = Ptr(sink);
            int t = 0, o = 0; byte c = 0;
            var hrT = ((delegate* unmanaged<IntPtr, int*, int>)Ptr(vt + 0xa0))(sink, &t);
            var hrC = ((delegate* unmanaged<IntPtr, byte*, int>)Ptr(vt + 0xd0))(sink, &c);
            var hrO = ((delegate* unmanaged<IntPtr, int*, int>)Ptr(vt + 0x160))(sink, &o);
            if (hrT >= 0) target = t;
            if (hrC >= 0) clip = c != 0;
            if (hrO >= 0) old = o;
            sinkRead = new { chain = Chain(sink, image).FirstOrDefault(), slot_a0 = Rva(Ptr(vt + 0xa0)), slot_d0 = Rva(Ptr(vt + 0xd0)), slot_160 = Rva(Ptr(vt + 0x160)),
                hr = new[] { hrT, hrC, hrO }.Select(h => "0x" + h.ToString("x8")).ToArray(), target_a0 = target, clip_d0 = clip, old_160 = old };
        }
        int? expect = clip is null ? null : clip == true ? (target ?? 0) - (old ?? 0) : 999990000;
        object? items = null;
        var list = Ptr(impl + 0x180);
        if (list != IntPtr.Zero && Ptr(list + 8) != IntPtr.Zero)
        {
            var count = ((delegate* unmanaged<IntPtr, int>)Fn(0x2b3da10))(list);
            int start = -1, end = -1, scanned = 0;
            var rows = new List<object>();
            for (var i = 0; i < Math.Min(count, 256); i++)
            {
                var item = ((delegate* unmanaged<IntPtr, int, IntPtr>)Fn(0x2b3d8f0))(list, i);
                if (item == IntPtr.Zero || Ptr(item + 8) == IntPtr.Zero) break;
                if ((((delegate* unmanaged<IntPtr, int>)Fn(0x2b3d290))(item) & 0xff) != 0) start = i;
                if ((((delegate* unmanaged<IntPtr, int>)Fn(0x2b3d2e0))(item) & 0xff) != 0) end = i;
                // TUNE-HOOK18: item+8 = IAbstractTunableSegmentImplementation intf of the adapter (ioff 0x40/0x50); adapter+0x28 = real
                // TAbstractTunableSegmentImplementation; real+0x21 = ShouldTune (written by 0x4879df0), real+0x20 = start/end bits, real+0x28 = track.
                if (rows.Count < 8)
                {
                    var intf = Ptr(item + 8);
                    // TUNE-HOOK19: the interface offset comes from the IMT thunk at slot 0 ("add rcx,-N"); live vt 0x48b83f0 has ioff 0x50.
                    var ioff = ThunkOffset(Ptr(intf), 0, image);
                    var adapterOk = ioff is 0x40 or 0x50;
                    var real = adapterOk ? Ptr(intf - (nint)ioff!.Value + 0x28) : IntPtr.Zero;
                    rows.Add(real == IntPtr.Zero
                        ? new { i, intf_vt = Rva(Ptr(intf)), ioff, adapter_ok = adapterOk } as object
                        : new { i, intf_vt = Rva(Ptr(intf)), ioff, adapter_ok = adapterOk, real = H(real), real_cls = Chain(real, image).FirstOrDefault(),
                            should_tune_21 = Bytes(real + 0x21, 1)[0], flags_20 = Bytes(real + 0x20, 1)[0], track_28 = H(Ptr(real + 0x28)) });
                }
                scanned++;
            }
            items = new { count, scanned, start_idx = start, end_idx = end, rows };
        }
        object? maker = null;
        var makers = Ptr(impl + 0x198);
        if (makers != IntPtr.Zero)
        {
            var m = ((delegate* unmanaged<IntPtr, IntPtr>)Fn(0x2b37ef0))(makers);
            int MI(int o) => BitConverter.ToInt32(Bytes(m + o, 4));
            // TUNE-HOOK21: the work track is a Delphi object, +8 is a field, not an interface: guard on the vtable and the class name only.
            var wk = m == IntPtr.Zero ? IntPtr.Zero : Ptr(m + 0x88);
            var workOk = wk != IntPtr.Zero && Inside(Ptr(wk), image) && Chain(wk, image).Any(n => n.Contains("Track"));
            object? fit = workOk ? Fit(m, wk, image) : null;
            maker = m == IntPtr.Zero
                ? new { index = BitConverter.ToInt32(Bytes(makers + 0x10, 4)), ptr = "0x0" } as object
                : new { index = BitConverter.ToInt32(Bytes(makers + 0x10, 4)), ptr = H(m), cls = Chain(m, image).FirstOrDefault(), f20 = H(Ptr(m + 0x20)),
                    max_amp_a0 = MI(0xa0), gap_a8 = MI(0xa8), target_b8 = MI(0xb8), remaining_bc = MI(0xbc),
                    f30 = H(Ptr(m + 0x30)), f30_i = MI(0x30), f88 = H(Ptr(m + 0x88)), f88_i = MI(0x88),
                    // TUNE-HOOK19: emit-loop inputs of slot 0x58 (0x2b36230): gap_a8 = max(gap, width) + width (vm 0x50 0x2b35b40),
                    // half_width_a4 = amplitude floor of the fit search 0x2b360a0, side_b0, mitre c0/c8, obstacle list +0x28 count.
                    half_width_a4 = MI(0xa4), side_b0 = MI(0xb0), mitre_c0 = BitConverter.ToDouble(Bytes(m + 0xc0, 8)), mitre_c8 = MI(0xc8),
                    obstacles_28 = Ptr(m + 0x28) == IntPtr.Zero ? (int?)null : BitConverter.ToInt32(Bytes(Ptr(m + 0x28) + 0x10, 4)),
                    // getters run only when the work track and its intf still carry ADVPCB vtables (FastMM overwrites a freed object's first qword).
                    work_ok = workOk, fit,
                    work = !workOk
                        ? null : (object)new { cls = Chain(Ptr(m + 0x88), image).FirstOrDefault(),
                        x1 = ((delegate* unmanaged<IntPtr, int>)Fn(0xf6eb30))(Ptr(m + 0x88)), y1 = ((delegate* unmanaged<IntPtr, int>)Fn(0xf6eb80))(Ptr(m + 0x88)),
                        x2 = ((delegate* unmanaged<IntPtr, int>)Fn(0xf6ebd0))(Ptr(m + 0x88)), y2 = ((delegate* unmanaged<IntPtr, int>)Fn(0xf6ec20))(Ptr(m + 0x88)),
                        width = ((delegate* unmanaged<IntPtr, int>)Fn(0xf6ec70))(Ptr(m + 0x88)) } };
        }
        return new { sink_1a0 = H(sink), settings_intf = settingsPtr, same = settingsPtr == H(sink), sink = sinkRead, expect_len = expect,
            items_180 = items, makers_198 = H(makers), maker, f1f8 = H(Ptr(impl + 0x1f8)), f188 = H(Ptr(impl + 0x188)), f188_i = BitConverter.ToInt32(Bytes(impl + 0x188, 4)) };
    }

    /// <summary>TUNE-HOOK21 readout: replays the emit-loop fit for the first bump slot on the live maker. Fit 0x2b360a0 tests
    /// vm 0x40 (0x2b36e70) at side_b0 * amp first, then bisects [a4, amp]; vm 0x40 checks 5 segments through 0x2b356f0, which
    /// builds a temporary track (maker vmt+0x10) and runs 0x2b355a0: callback +0x40, groups +0x78 (0x2b3a4a0), kind callbacks
    /// +0x60/+0x50, board objects (0x2b353d0, only return 0 = hit of 0x504f3d0). +0x28 is a net list, not an obstacle list.</summary>
    static unsafe object Fit(IntPtr m, IntPtr wk, (long Base, long End) image)
    {
        IntPtr Fn(long rva) => (IntPtr)(image.Base + rva);
        int MI(int o) => BitConverter.ToInt32(Bytes(m + o, 4));
        int Get(long rva) => ((delegate* unmanaged<IntPtr, int>)Fn(rva))(wk);
        int x1 = Get(0xf6eb30), y1 = Get(0xf6eb80), x2 = Get(0xf6ebd0), y2 = Get(0xf6ec20), width = Get(0xf6ec70), layer = Get(0x51c6240);
        int a0 = MI(0xa0), a4 = MI(0xa4), a8 = MI(0xa8), b0 = MI(0xb0), c8 = MI(0xc8);
        var mitre = c8 < 0 ? (int)Math.Round(a8 * BitConverter.ToDouble(Bytes(m + 0xc0, 8))) : c8;
        int x = x1 + a8 / 2, y = y1;
        object Seg(string name, int sx1, int sy1, int sx2, int sy2)
        {
            int check = ((delegate* unmanaged<IntPtr, int, int, int, int, int, int, byte>)Fn(0x2b356f0))(m, sx1, sy1, sx2, sy2, width, layer);
            if (sx1 == sx2 && sy1 == sy2) return new { name, check, note = "zero length" };
            if (Ptr(m + 0x30) == IntPtr.Zero) return new { name, check, note = "f30 nil" };
            var prim = ((delegate* unmanaged<IntPtr, int, int, int, int, int, int, IntPtr>)Ptr(Ptr(m) + 0x10))(m, sx1, sy1, sx2, sy2, width, layer);
            if (prim == IntPtr.Zero) return new { name, check, note = "no prim" };
            try
            {
                ((delegate* unmanaged<IntPtr, IntPtr, void>)Fn(0x51c7410))(prim, Ptr(m + 0x38));
                ((delegate* unmanaged<IntPtr, IntPtr, void>)Fn(0x51c5340))(prim, ((delegate* unmanaged<IntPtr, IntPtr>)Fn(0x51c52a0))(Ptr(m + 0x88)));
                int skip = ((delegate* unmanaged<IntPtr, byte>)Fn(0x51c7e10))(prim);
                int kind = ((delegate* unmanaged<IntPtr, byte>)Fn(0x51c61b0))(prim);
                int? Cb(int o) => Ptr(m + o) == IntPtr.Zero ? null : ((delegate* unmanaged<IntPtr, IntPtr, byte>)Ptr(m + o))(Ptr(m + o + 8), prim);
                var cb40 = Cb(0x40);
                var cbKind = kind == 4 ? Cb(0x60) : kind == 1 ? Cb(0x50) : null;
                int groups78 = ((delegate* unmanaged<IntPtr, IntPtr, byte>)Fn(0x2b3a4a0))(m, prim);
                int board3d0 = ((delegate* unmanaged<IntPtr, IntPtr, byte>)Fn(0x2b353d0))(m, prim);
                int clr = ((delegate* unmanaged<IntPtr, IntPtr, byte>)Fn(0x2b355a0))(m, prim);
                return new { name, check, skip, kind, cb40, cb_kind = cbKind, groups78, board3d0, clr };
            }
            finally { ((delegate* unmanaged<IntPtr, void>)Fn(0x11b30))(prim); }
        }
        var vm40 = (delegate* unmanaged<IntPtr, int, int, int, int, byte>)Ptr(Ptr(m) + 0x40);
        var rows = new List<object>();
        foreach (var amp in new[] { a0, a4 + (a0 - a4) / 2, a4 }.Distinct())
        {
            var s = b0 * amp;
            var r13 = -Math.Sign(s) * Math.Min(mitre, Math.Abs(s));
            var r = Math.Abs(r13);
            rows.Add(new { amp, signed = s, vm40 = (int)vm40(m, x, y, s, a8), segs = new[] {
                Seg("leg1", x, y, x, y + s + r13), Seg("leg2", x + a8, y, x + a8, y + s + r13), Seg("top", x + r, y + s, x + a8 - r, y + s) } });
        }
        var fitA0 = ((delegate* unmanaged<IntPtr, int, int, int, int>)Fn(0x2b360a0))(m, x, y, a0);
        return new { x, y, x1, y1, x2, y2, width, layer, a8, mitre, f30 = Ptr(m + 0x30) != IntPtr.Zero, fit_a0 = fitA0, rows };
    }

    internal static bool HasSink(Route route) => Ptr(Ptr(route.Intf - (nint)route.Offset + 0x28) + 0x1a0) != IntPtr.Zero;

    /// <summary>Current X/Y in the implementation (fields +0x1b0/+0x1b4, written by SetX/SetY).</summary>
    internal static (int X, int Y) Point(Route route)
    {
        var impl = Ptr(route.Intf - (nint)route.Offset + 0x28);
        return (BitConverter.ToInt32(Bytes(impl + 0x1b0, 4)), BitConverter.ToInt32(Bytes(impl + 0x1b4, 4)));
    }
}
