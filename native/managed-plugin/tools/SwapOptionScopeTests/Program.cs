// SwapOptionScope tests: PinSwapBy_Pin is on only inside the sync, both options are restored on success and on a
// thrown sync, and a restore that does not read back refuses. Prints one JSON line {"passed":[...],"failed":[...]}
// (tests/test_swap_option_scope.py reads it).
using System.Text.Json;
using Etch.Plugin;
using static Etch.Plugin.SwapOptionScope;

var passed = new List<string>();
var failed = new List<string>();
void Case(string name, Func<bool> body)
{
    try { (body() ? passed : failed).Add(name); }
    catch (Exception error) { failed.Add(name + ": " + error.GetType().Name + ": " + error.Message); }
}

var initial = new PinSwapOptions(ByPin: false, ByNetlabel: true);

Case("by_pin_on_inside_sync_only", () =>
{
    var store = initial; PinSwapOptions? seen = null;
    var result = WithPinSwapByPin(() => store, v => store = v, during => { seen = store; return during.ByPin ? 7 : -1; });
    return result == 7 && seen == new PinSwapOptions(true, true) && store == initial;
});
Case("restored_on_success_with_writes_in_order", () =>
{
    var store = initial; var writes = new List<PinSwapOptions>();
    WithPinSwapByPin(() => store, v => { writes.Add(v); store = v; }, _ => 0);
    return store == initial && writes.Count == 2 && writes[0] == new PinSwapOptions(true, true) && writes[1] == initial;
});
Case("restored_on_thrown_sync_and_error_kept", () =>
{
    var store = initial;
    try { WithPinSwapByPin<int>(() => store, v => store = v, _ => throw new InvalidOperationException("sync-boom")); return false; }
    catch (InvalidOperationException error) { return error.Message == "sync-boom" && store == initial; }
});
Case("restore_mismatch_refuses", () =>
{
    var store = initial; var sticky = false;
    try { WithPinSwapByPin(() => store, v => store = sticky ? store : v, _ => { sticky = true; return 0; }); return false; }
    catch (RestoreMismatchException error) { return error.Before == initial && error.After == new PinSwapOptions(true, true) && error.InnerException is null; }
});
Case("restore_mismatch_after_thrown_sync_keeps_sync_error", () =>
{
    var store = initial; var sticky = false;
    try { WithPinSwapByPin<int>(() => store, v => store = sticky ? store : v, _ => { sticky = true; throw new InvalidOperationException("sync-boom"); }); return false; }
    catch (RestoreMismatchException error) { return error.After == new PinSwapOptions(true, true) && error.InnerException?.Message == "sync-boom"; }
});
Case("restore_write_throw_refuses", () =>
{
    var store = initial; var calls = 0;
    try { WithPinSwapByPin(() => store, v => { if (++calls == 2) throw new IOException("write-boom"); store = v; }, _ => 0); return false; }
    catch (RestoreMismatchException error) { return error.After is null && error.InnerException?.Message == "write-boom"; }
});
Case("set_not_read_back_refuses_before_sync", () =>
{
    var store = initial; var ran = false;
    try { WithPinSwapByPin(() => store, _ => { }, _ => { ran = true; return 0; }); return false; }
    catch (SetMismatchException error) { return !ran && error.During == initial && store == initial; }
});
Case("already_on_still_restores", () =>
{
    var store = new PinSwapOptions(true, true);
    WithPinSwapByPin(() => store, v => store = v, _ => 0);
    return store == new PinSwapOptions(true, true);
});
Console.WriteLine(JsonSerializer.Serialize(new { passed, failed }));
return failed.Count == 0 ? 0 : 1;
