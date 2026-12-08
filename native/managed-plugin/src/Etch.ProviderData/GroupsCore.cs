using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Etch.ProviderData;

/// <summary>Component pre-grouping for pcb.groups.derive and pcb.groups.plan, free of the Altium SDK so it runs under unit
/// test. Derive proposes groups (an anchor IC or connector plus the small parts that serve it) from the board netlist,
/// with a reason per member. Plan places each accepted group's members next to each other in a compact arrangement
/// around the anchor (a satellite beside the anchor pin it serves, two-pin parts turned towards that pin) and drops the
/// groups side by side into a caller-given rectangle. Nothing is bound together: the user selects a group and moves it.
/// Both are deterministic.</summary>
public static class GroupsCore
{
    public const string DeriveSchema = "org.etch.pcb-groups";
    public const string PlanSchema = "org.etch.pcb-groups-plan";
    public const string Version = "1.0.0";

    public sealed class GroupsException(string code, string message) : Exception(message) { public string Code { get; } = code; }

    static readonly Regex GroundNet = new("^(A|D|P|S|C|E)?(GND|VSS|0V|EARTH)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex PowerNet = new(@"^[+-]|^\d+V\d*|^V(CC|DD|BUS|IN|BAT|REF|CORE|IO|SYS|AA|EE|MOT|LED|USB)|VCC|VDD|VBUS|VBAT|3V3|1V8|1V2|2V5|5V0|^P?5V|12V|24V|AVDD|DVDD",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Protection = new("ESD|TVS|USBLC|PESD|TPD\\d|SP05|PRTR|RCLAMP|SMBJ|SMAJ|SMF\\d|ESDA|IP42", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Frequency = new(@"\d\s*(k|M)?Hz|XTAL|CRYSTAL|RESONATOR|OSC", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Led = new("LED", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Capacitance = new(@"(\d+(?:[.,]\d+)?)\s*([pnuµμm])(\d*)\s*F?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    public static readonly string[] DefaultConnectorPrefixes = ["J", "P", "CN", "USB", "CON"];

    // ---------- derive ----------

    sealed record DPin(string Name, string Net);
    sealed class DPart
    {
        public required string Designator, Prefix, Comment, Footprint, Block;
        public required DPin[] Pins;
        public string Kind = "other";
        public double? Farads;
        public IEnumerable<string> Nets => Pins.Select(pin => pin.Net).Where(net => net.Length != 0).Distinct(StringComparer.Ordinal);
    }

    sealed record Member(string Designator, string Role, string? Target, string? Pin, string Reason);

    /// <summary>Input: components [{designator, comment, footprint, pins [{pin, net}], classes [..], block?}], optional
    /// connectors (designator prefixes), power_nets and ground_nets (extra names). Output: groups with anchor, block and
    /// members (role, serves designator/pin, reason), unassigned parts, the net classification and a compact table.</summary>
    public static JsonObject Derive(JsonObject input)
    {
        var connectorPrefixes = Strings(input, "connectors") is { Length: > 0 } given ? given : DefaultConnectorPrefixes;
        var extraPower = Strings(input, "power_nets").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var extraGround = Strings(input, "ground_nets").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var parts = new Dictionary<string, DPart>(StringComparer.Ordinal);
        foreach (var node in input["components"] as JsonArray ?? throw new GroupsException("GROUPS_COMPONENTS_REQUIRED", "components is required."))
        {
            var row = node as JsonObject ?? throw new GroupsException("GROUPS_COMPONENT_INVALID", "component must be an object");
            var designator = row["designator"]?.GetValue<string>() ?? throw new GroupsException("GROUPS_COMPONENT_INVALID", "designator is required");
            var classes = Strings(row, "classes");
            var part = new DPart
            {
                Designator = designator,
                Prefix = new string(designator.TakeWhile(char.IsLetter).ToArray()).ToUpperInvariant(),
                Comment = row["comment"]?.GetValue<string>() ?? "",
                Footprint = row["footprint"]?.GetValue<string>() ?? "",
                Block = row["block"]?.GetValue<string>() ?? classes.Order(StringComparer.Ordinal).FirstOrDefault() ?? "board",
                Pins = (row["pins"] as JsonArray ?? []).OfType<JsonObject>()
                    .Select(pin => new DPin(pin["pin"]?.GetValue<string>() ?? "", pin["net"]?.GetValue<string>() ?? "")).ToArray()
            };
            if (!parts.TryAdd(designator, part))
                throw new GroupsException("GROUPS_DUPLICATE_DESIGNATOR", designator);
        }
        var netPins = new Dictionary<string, List<(DPart Part, string Pin)>>(StringComparer.Ordinal);
        foreach (var part in parts.Values)
            foreach (var pin in part.Pins.Where(pin => pin.Net.Length != 0))
            {
                if (!netPins.TryGetValue(pin.Net, out var list))
                    netPins[pin.Net] = list = [];
                list.Add((part, pin.Name));
            }
        bool Ground(string net) => extraGround.Contains(net) || GroundNet.IsMatch(net);
        foreach (var part in parts.Values)
            part.Kind = Classify(part, connectorPrefixes);
        // A rail: a power-like name, or a net that at least three capacitors tie to ground.
        var railByCaps = netPins.Keys.Where(net => !Ground(net) && netPins[net].Count(entry => entry.Part.Kind == "capacitor" && entry.Part.Pins.Length == 2
            && entry.Part.Nets.Any(Ground)) >= 3).ToHashSet(StringComparer.Ordinal);
        bool Power(string net) => !Ground(net) && (extraPower.Contains(net) || PowerNet.IsMatch(net) || railByCaps.Contains(net));
        foreach (var part in parts.Values.Where(part => part.Kind == "capacitor"))
            part.Farads = ParseFarads(part.Comment);

        var assigned = new Dictionary<string, (string Anchor, Member Member)>(StringComparer.Ordinal);
        var ambiguous = new Dictionary<string, string>(StringComparer.Ordinal);
        bool Free(DPart part) => !assigned.ContainsKey(part.Designator) && part.Kind is not ("ic" or "connector");
        void Assign(string anchor, DPart part, string role, string? target, string? pin, string reason) =>
            assigned[part.Designator] = (anchor, new Member(part.Designator, role, target, pin, reason));
        IEnumerable<(DPart Part, string Pin)> On(string net) => netPins.TryGetValue(net, out var list) ? list : [];
        string? PinOn(DPart part, string net) => part.Pins.Where(pin => pin.Net == net).Select(pin => pin.Name).OrderBy(name => name, NaturalOrder).FirstOrDefault();
        string? OtherNet(DPart twoPin, string net) => twoPin.Pins.Length == 2 ? (twoPin.Pins[0].Net == net ? twoPin.Pins[1].Net : twoPin.Pins[1].Net == net ? twoPin.Pins[0].Net : null) : null;
        var ics = parts.Values.Where(part => part.Kind == "ic").OrderBy(part => part.Designator, NaturalOrder).ToArray();
        var connectors = parts.Values.Where(part => part.Kind == "connector").OrderBy(part => part.Designator, NaturalOrder).ToArray();
        var twoPins = parts.Values.Where(part => part.Pins.Length == 2).OrderBy(part => part.Designator, NaturalOrder).ToArray();

        // 1. Switching regulator: an inductor whose one end is a small net on an IC pin (the switch node).
        foreach (var ic in ics)
            foreach (var inductor in twoPins.Where(part => part.Kind == "inductor" && Free(part)))
            {
                var sw = inductor.Nets.FirstOrDefault(net => !Ground(net) && !Power(net) && PinOn(ic, net) is not null && On(net).Count() <= 6);
                if (sw is null)
                    continue;
                var output = OtherNet(inductor, sw) ?? "";
                Assign(ic.Designator, inductor, "regulator-inductor", ic.Designator, PinOn(ic, sw), $"inductor on switch node {sw} ({ic.Designator}.{PinOn(ic, sw)})");
                foreach (var part in twoPins.Where(Free))
                {
                    var nets = part.Nets.ToArray();
                    if (part.Kind == "capacitor" && nets.Contains(sw) && OtherNet(part, sw) is { } boot && PinOn(ic, boot) is { } bootPin && !Ground(boot))
                        Assign(ic.Designator, part, "regulator-bootstrap", ic.Designator, bootPin, $"bootstrap capacitor {sw} to {ic.Designator}.{bootPin}");
                    else if (part.Kind == "capacitor" && nets.Contains(output) && nets.Any(Ground)
                        && !(part.Farads is < 1e-6 && On(output).Any(entry => entry.Part.Kind == "ic" && entry.Part != ic)))
                        Assign(ic.Designator, part, "regulator-output", inductor.Designator, PinOn(inductor, output), $"output capacitor on {output}");
                }
                // Feedback divider: a resistor from the output (or ground) to a non-rail net on a regulator pin.
                foreach (var part in twoPins.Where(part => part.Kind == "resistor" && Free(part)))
                {
                    var feedback = part.Nets.FirstOrDefault(net => !Ground(net) && net != output && !Power(net) && PinOn(ic, net) is not null && net != sw);
                    var other = feedback is null ? null : OtherNet(part, feedback);
                    if (feedback is not null && other is not null && (other == output || Ground(other)))
                        Assign(ic.Designator, part, "regulator-feedback", ic.Designator, PinOn(ic, feedback), $"feedback divider {other} to {ic.Designator}.{PinOn(ic, feedback)} ({feedback})");
                }
                // Input capacitors: on a regulator rail pin that no other IC shares.
                foreach (var part in twoPins.Where(part => part.Kind == "capacitor" && Free(part)))
                {
                    var rail = part.Nets.FirstOrDefault(net => !Ground(net) && net != output && PinOn(ic, net) is not null);
                    if (rail is not null && part.Nets.Any(Ground) && !On(rail).Any(entry => entry.Part.Kind == "ic" && entry.Part != ic))
                        Assign(ic.Designator, part, "regulator-input", ic.Designator, PinOn(ic, rail), $"input capacitor on {rail} ({ic.Designator}.{PinOn(ic, rail)})");
                }
            }

        // 2. Crystal or oscillator: to the IC on its clock nets; load capacitors to the crystal.
        foreach (var crystal in parts.Values.Where(part => part.Kind == "crystal" && Free(part)).OrderBy(part => part.Designator, NaturalOrder))
        {
            var clockNets = crystal.Nets.Where(net => !Ground(net) && !Power(net)).ToArray();
            var host = ics.Select(ic => (ic, pins: clockNets.Count(net => PinOn(ic, net) is not null))).Where(pair => pair.pins > 0)
                .OrderByDescending(pair => pair.pins).ThenByDescending(pair => pair.ic.Pins.Length).Select(pair => pair.ic).FirstOrDefault();
            if (host is null)
                continue;
            var clock = clockNets.First(net => PinOn(host, net) is not null);
            Assign(host.Designator, crystal, "clock", host.Designator, PinOn(host, clock), $"crystal on {host.Designator}.{PinOn(host, clock)} ({clock})");
            foreach (var net in clockNets)
                foreach (var cap in twoPins.Where(part => part.Kind == "capacitor" && Free(part) && part.Nets.Contains(net) && part.Nets.Any(Ground)))
                    Assign(host.Designator, cap, "clock-load", crystal.Designator, PinOn(crystal, net), $"load capacitor on {net}");
            foreach (var net in clockNets)
                foreach (var resistor in twoPins.Where(part => part.Kind == "resistor" && Free(part) && part.Nets.Contains(net)
                    && OtherNet(part, net) is { } far && PinOn(host, far) is not null))
                    Assign(host.Designator, resistor, "clock", host.Designator, PinOn(host, OtherNet(resistor, net)!), $"clock series resistor {net}");
        }

        // 3. Connector protection and filtering: parts on a connector pin net.
        foreach (var connector in connectors)
        {
            // A connector-local net: not ground, and not a board-wide rail (a rail pin of the connector is local only when
            // the rail is small, e.g. VBUS before its fuse or regulator).
            var nets = connector.Nets.Where(net => !Ground(net) && (!Power(net) || On(net).Count() <= 6)).ToHashSet(StringComparer.Ordinal);
            bool ReachesIc(string net) => On(net).Any(entry => entry.Part.Kind == "ic");
            var guards = new List<DPart>();
            foreach (var part in parts.Values.Where(Free).OrderBy(part => part.Designator, NaturalOrder))
            {
                var shared = part.Nets.Where(nets.Contains).OrderBy(net => Power(net) ? 1 : 0).ThenBy(net => net, StringComparer.Ordinal).ToArray();
                if (shared.Length == 0)
                    continue;
                var role = part.Kind switch
                {
                    "protection" => "protection",
                    "diode" => "protection",
                    "fuse" => "protection",
                    "ferrite" => "filter",
                    "choke" => "filter",
                    // A capacitor or pull resistor on a net that runs straight to an IC pin belongs to that IC (step 6).
                    "capacitor" when part.Nets.Any(Ground) && !Power(shared[0]) && !ReachesIc(shared[0]) => "filter",
                    "resistor" when part.Pins.Length == 2 && OtherNet(part, shared[0]) is { } far && (Ground(far) || Power(far)) && !Power(shared[0]) && !ReachesIc(shared[0]) => "termination",
                    _ => null
                };
                if (role is null)
                    continue;
                Assign(connector.Designator, part, role, connector.Designator, PinOn(connector, shared[0]), $"{role} on {connector.Designator}.{PinOn(connector, shared[0])} ({shared[0]})");
                if (role is "protection" or "filter" && part.Kind is "ferrite" or "choke" or "fuse")
                    guards.Add(part);
            }
            // A capacitor right behind a series filter or fuse belongs to the same filter.
            foreach (var guard in guards)
                foreach (var net in guard.Nets.Where(net => !nets.Contains(net) && !Ground(net) && On(net).Count() <= 4))
                    foreach (var cap in twoPins.Where(part => part.Kind == "capacitor" && Free(part) && part.Nets.Contains(net) && part.Nets.Any(Ground)))
                        Assign(connector.Designator, cap, "filter", guard.Designator, PinOn(guard, net), $"filter capacitor behind {guard.Designator} ({net})");
        }

        // 4. LED with its resistor: a small group anchored on the LED.
        var ledGroups = new List<string>();
        foreach (var led in parts.Values.Where(part => part.Kind == "led" && Free(part)).OrderBy(part => part.Designator, NaturalOrder))
            foreach (var net in led.Nets.Where(net => !Ground(net) && !Power(net)))
                foreach (var resistor in twoPins.Where(part => part.Kind == "resistor" && Free(part) && part.Nets.Contains(net) && On(net).Count() == 2))
                {
                    Assign(led.Designator, resistor, "led-resistor", led.Designator, PinOn(led, net), $"series resistor of {led.Designator} ({net})");
                    if (!ledGroups.Contains(led.Designator))
                        ledGroups.Add(led.Designator);
                }

        // 5. Decoupling: capacitors between a rail and ground, spread over the rail pins of the ICs (and oscillators) on it.
        var users = parts.Values.Where(part => part.Kind == "ic" || (part.Kind == "crystal" && part.Pins.Length >= 4)).ToArray();
        var railCaps = twoPins.Where(part => part.Kind == "capacitor" && Free(part) && part.Nets.Any(Ground) && part.Nets.Any(Power))
            .GroupBy(part => part.Nets.First(Power), StringComparer.Ordinal).OrderBy(group => group.Key, StringComparer.Ordinal);
        foreach (var rail in railCaps)
        {
            var slots = users.SelectMany(user => user.Pins.Where(pin => pin.Net == rail.Key).Select(pin => (user, pin.Name))).ToList();
            if (slots.Count == 0)
                continue;
            var used = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var cap in rail)
            {
                // A cap whose own block has no user of the rail, on a rail shared by several blocks: no honest choice.
                if (!slots.Any(s => s.user.Block == cap.Block) && slots.Select(s => s.user.Block).Distinct().Count() > 1)
                {
                    ambiguous[cap.Designator] = $"rail {rail.Key} is shared by blocks {string.Join(", ", slots.Select(s => s.user.Block).Distinct().Order(StringComparer.Ordinal))} and none is the part's own block";
                    continue;
                }
                (DPart user, string Name) slot;
                string why;
                if (cap.Farads is >= 1e-6)
                {
                    // Bulk: the smallest IC on the rail (most often its regulator), at its rail pin.
                    slot = slots.OrderBy(s => s.user.Pins.Length).ThenBy(s => s.user.Designator, NaturalOrder).ThenBy(s => s.Name, NaturalOrder).First();
                    why = $"bulk capacitor on {rail.Key} at the smallest IC on the rail";
                }
                else
                {
                    // Small: same block first, then the rail pin with the fewest capacitors so far.
                    slot = slots.OrderBy(s => s.user.Block == cap.Block ? 0 : 1).ThenBy(s => used.GetValueOrDefault(s.user.Designator + "." + s.Name))
                        .ThenBy(s => s.user.Designator, NaturalOrder).ThenBy(s => s.Name, NaturalOrder).First();
                    why = $"decoupling {rail.Key} at {slot.user.Designator}.{slot.Name}";
                }
                used[slot.user.Designator + "." + slot.Name] = used.GetValueOrDefault(slot.user.Designator + "." + slot.Name) + 1;
                var anchor = assigned.TryGetValue(slot.user.Designator, out var host) ? host.Anchor : slot.user.Designator;
                Assign(anchor, cap, "decoupling", slot.user.Designator, slot.Name, why);
            }
        }

        // 6. Pull-ups, pull-downs, series parts and filters on an IC pin.
        foreach (var part in twoPins.Where(part => part.Kind is "resistor" or "capacitor" or "ferrite" && Free(part) && !ambiguous.ContainsKey(part.Designator)))
        {
            var nets = part.Pins.Select(pin => pin.Net).ToArray();
            if (nets.Any(net => net.Length == 0))
                continue;
            var rails = nets.Where(net => Ground(net) || Power(net)).ToArray();
            var signals = nets.Where(net => !Ground(net) && !Power(net)).ToArray();
            var best = (signals.Length > 0 ? signals : nets.Where(net => !Ground(net)).ToArray())
                .SelectMany(net => On(net).Where(entry => entry.Part.Kind == "ic").Select(entry => (ic: entry.Part, pin: entry.Pin, net)))
                .OrderBy(hit => hit.ic.Block == part.Block ? 0 : 1).ThenByDescending(hit => hit.ic.Pins.Length)
                .ThenBy(hit => hit.ic.Designator, NaturalOrder).ThenBy(hit => hit.pin, NaturalOrder)
                .Select(hit => ((DPart ic, string pin, string net)?)hit).FirstOrDefault();
            if (best is not { } hit)
                continue;
            var blocks = (signals.Length > 0 ? signals : nets.Where(net => !Ground(net)).ToArray())
                .SelectMany(net => On(net).Where(entry => entry.Part.Kind == "ic").Select(entry => entry.Part.Block)).Distinct().ToArray();
            if (hit.ic.Block != part.Block && blocks.Length > 1)
            {
                ambiguous[part.Designator] = $"its nets reach ICs in blocks {string.Join(", ", blocks.Order(StringComparer.Ordinal))} and none is the part's own block";
                continue;
            }
            var role = rails.Length == 1 ? (part.Kind == "capacitor" ? "filter" : Ground(rails[0]) ? "pull-down" : "pull-up")
                : signals.Length == 2 ? "series" : part.Kind == "ferrite" ? "filter" : "passive";
            var anchor = assigned.TryGetValue(hit.ic.Designator, out var host) ? host.Anchor : hit.ic.Designator;
            Assign(anchor, part, role, hit.ic.Designator, hit.pin, $"{role} on {hit.ic.Designator}.{hit.pin} ({hit.net})");
        }

        var groups = new JsonArray();
        var table = new JsonArray();
        foreach (var anchor in assigned.Values.Select(value => value.Anchor).Distinct(StringComparer.Ordinal).OrderBy(value => value, NaturalOrder))
        {
            var a = parts[anchor];
            var members = assigned.Values.Where(value => value.Anchor == anchor).Select(value => value.Member).OrderBy(member => RoleOrder(member.Role))
                .ThenBy(member => member.Designator, NaturalOrder).ToArray();
            groups.Add(new JsonObject
            {
                ["name"] = "Group_" + anchor,
                ["anchor"] = anchor,
                ["anchor_kind"] = a.Kind,
                ["block"] = a.Block,
                ["members"] = new JsonArray(members.Select(member => (JsonNode?)new JsonObject
                {
                    ["designator"] = member.Designator,
                    ["role"] = member.Role,
                    ["serves"] = member.Target is null ? null : new JsonObject { ["designator"] = member.Target, ["pin"] = member.Pin },
                    ["reason"] = member.Reason + (parts[member.Designator].Block != a.Block ? $" (other block {parts[member.Designator].Block})" : "")
                }).ToArray())
            });
            table.Add($"{anchor} [{a.Kind}, {a.Block}]: " + string.Join(", ", members.Select(member => $"{member.Designator} {member.Role}" + (member.Target is null ? "" : $"@{member.Target}.{member.Pin}"))));
        }
        var anchors = assigned.Values.Select(value => value.Anchor).ToHashSet(StringComparer.Ordinal);
        var unassigned = parts.Values.Where(part => !assigned.ContainsKey(part.Designator) && !anchors.Contains(part.Designator))
            .OrderBy(part => part.Designator, NaturalOrder)
            .Select(part => (JsonNode?)new JsonObject { ["designator"] = part.Designator, ["kind"] = part.Kind, ["block"] = part.Block, ["reason"] = ambiguous.TryGetValue(part.Designator, out var why) ? why : UnassignedReason(part) }).ToArray();
        return new JsonObject
        {
            ["schema"] = DeriveSchema,
            ["version"] = Version,
            ["group_count"] = groups.Count,
            ["grouped_component_count"] = assigned.Count + groups.Count,
            ["component_count"] = parts.Count,
            ["groups"] = groups,
            ["unassigned"] = new JsonArray(unassigned),
            ["nets"] = new JsonObject
            {
                ["ground"] = new JsonArray(netPins.Keys.Where(Ground).Order(StringComparer.Ordinal).Select(net => (JsonNode?)net).ToArray()),
                ["power"] = new JsonArray(netPins.Keys.Where(Power).Order(StringComparer.Ordinal).Select(net => (JsonNode?)net).ToArray())
            },
            ["table"] = table,
            ["rules"] = "regulator (inductor on a switch node + bootstrap/output/feedback/input parts) > crystal (+ load caps) > connector protection/filters > LED + resistor > decoupling (rail-to-ground caps over the rail pins; bulk >= 1 uF at the smallest IC on the rail) > pull-up/pull-down/series/filter on an IC pin; block = the component's first schematic component class"
        };
    }

    static int RoleOrder(string role) => role switch
    {
        "regulator-inductor" => 0, "regulator-bootstrap" => 1, "regulator-feedback" => 2, "regulator-input" => 3, "regulator-output" => 4,
        "clock" => 5, "clock-load" => 6, "protection" => 7, "filter" => 8, "termination" => 9, "decoupling" => 10, _ => 20
    };

    static string UnassignedReason(DPart part) => part.Kind switch
    {
        "ic" or "connector" => "anchor without satellites",
        "mechanical" => "mechanical part (holes, fiducials, test points): placed by the board plan",
        _ when part.Pins.All(pin => pin.Net.Length == 0) => "no nets",
        _ => "no satellite rule matched; place with its block"
    };

    static string Classify(DPart part, string[] connectorPrefixes)
    {
        var text = part.Comment + " " + part.Footprint;
        var p = part.Prefix;
        if (p is "H" or "MH" or "FID" or "TP" or "MK" or "LOGO")
            return "mechanical";
        if (connectorPrefixes.Contains(p, StringComparer.OrdinalIgnoreCase) && !(p == "P" && part.Pins.Length <= 1))
            return "connector";
        if (p is "Y" or "XTAL" or "OSC" || (p == "X" && Frequency.IsMatch(text)))
            return "crystal";
        if (p == "X")
            return "connector";
        if (p is "LED" || (p == "D" && Led.IsMatch(text)))
            return "led";
        if (p is "TVS" or "ESD" || (p is "D" or "U" && Protection.IsMatch(text)))
            return "protection";
        if (p == "D")
            return "diode";
        if (p is "C")
            return "capacitor";
        if (p is "R")
            return part.Pins.Length == 2 ? "resistor" : "other";
        if (p is "FB" or "FL" || (p == "L" && Regex.IsMatch(text, "ferrite|bead|BLM|MPZ", RegexOptions.IgnoreCase)))
            return part.Pins.Length == 2 ? "ferrite" : "choke";
        if (p == "L")
            return part.Pins.Length == 2 ? "inductor" : "choke";
        if (p is "F" or "PTC")
            return "fuse";
        if (p is "U" or "IC" or "Q" or "M" or "MOD" or "A" or "K" or "SW" or "S" or "BT")
            return part.Pins.Length >= 4 && p is "U" or "IC" or "M" or "MOD" or "A" ? "ic" : "other";
        return part.Pins.Length >= 8 ? "ic" : "other";
    }

    public static double? ParseFarads(string comment)
    {
        var match = Capacitance.Match(comment);
        if (!match.Success)
            return null;
        var mantissa = double.Parse(match.Groups[1].Value.Replace(',', '.'), CultureInfo.InvariantCulture);
        if (match.Groups[3].Value.Length != 0)   // 4u7
            mantissa = double.Parse(match.Groups[1].Value + "." + match.Groups[3].Value, CultureInfo.InvariantCulture);
        var scale = match.Groups[2].Value switch { "p" or "P" => 1e-12, "n" or "N" => 1e-9, "m" => 1e-3, _ => 1e-6 };
        return mantissa * scale;
    }

    static readonly IComparer<string> NaturalOrder = Comparer<string>.Create(static (a, b) =>
    {
        var pa = new string(a.TakeWhile(char.IsLetter).ToArray());
        var pb = new string(b.TakeWhile(char.IsLetter).ToArray());
        var c = string.CompareOrdinal(pa, pb);
        if (c != 0)
            return c;
        var na = new string(a[pa.Length..].TakeWhile(char.IsDigit).ToArray());
        var nb = new string(b[pb.Length..].TakeWhile(char.IsDigit).ToArray());
        if (na.Length != 0 && nb.Length != 0 && long.TryParse(na, out var ia) && long.TryParse(nb, out var ib) && ia != ib)
            return ia.CompareTo(ib);
        return string.CompareOrdinal(a, b);
    });

    static string[] Strings(JsonObject input, string field) =>
        input[field] is JsonArray array ? array.Select(node => node?.GetValue<string>() ?? "").Where(value => value.Length != 0).ToArray() : [];

    // ---------- plan ----------

    sealed record PPin(string Name, string Net, long Rx, long Ry);
    sealed class PPart
    {
        public required string Designator, Side;
        public required long X, Y, Rotation;
        public required long[] Rel;     // courtyard box relative to the origin at the current pose
        public required PPin[] Pins;    // pin offsets relative to the origin at the current pose
        public bool Locked;
        public long Delta;              // planned rotation change (multiple of 90 degrees)
        public long LX, LY;             // planned origin in group-local coordinates
        public long[] Box => Shift(RotateBox(Rel, Delta), LX, LY);
        public (long X, long Y) PinAt(string name)
        {
            var pin = Pins.FirstOrDefault(p => p.Name == name) ?? throw new GroupsException("GROUPS_PIN_NOT_FOUND", $"{Designator} has no pin {name}");
            var r = Rotate(pin.Rx, pin.Ry, Delta);
            return (r[0] + LX, r[1] + LY);
        }
    }

    /// <summary>Input: components (pose, side, lock, courtyard_points_nm, pins with at_nm and net), groups [{name, anchor,
    /// members [{designator, serves {designator, pin}?}]}], rectangle_nm [x1, y1, x2, y2] (the drop area; groups fill it in
    /// rows from its top-left corner), optional gap_nm (between parts, default 0.2 mm), group_gap_nm (default 2 mm),
    /// grid_nm (default 0.05 mm) and native_sha256 (binds the plan). Output: one pose per moved component, the group boxes
    /// and a plan hash over everything apply writes.</summary>
    public static JsonObject Plan(JsonObject input)
    {
        var gap = Long(input, "gap_nm", 200_000);
        var groupGap = Long(input, "group_gap_nm", 2_000_000);
        var grid = Math.Max(1, Long(input, "grid_nm", 50_000));
        var allowLocked = input["allow_locked"]?.GetValue<bool>() ?? false;
        var rect = (input["rectangle_nm"] as JsonArray ?? throw new GroupsException("GROUPS_REGION_REQUIRED", "rectangle_nm [x1, y1, x2, y2] is required."))
            .Select(node => node!.GetValue<long>()).ToArray();
        if (rect.Length != 4 || rect[2] <= rect[0] || rect[3] <= rect[1])
            throw new GroupsException("GROUPS_REGION_INVALID", "rectangle_nm must be [x1, y1, x2, y2] with x2 > x1 and y2 > y1.");
        var parts = new Dictionary<string, PPart>(StringComparer.Ordinal);
        foreach (var row in (input["components"] as JsonArray ?? throw new GroupsException("GROUPS_COMPONENTS_REQUIRED", "components is required.")).OfType<JsonObject>())
        {
            var designator = row["designator"]!.GetValue<string>();
            var at = row["at_nm"]!.AsArray();
            long x = at[0]!.GetValue<long>(), y = at[1]!.GetValue<long>();
            var points = (row["courtyard_points_nm"] as JsonArray ?? []).OfType<JsonArray>().Select(point => (X: point[0]!.GetValue<long>(), Y: point[1]!.GetValue<long>())).ToArray();
            var pins = (row["pins"] as JsonArray ?? []).OfType<JsonObject>().Select(pin =>
            {
                var p = pin["at_nm"]!.AsArray();
                return new PPin(pin["pin"]?.GetValue<string>() ?? "", pin["net"]?.GetValue<string>() ?? "", p[0]!.GetValue<long>() - x, p[1]!.GetValue<long>() - y);
            }).ToArray();
            long[] rel = points.Length > 0
                ? [points.Min(p => p.X) - x, points.Min(p => p.Y) - y, points.Max(p => p.X) - x, points.Max(p => p.Y) - y]
                : pins.Length > 0 ? [pins.Min(p => p.Rx) - 250_000, pins.Min(p => p.Ry) - 250_000, pins.Max(p => p.Rx) + 250_000, pins.Max(p => p.Ry) + 250_000] : [-250_000, -250_000, 250_000, 250_000];
            parts[designator] = new PPart
            {
                Designator = designator, Side = row["side"]?.GetValue<string>() ?? "top", X = x, Y = y,
                Rotation = row["rotation_udeg"]?.GetValue<long>() ?? 0, Rel = rel, Pins = pins, Locked = row["locked"]?.GetValue<bool>() ?? false
            };
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var laid = new List<(string Name, string Anchor, PPart[] Parts, long[] Box)>();
        foreach (var group in (input["groups"] as JsonArray ?? throw new GroupsException("GROUPS_REQUIRED", "groups is required.")).OfType<JsonObject>())
        {
            var anchorName = group["anchor"]?.GetValue<string>() ?? throw new GroupsException("GROUPS_ANCHOR_REQUIRED", "every group needs an anchor");
            var name = group["name"]?.GetValue<string>() ?? "Group_" + anchorName;
            var members = (group["members"] as JsonArray ?? []).OfType<JsonObject>().Select(member => (
                Designator: member["designator"]!.GetValue<string>(),
                Target: member["serves"]?["designator"]?.GetValue<string>(),
                Pin: member["serves"]?["pin"]?.GetValue<string>())).ToArray();
            foreach (var designator in members.Select(member => member.Designator).Prepend(anchorName))
            {
                if (!parts.TryGetValue(designator, out var part))
                    throw new GroupsException("GROUPS_COMPONENT_NOT_FOUND", designator);
                if (!seen.Add(designator))
                    throw new GroupsException("GROUPS_COMPONENT_IN_TWO_GROUPS", designator);
                if (part.Locked && !allowLocked)
                    throw new GroupsException("GROUPS_COMPONENT_LOCKED", $"{designator} is locked; locked parts move only with allow_locked (they stay locked) - or drop it from the group.");
            }
            laid.Add((name, anchorName, [], Arrange(parts, anchorName, members, gap, grid)));
            laid[^1] = laid[^1] with { Parts = members.Select(member => parts[member.Designator]).Prepend(parts[anchorName]).ToArray() };
        }
        // Drop the groups in rows from the rectangle's top-left corner.
        long cursorX = rect[0], rowTop = rect[3], rowHeight = 0;
        var moves = new JsonArray();
        var groupsOut = new JsonArray();
        var overflow = new List<string>();
        foreach (var (name, anchor, groupParts, box) in laid)
        {
            long width = box[2] - box[0], height = box[3] - box[1];
            if (cursorX != rect[0] && cursorX + width > rect[2])
            {
                cursorX = rect[0];
                rowTop -= rowHeight + groupGap;
                rowHeight = 0;
            }
            // Anchor origin so the group box's top-left corner lands on (cursorX, rowTop), snapped to the grid.
            var ox = Snap(cursorX - box[0], grid);
            var oy = Snap(rowTop - box[3], grid);
            if (ox + box[2] > rect[2] || oy + box[1] < rect[1])
                overflow.Add(name);
            foreach (var part in groupParts)
            {
                var rotation = PlacementPlanCore.Normalize(part.Rotation + part.Delta);
                // A part already at its target pose is not a move: re-planning a laid-out board gives no moves, so a
                // second apply changes nothing (and re-places no designators). Altium stores positions in 2.54 nm steps,
                // so "at the target" allows the apply readback's 5 nm tolerance.
                if (Math.Abs(part.X - (part.LX + ox)) <= UnmovedToleranceNm && Math.Abs(part.Y - (part.LY + oy)) <= UnmovedToleranceNm
                    && rotation == PlacementPlanCore.Normalize(part.Rotation))
                    continue;
                moves.Add(new JsonObject
                {
                    ["designator"] = part.Designator,
                    ["group"] = name,
                    ["locked"] = part.Locked,
                    ["from"] = new JsonObject { ["at_nm"] = new JsonArray(part.X, part.Y), ["rotation_udeg"] = part.Rotation, ["side"] = part.Side },
                    ["to"] = new JsonObject { ["at_nm"] = new JsonArray(part.LX + ox, part.LY + oy), ["rotation_udeg"] = rotation, ["side"] = part.Side }
                });
            }
            groupsOut.Add(new JsonObject
            {
                ["name"] = name,
                ["anchor"] = anchor,
                ["members"] = new JsonArray(groupParts.Select(part => (JsonNode?)part.Designator).ToArray()),
                ["box_nm"] = new JsonArray(box[0] + ox, box[1] + oy, box[2] + ox, box[3] + oy)
            });
            cursorX = ox + box[2] + groupGap;
            rowHeight = Math.Max(rowHeight, height);
        }
        var result = new JsonObject
        {
            ["schema"] = PlanSchema,
            ["version"] = Version,
            ["native_sha256"] = input["native_sha256"]?.GetValue<string>(),
            ["rectangle_nm"] = new JsonArray(rect.Select(value => (JsonNode?)value).ToArray()),
            ["options"] = new JsonObject { ["gap_nm"] = gap, ["group_gap_nm"] = groupGap, ["grid_nm"] = grid },
            ["allow_locked"] = allowLocked,
            ["component_class"] = input["component_class"]?.GetValue<bool>() ?? false,
            ["room"] = input["room"]?.GetValue<bool>() ?? false,
            ["groups"] = groupsOut,
            ["moves"] = moves,
            ["overflow"] = new JsonArray(overflow.Select(value => (JsonNode?)value).ToArray())
        };
        result["plan_hash"] = PlanHash(result);
        return result;
    }

    /// <summary>sha256 over the canonical plan body (everything except plan_hash): what apply writes and where.</summary>
    /// <summary>Position tolerance (nm) under which a part counts as already at its target (as the apply readback).</summary>
    public const long UnmovedToleranceNm = 5;

    public static string PlanHash(JsonObject plan)
    {
        var body = new JsonObject();
        foreach (var field in new[] { "schema", "version", "native_sha256", "allow_locked", "component_class", "room", "groups", "moves" })
            body[field] = plan[field]?.DeepClone();
        return "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body.ToJsonString()))).ToLowerInvariant();
    }

    /// <summary>Lays one group out in local coordinates (anchor origin at 0,0, anchor pose unchanged). Members are placed
    /// after their target, beside the target pin on the target's nearest courtyard edge, then slid along that edge and
    /// pushed outward row by row until their courtyard clears everything already placed. Two-pin parts on the anchor's
    /// side turn so the pad on the shared net faces the pin. Members without a target go in a row under the group.
    /// Returns the group box.</summary>
    static long[] Arrange(Dictionary<string, PPart> parts, string anchorName, (string Designator, string? Target, string? Pin)[] members, long gap, long grid)
    {
        var anchor = parts[anchorName];
        anchor.Delta = 0; anchor.LX = 0; anchor.LY = 0;
        var placed = new List<PPart> { anchor };
        var inGroup = members.Select(member => member.Designator).Prepend(anchorName).ToHashSet(StringComparer.Ordinal);
        var pending = members.ToList();
        var loose = new List<PPart>();
        while (pending.Count > 0)
        {
            var next = pending.FindIndex(member => member.Target is null || !inGroup.Contains(member.Target) || placed.Any(part => part.Designator == member.Target));
            if (next < 0)
                throw new GroupsException("GROUPS_SERVES_CYCLE", string.Join(", ", pending.Select(member => member.Designator)));
            var (designator, target, pinName) = pending[next];
            pending.RemoveAt(next);
            var part = parts[designator];
            if (target is null || pinName is null || !inGroup.Contains(target))
            {
                loose.Add(part);
                continue;
            }
            var host = parts[target];
            var (px, py) = host.PinAt(pinName);
            var hostBox = host.Box;
            // Side of the host courtyard nearest to the pin: outward normal (nx, ny).
            var sides = new (long Distance, int Nx, int Ny)[] { (px - hostBox[0], -1, 0), (hostBox[2] - px, 1, 0), (py - hostBox[1], 0, -1), (hostBox[3] - py, 0, 1) };
            var side = sides.OrderBy(s => s.Distance).First();
            var net = host.Pins.First(pin => pin.Name == pinName).Net;
            part.Delta = 0;
            var facing = part.Pins.FirstOrDefault(pin => pin.Net == net && net.Length != 0) ?? part.Pins.FirstOrDefault();
            if (part.Pins.Length == 2 && part.Side == anchor.Side && facing is not null)
            {
                var other = part.Pins.First(pin => !ReferenceEquals(pin, facing));
                // Turn so that (other - facing) points most along the outward normal: the facing pad is nearest the pin.
                part.Delta = new long[] { 0, 90_000_000, 180_000_000, 270_000_000 }.OrderByDescending(delta =>
                {
                    var f = Rotate(facing.Rx, facing.Ry, delta);
                    var o = Rotate(other.Rx, other.Ry, delta);
                    return (o[0] - f[0]) * side.Nx + (o[1] - f[1]) * side.Ny;
                }).First();
            }
            var box = RotateBox(part.Rel, part.Delta);
            var face = facing is null ? new long[] { 0, 0 } : Rotate(facing.Rx, facing.Ry, part.Delta);
            long along = side.Nx == 0 ? box[2] - box[0] + gap : box[3] - box[1] + gap;
            long across = side.Nx == 0 ? box[3] - box[1] + gap : box[2] - box[0] + gap;
            // Candidates nearest the pin first: half-part slides along the edge, then rows further out. The normal
            // coordinate snaps away from the target so the grid never pulls a part into the gap.
            var unit = Math.Max(grid, along / 2);
            var candidates = Enumerable.Range(0, 8).SelectMany(row => Enumerable.Range(-24, 49).Select(k => (row, k)))
                .OrderBy(c => Math.Abs(c.k) * unit + c.row * across).ThenBy(c => c.row).ThenBy(c => Math.Abs(c.k)).ThenBy(c => c.k);
            var found = false;
            foreach (var (row, k) in candidates)
            {
                var shift = k * unit;
                if (side.Nx != 0)
                {
                    // Left or right edge: box edge just outside the host edge, facing pad level with the pin.
                    part.LX = SnapOut(side.Nx > 0 ? hostBox[2] + gap - box[0] + row * across : hostBox[0] - gap - box[2] - row * across, grid, side.Nx);
                    part.LY = Snap(py - face[1] + shift, grid);
                }
                else
                {
                    part.LX = Snap(px - face[0] + shift, grid);
                    part.LY = SnapOut(side.Ny > 0 ? hostBox[3] + gap - box[1] + row * across : hostBox[1] - gap - box[3] - row * across, grid, side.Ny);
                }
                var candidate = part.Box;
                if (placed.All(other => !Overlap(candidate, other.Box, gap)))
                {
                    found = true;
                    break;
                }
            }
            if (!found)
                loose.Add(part);
            else
                placed.Add(part);
        }
        // Loose members: a row under the group, left to right.
        var bounds = Bounds(placed);
        var cursor = bounds[0];
        foreach (var part in loose)
        {
            part.Delta = 0;
            var box = part.Rel;
            part.LX = Snap(cursor - box[0], grid);
            part.LY = Snap(bounds[1] - gap - box[3], grid);
            while (placed.Any(other => Overlap(part.Box, other.Box, gap)))
                part.LX += Math.Max(grid, box[2] - box[0] + gap);
            placed.Add(part);
            cursor = part.Box[2] + gap;
        }
        return Bounds(placed);
    }

    static long[] Bounds(IEnumerable<PPart> parts)
    {
        var boxes = parts.Select(part => part.Box).ToArray();
        return [boxes.Min(b => b[0]), boxes.Min(b => b[1]), boxes.Max(b => b[2]), boxes.Max(b => b[3])];
    }

    static bool Overlap(long[] a, long[] b, long gap) => a[0] < b[2] + gap && b[0] < a[2] + gap && a[1] < b[3] + gap && b[1] < a[3] + gap;
    static long SnapOut(long value, long grid, int direction) => direction > 0
        ? (long)Math.Ceiling(value / (double)grid) * grid : (long)Math.Floor(value / (double)grid) * grid;
    static long Snap(long value, long grid) => (long)Math.Round(value / (double)grid, MidpointRounding.AwayFromZero) * grid;
    static long[] Shift(long[] box, long x, long y) => [box[0] + x, box[1] + y, box[2] + x, box[3] + y];
    static long Long(JsonObject input, string field, long fallback) => input[field] is { } node ? node.GetValue<long>() : fallback;

    static long[] Rotate(long x, long y, long rotation) => PlacementPlanCore.Normalize(rotation) switch
    {
        0 => [x, y],
        90_000_000 => [-y, x],
        180_000_000 => [-x, -y],
        270_000_000 => [y, -x],
        _ => throw new GroupsException("GROUPS_ROTATION_INVALID", "rotation deltas are multiples of 90 degrees")
    };

    static long[] RotateBox(long[] box, long delta)
    {
        var a = Rotate(box[0], box[1], delta);
        var b = Rotate(box[2], box[3], delta);
        return [Math.Min(a[0], b[0]), Math.Min(a[1], b[1]), Math.Max(a[0], b[0]), Math.Max(a[1], b[1])];
    }
}
