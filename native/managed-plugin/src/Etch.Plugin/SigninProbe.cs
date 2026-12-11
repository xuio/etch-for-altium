using System.Runtime.InteropServices;
using System.Text.Json;
using DXP;

namespace Etch.Plugin;

/// <summary>
/// PROBE ONLY (SIGNIN-PRE2B): reads Altium's EDMS server-manager singleton without creating it. Never calls the
/// getter export, a constructor, any Login*/Connect* slot or any licensing interface. Steps: module handle of the
/// already loaded EDMSInterface.dll (never loads it), preferred ImageBase from the PE header, export RVA check,
/// singleton global read; nil = stop. Otherwise the object's interface vtable is checked against the static
/// addresses and only then the two field-read slots (IsConnected, IsLoggedInToCloud) are called.
/// </summary>
internal static class SigninProbe
{
    // Static addresses (VA at preferred base 0x400000) from SIGNIN-PRE2.
    private const long PreferredBase = 0x400000;
    private const long GetterVa = 0x1244110;
    private const long SingletonFnVa = 0x12440e0;
    private const long SingletonGlobalVa = 0x1aea8f0;
    private const long IntfVtableVa = 0x123f0b8;
    private const long IntfOffset = 0x1f8;
    private const long ThunkLoggedInVa = 0x123ee33;
    private const long ThunkConnectedVa = 0x123ee3f;
    private const long ServerKindGlobalVa = 0x1241638;

    // Delphi x64 safecall: HRESULT fn(Self, out Boolean).
    private static unsafe (int Hr, byte Value) Query(long slot, long self)
    {
        byte value = 0;
        var fn = (delegate* unmanaged<IntPtr, byte*, int>)slot;
        var hr = fn(new IntPtr(self), &value);
        return (hr, value);
    }

    internal static object Run(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "dev.signin_probe params", "call_queries");
        var callQueries = !parameters.TryGetProperty("call_queries", out var cq) || cq.GetBoolean();
        var r = new Dictionary<string, object?> { ["is64"] = Environment.Is64BitProcess };
        var module = GetModuleHandle("EDMSInterface.dll");
        r["module_loaded"] = module != IntPtr.Zero;
        if (module == IntPtr.Zero) { r["verdict"] = "module_not_loaded"; return r; }
        var b = module.ToInt64();
        r["module_base"] = Hex(b);
        var lfanew = Marshal.ReadInt32(module, 0x3c);
        var opt = b + lfanew + 24;
        var magic = Marshal.ReadInt16(new IntPtr(opt));
        var imageBase = magic == 0x20b ? Marshal.ReadInt64(new IntPtr(opt + 24)) : Marshal.ReadInt32(new IntPtr(opt + 28));
        var sizeOfImage = Marshal.ReadInt32(new IntPtr(opt + 56));
        r["pe_magic"] = Hex(magic);
        r["pe_timestamp"] = Hex(Marshal.ReadInt32(new IntPtr(b + lfanew + 8)));
        r["preferred_image_base"] = Hex(imageBase);
        r["size_of_image"] = Hex(sizeOfImage);
        long Va(long staticVa) => b + (staticVa - PreferredBase);
        var proc = GetProcAddress(module, "API_GetEDMS_DXPServerManager");
        r["export_va"] = Hex(proc.ToInt64());
        var exportOk = proc.ToInt64() == Va(GetterVa);
        r["export_matches_static"] = exportOk;
        // RIP-relative refs to the singleton global inside the accessor's first 48 bytes (disp32; +imm8 variant).
        var fn = Va(SingletonFnVa);
        var refs = new List<int>();
        for (var i = 0; i < 44; i++)
        {
            var disp = Marshal.ReadInt32(new IntPtr(fn + i));
            for (var extra = 0; extra <= 1; extra++)
                if (fn + i + 4 + extra + disp == Va(SingletonGlobalVa)) refs.Add(i);
        }
        r["accessor_global_ref_offsets"] = refs;
        var baseOk = imageBase == PreferredBase && exportOk && refs.Count > 0 && SingletonGlobalVa - PreferredBase < sizeOfImage;
        r["image_base_verified"] = baseOk;
        if (!baseOk) { r["verdict"] = "image_base_unverified_stop"; return r; }
        var obj = Marshal.ReadIntPtr(new IntPtr(Va(SingletonGlobalVa)));
        r["singleton_ptr"] = Hex(obj.ToInt64());
        if (obj == IntPtr.Zero) { r["verdict"] = "no_singleton"; return r; }
        if (!Readable(obj.ToInt64(), 0x200 + 8)) { r["verdict"] = "singleton_unreadable_stop"; return r; }
        var vmt = Marshal.ReadIntPtr(obj).ToInt64();
        r["object_vmt"] = Hex(vmt);
        r["object_vmt_in_image"] = vmt >= b && vmt < b + sizeOfImage;
        var intf = obj.ToInt64() + IntfOffset;
        var vtable = Marshal.ReadIntPtr(new IntPtr(intf)).ToInt64();
        r["intf_vtable"] = Hex(vtable);
        var vtableOk = vtable == Va(IntfVtableVa);
        var slotLogged = vtableOk ? Marshal.ReadIntPtr(new IntPtr(vtable + 40 * 8)).ToInt64() : 0;
        var slotConnected = vtableOk ? Marshal.ReadIntPtr(new IntPtr(vtable + 41 * 8)).ToInt64() : 0;
        var slotsOk = vtableOk && slotLogged == Va(ThunkLoggedInVa) && slotConnected == Va(ThunkConnectedVa);
        r["vtable_and_slots_match_static"] = slotsOk;
        // Raw field reads (what both slots read): connected byte Self+0x20, server kind Self+0x160 vs global.
        var connectedByte = Marshal.ReadByte(obj, 0x20);
        var kind = Marshal.ReadInt64(obj, 0x160);
        var kindConst = Marshal.ReadInt64(new IntPtr(Va(ServerKindGlobalVa)));
        r["field_connected_byte"] = connectedByte;
        r["field_server_kind_matches_const"] = kind == kindConst;
        r["field_logged_in_to_cloud"] = connectedByte != 0 && kind == kindConst;
        if (!callQueries || !slotsOk) { r["verdict"] = slotsOk ? "fields_only" : "vtable_mismatch_stop"; return r; }
        var (hrC, c) = Query(slotConnected, intf);
        var (hrL, l) = Query(slotLogged, intf);
        r["is_connected"] = new Dictionary<string, object?> { ["hresult"] = Hex(hrC), ["value"] = c != 0 };
        r["is_logged_in_to_cloud"] = new Dictionary<string, object?> { ["hresult"] = Hex(hrL), ["value"] = l != 0 };
        r["verdict"] = "queried";
        return r;
    }

    private static bool Readable(long address, int length)
    {
        if (VirtualQuery(new IntPtr(address), out var info, (IntPtr)Marshal.SizeOf<MemoryBasicInformation>()) == IntPtr.Zero) return false;
        const uint commit = 0x1000;
        const uint readable = 0x02 | 0x04 | 0x08 | 0x20 | 0x40 | 0x80;
        var end = info.BaseAddress.ToInt64() + info.RegionSize.ToInt64();
        return info.State == commit && (info.Protect & readable) != 0 && (info.Protect & 0x100) == 0 && address + length <= end;
    }

    private static string Hex(long value) => "0x" + value.ToString("x");

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public IntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, BestFitMapping = false)] private static extern IntPtr GetProcAddress(IntPtr module, string name);
    [DllImport("kernel32.dll")] private static extern IntPtr VirtualQuery(IntPtr address, out MemoryBasicInformation info, IntPtr length);
}
