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
Console.WriteLine(JsonSerializer.Serialize(results));
