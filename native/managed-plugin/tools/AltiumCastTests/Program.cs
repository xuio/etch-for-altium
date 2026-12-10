using System.Runtime.InteropServices;
using System.Text.Json;
using Etch.Plugin;

// Prints one JSON object: case name -> actual value. tests/test_altium_type_tests.py holds the expectations.
string[] kinds = ["ePadObject", "eViaObject"];
var results = new SortedDictionary<string, bool>(StringComparer.Ordinal)
{
    ["match_first"] = AltiumKindMatch.Matches("ePadObject", kinds),
    ["match_second"] = AltiumKindMatch.Matches("eViaObject", kinds),
    ["other_kind"] = AltiumKindMatch.Matches("eTrackObject", kinds),
    ["null_kind"] = AltiumKindMatch.Matches(null, kinds),
    ["empty_kind"] = AltiumKindMatch.Matches("", kinds),
    ["no_kinds"] = AltiumKindMatch.Matches("ePadObject", []),
    ["case_sensitive"] = AltiumKindMatch.Matches("epadobject", kinds),
    ["prefix_only"] = AltiumKindMatch.Matches("ePad", kinds),
    ["com_interface_not_supported"] = AltiumKindMatch.IsInterfaceNotSupported(new COMException("Interface not supported", 0)),
    ["com_other_message"] = AltiumKindMatch.IsInterfaceNotSupported(new COMException("Catastrophic failure", unchecked((int)0x8000FFFF))),
    ["invalid_cast"] = AltiumKindMatch.IsInterfaceNotSupported(new InvalidCastException("Interface not supported")),
    ["plain_exception"] = AltiumKindMatch.IsInterfaceNotSupported(new Exception("Interface not supported")),
    ["other_kind_com"] = AltiumKindMatch.IsOtherKind(new COMException("Interface not supported", 0)),
    ["other_kind_cast"] = AltiumKindMatch.IsOtherKind(new InvalidCastException("Unable to cast object")),
    ["other_kind_com_other"] = AltiumKindMatch.IsOtherKind(new COMException("Catastrophic failure", unchecked((int)0x8000FFFF))),
    ["other_kind_plain"] = AltiumKindMatch.IsOtherKind(new InvalidOperationException("Interface not supported")),
};

// S14-UNION-COM1: the SDK iterator hands out COM RCWs, never the engine class. ComShapedFake has only the
// COM interface face (like a System.__ComObject that answers QueryInterface); EngineFake is the class route.
SchUnionWriteRouteCore.Route comRoute = new("com", native => native is IFakeComGraphical graphical ? new Action<int>(graphical.SetState_UnionIndex) : null);
SchUnionWriteRouteCore.Route engineRoute = new("engine", native => native is EngineFake engine ? new Action<int>(engine.SetState_UnionIndex) : null);
SchUnionWriteRouteCore.Route[] routes = [comRoute, engineRoute];
var com = new ComShapedFake();
var comBinding = SchUnionWriteRouteCore.Resolve(com, routes);
comBinding?.Set(3);
var engineObject = new EngineFake();
var engineBinding = SchUnionWriteRouteCore.Resolve(engineObject, routes);
engineBinding?.Set(5);
SchUnionWriteRouteCore.Route refusing = new("refusing", _ => throw new COMException("Interface not supported", 0));
SchUnionWriteRouteCore.Route broken = new("broken", _ => throw new InvalidOperationException("boom"));
bool brokenPropagates;
try { SchUnionWriteRouteCore.Resolve(com, [broken, comRoute]); brokenPropagates = false; }
catch (InvalidOperationException) { brokenPropagates = true; }
results["union_com_engine_only_unresolved"] = SchUnionWriteRouteCore.Resolve(com, [engineRoute]) is null;
results["union_com_resolves_com_route"] = comBinding?.Route == "com";
results["union_com_setter_writes"] = com.Index == 3;
results["union_engine_resolves_engine_route"] = engineBinding?.Route == "engine" && engineObject.Index == 5;
results["union_plain_object_unresolved"] = SchUnionWriteRouteCore.Resolve(new object(), routes) is null;
results["union_qi_refusal_falls_through"] = SchUnionWriteRouteCore.Resolve(com, [refusing, comRoute])?.Route == "com";
results["union_other_error_propagates"] = brokenPropagates;
Console.WriteLine(JsonSerializer.Serialize(results));

internal interface IFakeComGraphical { void SetState_UnionIndex(int value); }
internal sealed class ComShapedFake : IFakeComGraphical { public int Index; public void SetState_UnionIndex(int value) => Index = value; }
internal sealed class EngineFake { public int Index; public void SetState_UnionIndex(int value) => Index = value; }
