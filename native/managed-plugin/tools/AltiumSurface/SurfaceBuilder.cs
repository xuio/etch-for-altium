using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace Etch.AltiumSurface;

public sealed class SurfaceOptions
{
    public required Func<IAssemblySymbol, bool> IsAltium { get; init; }
    public string AltiumVersion { get; init; } = "unknown";
    public SortedDictionary<string, string> ModulesSha256 { get; init; } = new(StringComparer.Ordinal);
}

public sealed class SurfaceResult
{
    public required SurfaceDocument Document { get; init; }
    public List<string> Errors { get; } = [];
    public List<string> Notes { get; } = [];
}

/// <summary>Walks one C# compilation (the exact one csc builds) and records, per dispatched action, every Altium API
/// item its call-graph closure uses. Entry points are the constant arms of ManagedActions.Dispatch and of the host's
/// job.Action switch; ManagedActions.Execute/Dispatch with a non-constant action is cut and recorded as composite.</summary>
public sealed class SurfaceBuilder
{
    static readonly HashSet<string> ReflNames = ["GetType", "GetMethod", "GetMethods", "GetProperty", "GetField", "GetEvent", "GetMember", "GetConstructor", "InvokeMember", "GetInterface", "CreateInstance", "GetNestedType"];
    // Marshal's function-pointer-to-delegate call is matched by prefix (FunctionPointerCall): the public RE gate bans its full name.
    const string FunctionPointerCall = "GetDelegateFor";
    // Types whose own reflection is covered by the items recorded at their call sites (binding / enum-name).
    static readonly HashSet<string> SurfaceHelperTypes = ["NativeBindings", "AltiumEnum", "AltiumSurfaceProbe"];   // the probe checks the manifest itself
    const string AnnotationName = "AltiumSurfaceAttribute";

    readonly Compilation comp;
    readonly SurfaceOptions opt;
    readonly Dictionary<SyntaxTree, SemanticModel> models = [];
    readonly Dictionary<string, HashSet<string>> nodeItems = new(StringComparer.Ordinal);
    readonly Dictionary<string, HashSet<string>> edges = new(StringComparer.Ordinal);
    readonly Dictionary<string, SurfaceItem> items = new(StringComparer.Ordinal);
    readonly Dictionary<ISymbol, List<ISymbol>> impls = new(SymbolEqualityComparer.Default);
    readonly Dictionary<IMethodSymbol, HashSet<int>> reflHelpers = new(SymbolEqualityComparer.Default);
    readonly Dictionary<IOperation, string> tableValues = [];
    readonly HashSet<string> implNodes = new(StringComparer.Ordinal);
    readonly HashSet<string> hostNodes = new(StringComparer.Ordinal);
    readonly HashSet<string> overlayArms = new(StringComparer.Ordinal);
    readonly HashSet<ISymbol> annotationsUsed = new(SymbolEqualityComparer.Default);
    readonly List<string> errors = [];
    int invalidOperations;
    readonly List<string> invalidSamples = [];

    public SurfaceBuilder(Compilation compilation, SurfaceOptions options) { comp = compilation; opt = options; }

    bool IsAltium(ISymbol? s) => s?.ContainingAssembly is { } a && opt.IsAltium(a);
    static bool IsSource(ISymbol? s) => s != null && s.Locations.Any(l => l.IsInSource);
    SemanticModel Model(SyntaxTree t) => models.TryGetValue(t, out var m) ? m : models[t] = comp.GetSemanticModel(t);
    static string? Str(IOperation? v) => v?.ConstantValue is { HasValue: true, Value: string s } ? s : null;
    static IOperation Unwrap(IOperation v) { while (v is IConversionOperation c) v = c.Operand; return v; }

    readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
    void Phase(string name) { if (Environment.GetEnvironmentVariable("ETCH_SURFACE_TIMING") == "1") Console.Error.WriteLine($"altium-surface: {name} {clock.ElapsedMilliseconds} ms"); }

    public SurfaceResult Build()
    {
        BuildImplMap();
        Phase("impl-map");
        foreach (var t in comp.SyntaxTrees) Model(t);
        var bodies = comp.SyntaxTrees.SelectMany(t => Bodies(t, models[t])).ToList();
        // Binding dominates the run time; semantic models are thread-safe, the graph is then built serially.
        var ops = new IOperation?[bodies.Count];
        Parallel.For(0, bodies.Count, i => ops[i] = models[bodies[i].node.SyntaxTree].GetOperation(bodies[i].node));
        Phase("bind");
        var flows = new List<(IMethodSymbol owner, int ownerOrd, IMethodSymbol target, int targetOrd)>();
        for (var i = 0; i < bodies.Count; i++)
            if (ops[i] is { } op) Prepass(op, bodies[i].owner as IMethodSymbol, flows);
        // Reflection helpers: a string parameter that reaches a reflection name, directly or through another helper.
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var (owner, ownerOrd, target, targetOrd) in flows)
                if (reflHelpers.TryGetValue(target, out var t) && t.Contains(targetOrd))
                {
                    if (!reflHelpers.TryGetValue(owner, out var set)) reflHelpers[owner] = set = [];
                    changed |= set.Add(ownerOrd);
                }
        }
        Phase("prepass");
        for (var i = 0; i < bodies.Count; i++)
            if (ops[i] is { } op) Walk(op, bodies[i].key, bodies[i].owner);
        Phase("walk");

        var arms = new SortedDictionary<string, string>(StringComparer.Ordinal);
        bool dispatchFound = false, hostSwitchFound = false;
        foreach (var tree in comp.SyntaxTrees)
            foreach (var sw in tree.GetRoot().DescendantNodes().OfType<SwitchExpressionSyntax>())
            {
                var model = Model(tree);
                var method = sw.FirstAncestorOrSelf<MethodDeclarationSyntax>();
                var isDispatch = method?.Identifier.Text == "Dispatch" && method.Parent is ClassDeclarationSyntax { Identifier.Text: "ManagedActions" } && method.ExpressionBody?.Expression == sw;
                var isHost = !isDispatch && sw.GoverningExpression is MemberAccessExpressionSyntax { Name.Identifier.Text: "Action" };
                if (!isDispatch && !isHost) continue;
                if (model.GetOperation(sw) is not ISwitchExpressionOperation op) continue;
                dispatchFound |= isDispatch; hostSwitchFound |= isHost;
                foreach (var arm in op.Arms)
                    if (arm.Pattern is IConstantPatternOperation cp && Str(cp.Value) is { } action && !arms.ContainsKey(action))
                    {
                        var k = "arm:" + action;
                        Walk(arm.Value, k, null);
                        if (arm.Guard != null) Walk(arm.Guard, k, null);
                        arms[action] = k;
                    }
            }

        var result = new SurfaceResult { Document = null! };
        var catalogue = Catalogue();
        if (dispatchFound && catalogue != null)
        {
            foreach (var action in catalogue.Where(a => !arms.ContainsKey(a)))
                (hostSwitchFound ? errors : result.Notes).Add($"catalogue action '{action}' has no dispatch arm{(hostSwitchFound ? "" : " in this assembly (host-handled)")}");
            foreach (var action in arms.Keys.Where(a => !catalogue.Contains(a)))
                errors.Add($"dispatched action '{action}' is not in the capability catalogue");
        }
        var tableKeys = tableValues.Values.ToHashSet(StringComparer.Ordinal);
        var overlayOnly = overlayArms.Where(a => !tableKeys.Contains(a)).Order(StringComparer.Ordinal).ToList();
        if (tableKeys.Count > 0)
            foreach (var a in overlayOnly) errors.Add($"overlay action '{a}' has no handler in the overlay action table");
        if (tableKeys.Count > 0) overlayOnly.Clear();
        if (invalidOperations > 0)
            errors.Add($"{invalidOperations} invalid operations: the manifest compilation does not match the compiler's (missing source, reference or define); first: {string.Join(" | ", invalidSamples)}");
        foreach (var (sym, loc) in AnnotatedMembers().Where(x => !annotationsUsed.Contains(x.sym)))
            errors.Add($"{loc}: stale [AltiumSurface] annotation on {sym.ToDisplayString()}: the member has no non-constant reflection name");

        Phase("arms+gates");
        // Closures.
        var actionItems = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var reached = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (action, root) in arms)
        {
            var seen = Closure(root);
            reached.UnionWith(seen);
            var its = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var n in seen) if (nodeItems.TryGetValue(n, out var s)) its.UnionWith(s);
            actionItems[action] = its;
        }
        var host = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var n in implNodes.Where(n => hostNodes.Contains(n) || !reached.Contains(n)))
            if (nodeItems.TryGetValue(n, out var s)) host.UnionWith(s);

        Phase("closures");
        // Only items some action or the host uses are written.
        var used = actionItems.Values.SelectMany(x => x).Concat(host).ToHashSet(StringComparer.Ordinal);
        var ordered = used.Order(StringComparer.Ordinal).ToList();
        var index = ordered.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i, StringComparer.Ordinal);
        var doc = new SurfaceDocument(
            opt.AltiumVersion, opt.ModulesSha256,
            ordered.Select(id => items[id]).ToList(),
            actionItems.ToDictionary(kv => kv.Key, kv => kv.Value.Select(id => index[id]).Order().ToList(), StringComparer.Ordinal),
            host.Select(id => index[id]).Order().ToList(),
            overlayOnly);
        var final = new SurfaceResult { Document = doc };
        final.Errors.AddRange(errors.Distinct().Order(StringComparer.Ordinal));
        final.Notes.AddRange(result.Notes);
        return final;
    }

    HashSet<string> Closure(string root)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var n = stack.Pop();
            if (!seen.Add(n)) continue;
            if (edges.TryGetValue(n, out var es)) foreach (var e in es) stack.Push(e);
        }
        return seen;
    }

    HashSet<string>? Catalogue()
    {
        foreach (var tree in comp.SyntaxTrees)
            foreach (var cls in tree.GetRoot().DescendantNodes().OfType<ClassDeclarationSyntax>().Where(c => c.Identifier.Text == "CapabilityCatalog"))
            {
                var field = cls.Members.OfType<FieldDeclarationSyntax>().SelectMany(f => f.Declaration.Variables).FirstOrDefault(v => v.Identifier.Text == "All");
                if (field?.Initializer == null) continue;
                var model = Model(tree);
                return field.Initializer.DescendantNodes().OfType<BaseObjectCreationExpressionSyntax>()
                    .Select(o => o.ArgumentList?.Arguments.FirstOrDefault() is { } a ? model.GetConstantValue(a.Expression).Value as string : null)
                    .OfType<string>().ToHashSet(StringComparer.Ordinal);
            }
        return null;
    }

    IEnumerable<(ISymbol sym, string loc)> AnnotatedMembers()
    {
        foreach (var t in comp.GetSymbolsWithName(_ => true, SymbolFilter.Type).OfType<INamedTypeSymbol>())
            foreach (var m in t.GetMembers().Where(m => m.GetAttributes().Any(a => a.AttributeClass?.Name == AnnotationName)))
                yield return (m, Where(m.Locations.FirstOrDefault()));
    }

    static string Where(Location? l) => l?.GetLineSpan() is { } s ? $"{Path.GetFileName(s.Path)}:{s.StartLinePosition.Line + 1}" : "?";

    // ---- call graph ---------------------------------------------------------------------------------------------

    void BuildImplMap()
    {
        foreach (var t in comp.GetSymbolsWithName(_ => true, SymbolFilter.Type).OfType<INamedTypeSymbol>())
        {
            foreach (var iface in t.AllInterfaces.Where(IsSource))
                foreach (var m in iface.GetMembers())
                    if (t.FindImplementationForInterfaceMember(m) is { } impl) AddImpl(m, impl);
            foreach (var m in t.GetMembers())
            {
                ISymbol? ov = Overridden(m);
                for (; ov != null && IsSource(ov); ov = Overridden(ov)) AddImpl(ov, m);
            }
            ImplementationItems(t);
        }
    }

    static ISymbol? Overridden(ISymbol m) => m switch { IMethodSymbol x => x.OverriddenMethod, IPropertySymbol x => x.OverriddenProperty, IEventSymbol x => x.OverriddenEvent, _ => null };

    void AddImpl(ISymbol b, ISymbol i) { if (!impls.TryGetValue(b.OriginalDefinition, out var l)) impls[b.OriginalDefinition] = l = []; l.Add(i); }

    /// <summary>What the CLR needs to load a source type: its Altium base class, the Altium members it overrides and
    /// every member of each Altium interface it implements (including interface default members it does not override).
    /// Recorded on node impl:T, reached through T's constructors; types derived from an Altium class are host items.</summary>
    void ImplementationItems(INamedTypeSymbol t)
    {
        var key = "impl:" + Names.T(t);
        var altBase = false;
        for (var b = t.BaseType; b != null; b = b.BaseType)
            if (IsAltium(b)) { altBase = true; TypeItem(key, b, "base"); break; }
        foreach (var m in t.GetMembers())
            for (var ov = Overridden(m); ov != null; ov = Overridden(ov))
                if (IsAltium(ov)) { Member(key, ov); break; }
        foreach (var iface in t.AllInterfaces.Where(i => IsAltium(i)))
        {
            TypeItem(key, iface, "qi");
            foreach (var im in iface.GetMembers())
                if (im is IMethodSymbol { MethodKind: MethodKind.Ordinary } or IPropertySymbol or IEventSymbol) Member(key, im);
        }
        if (!nodeItems.ContainsKey(key)) return;
        implNodes.Add(key);
        if (altBase) hostNodes.Add(key);
    }

    static IEnumerable<(SyntaxNode node, string key, ISymbol? owner)> Bodies(SyntaxTree tree, SemanticModel model)
    {
        foreach (var n in tree.GetRoot().DescendantNodes())
        {
            switch (n)
            {
                case BaseMethodDeclarationSyntax md:
                    { if (model.GetDeclaredSymbol(md) is IMethodSymbol s) yield return (md, Names.Key(s), s); break; }
                case AccessorDeclarationSyntax ad when ad.Body != null || ad.ExpressionBody != null:
                    { if (model.GetDeclaredSymbol(ad) is IMethodSymbol s) yield return (ad, Names.Key(s), s); break; }
                case PropertyDeclarationSyntax pd:
                    {
                        if (model.GetDeclaredSymbol(pd) is not { } s) break;
                        if (pd.ExpressionBody != null && s.GetMethod != null) yield return (pd.ExpressionBody, Names.Key(s.GetMethod), s.GetMethod);
                        if (pd.Initializer != null) yield return (pd.Initializer, Names.Key(s), s);
                        break;
                    }
                case IndexerDeclarationSyntax ix when ix.ExpressionBody != null:
                    { if (model.GetDeclaredSymbol(ix) is { GetMethod: { } g }) yield return (ix.ExpressionBody, Names.Key(g), g); break; }
                case VariableDeclaratorSyntax vd when vd.Parent?.Parent is FieldDeclarationSyntax && vd.Initializer != null:
                    { if (model.GetDeclaredSymbol(vd) is { } s) yield return (vd.Initializer, Names.Key(s), s); break; }
                case ParameterSyntax ps when ps.Default != null && ps.Parent?.Parent is BaseMethodDeclarationSyntax owner:
                    { if (model.GetDeclaredSymbol(owner) is IMethodSymbol s) yield return (ps.Default, Names.Key(s), s); break; }
            }
        }
    }

    static bool IsReflection(IMethodSymbol m)
    {
        if (!ReflNames.Contains(m.Name) && !m.Name.StartsWith(FunctionPointerCall, StringComparison.Ordinal)) return false;
        var t = m.ContainingType.ToDisplayString();
        return t == "System.Type" || t.StartsWith("System.Reflection.", StringComparison.Ordinal) || t == "System.Activator" || t == "System.Runtime.InteropServices.Marshal";
    }

    static bool IsHelperType(ISymbol? s)
    {
        for (var ct = s?.ContainingType; ct != null; ct = ct.ContainingType)
            if (SurfaceHelperTypes.Contains(ct.Name)) return true;
        return false;
    }

    static int? OwnerStringParam(IOperation v, IMethodSymbol? owner) =>
        Unwrap(v) is IParameterReferenceOperation pr && owner != null && pr.Parameter.Type.SpecialType == SpecialType.System_String
            && SymbolEqualityComparer.Default.Equals(pr.Parameter.ContainingSymbol, owner) ? pr.Parameter.Ordinal : null;

    void Prepass(IOperation root, IMethodSymbol? owner, List<(IMethodSymbol, int, IMethodSymbol, int)> flows)
    {
        foreach (var op in root.DescendantsAndSelf())
        {
            // Keyed delegate tables (overlay action handlers): each value is its own node table:<key>.
            if (op is ISimpleAssignmentOperation { Parent: IObjectOrCollectionInitializerOperation, Target: IPropertyReferenceOperation { Property.IsIndexer: true, Arguments.Length: 1 } ix } asg
                && Str(ix.Arguments[0].Value) is { } k && asg.Value.Type?.TypeKind == TypeKind.Delegate)
                tableValues[asg.Value] = k;
            if (op is not IInvocationOperation inv || owner == null) continue;
            var m = inv.TargetMethod;
            if (IsReflection(m))
            {
                foreach (var a in inv.Arguments)
                    if (OwnerStringParam(a.Value, owner) is int ord && !IsHelperType(owner))
                    {
                        if (!reflHelpers.TryGetValue(owner, out var set)) reflHelpers[owner] = set = [];
                        set.Add(ord);
                    }
            }
            else if (IsSource(m) && !IsHelperType(m))
                foreach (var a in inv.Arguments)
                    if (a.Parameter != null && OwnerStringParam(a.Value, owner) is int ord) flows.Add((owner, ord, m.OriginalDefinition, a.Parameter.Ordinal));
        }
    }

    void Walk(IOperation op, string node, ISymbol? owner)
    {
        if (tableValues.TryGetValue(op, out var key)) node = "table:" + key;
        Record(op, node, owner);
        foreach (var c in op.ChildOperations) Walk(c, node, owner);
    }

    void Add(string node, SurfaceItem item)
    {
        var id = item.Canonical();
        items.TryAdd(id, item);
        if (!nodeItems.TryGetValue(node, out var s)) nodeItems[node] = s = new HashSet<string>(StringComparer.Ordinal);
        s.Add(id);
    }

    void EdgeKey(string from, string to)
    {
        if (!edges.TryGetValue(from, out var s)) edges[from] = s = new HashSet<string>(StringComparer.Ordinal);
        s.Add(to);
    }

    void Edge(string from, ISymbol to)
    {
        if (!IsSource(to)) return;
        EdgeKey(from, Names.Key(to));
        if (impls.TryGetValue(to.OriginalDefinition, out var l)) foreach (var i in l) EdgeKey(from, Names.Key(i));
        if (to.ContainingType is { } ct)
            foreach (var f in ct.GetMembers().Where(x => x is IFieldSymbol { IsStatic: true } or IPropertySymbol { IsStatic: true } or IMethodSymbol { MethodKind: MethodKind.StaticConstructor }))
                EdgeKey(from, Names.Key(f));
        if (to is IMethodSymbol { MethodKind: MethodKind.Constructor } c)
        {
            foreach (var f in c.ContainingType.GetMembers().Where(x => x is IFieldSymbol or IPropertySymbol)) EdgeKey(from, Names.Key(f));
            EdgeKey(from, "impl:" + Names.T(c.ContainingType.OriginalDefinition));
        }
        if (to is IPropertySymbol p) { if (p.GetMethod != null) EdgeKey(from, Names.Key(p.GetMethod)); if (p.SetMethod != null) EdgeKey(from, Names.Key(p.SetMethod)); }
    }

    void Record(IOperation op, string node, ISymbol? owner)
    {
        switch (op)
        {
            case IInvalidOperation invalid:
                invalidOperations++;
                if (invalidSamples.Count < 8)
                {
                    var span = invalid.Syntax.GetLocation().GetLineSpan();
                    var text = invalid.Syntax.ToString().ReplaceLineEndings(" ");
                    invalidSamples.Add($"{Path.GetFileName(span.Path)}:{span.StartLinePosition.Line + 1}: {(text.Length > 80 ? text[..80] + "..." : text)}");
                }
                break;
            case IInvocationOperation inv: Invocation(inv, node, owner); break;
            case IPropertyReferenceOperation pr: if (IsAltium(pr.Property)) Member(node, pr.Property); else Edge(node, pr.Property); break;
            case IFieldReferenceOperation fr: if (IsAltium(fr.Field)) Member(node, fr.Field); else Edge(node, fr.Field); break;
            case IEventReferenceOperation er:
                if (IsAltium(er.Event)) Member(node, er.Event, remove: er.Parent is IEventAssignmentOperation { Adds: false }); else Edge(node, er.Event);
                break;
            case IObjectCreationOperation oc when oc.Constructor != null:
                // An implicit struct default constructor is not a member: only the type is used.
                if (IsAltium(oc.Constructor)) { if (!(oc.Constructor.IsImplicitlyDeclared && oc.Constructor.ContainingType.IsValueType)) Member(node, oc.Constructor); }
                else Edge(node, oc.Constructor);
                TypeItem(node, oc.Type, "new");
                break;
            case IMethodReferenceOperation mr: if (IsAltium(mr.Method)) Member(node, mr.Method); else Edge(node, mr.Method); break;
            case IConversionOperation cv:
                Operator(node, cv.OperatorMethod);
                if (cv.Type is INamedTypeSymbol { TypeKind: TypeKind.Interface } && IsAltium(cv.Type) && !SymbolEqualityComparer.Default.Equals(cv.Operand.Type, cv.Type) && !cv.Conversion.IsImplicit)
                    TypeItem(node, cv.Type, "qi");
                else TypeItem(node, cv.Type, "conv");
                break;
            case ICompoundAssignmentOperation ca: Operator(node, ca.OperatorMethod); break;
            case IBinaryOperation b: Operator(node, b.OperatorMethod); break;
            case IUnaryOperation u: Operator(node, u.OperatorMethod); break;
            case IIncrementOrDecrementOperation id: Operator(node, id.OperatorMethod); break;
            case IIsTypeOperation it: TypeItem(node, it.TypeOperand, "qi"); break;
            case ITypePatternOperation tp: TypeItem(node, tp.MatchedType, "qi"); break;
            case IDeclarationPatternOperation dp: TypeItem(node, dp.MatchedType, "qi"); break;
            case ITypeOfOperation to: TypeItem(node, to.TypeOperand, "typeof"); break;
            case IDynamicMemberReferenceOperation dm: Add(node, new SurfaceItem("reflect", Name: dm.MemberName, Via: "dynamic")); break;
            case IForEachLoopOperation fe: ForEach(fe, node); break;
            case IVariableDeclaratorOperation vd: TypeItem(node, vd.Symbol.Type, "local"); break;
        }
        NameOfCases(op, node);
    }

    void Operator(string node, IMethodSymbol? m)
    {
        if (m == null) return;
        if (IsAltium(m)) Member(node, m); else Edge(node, m);
    }

    /// <summary>foreach binds GetEnumerator/MoveNext/Current/Dispose and the element conversion implicitly.</summary>
    void ForEach(IForEachLoopOperation fe, string node)
    {
        TypeItem(node, (fe.Collection as IConversionOperation)?.Operand.Type ?? fe.Collection.Type, "foreach");
        if (fe.Syntax is not CommonForEachStatementSyntax s || fe.SemanticModel is not { } model) return;
        var info = model.GetForEachStatementInfo(s);
        foreach (var m in new ISymbol?[] { info.GetEnumeratorMethod, info.MoveNextMethod, info.CurrentProperty, info.DisposeMethod, info.ElementConversion.MethodSymbol })
            if (m != null) { if (IsAltium(m)) Member(node, m); else Edge(node, m); }
    }

    void Invocation(IInvocationOperation inv, string node, ISymbol? owner)
    {
        var m = inv.TargetMethod;
        foreach (var ta in m.TypeArguments) TypeItem(node, ta, "generic");
        if (IsAltium(m)) { Member(node, m); return; }
        if (!IsSource(m))
        {
            if (IsReflection(m)) DirectReflection(inv, node, owner);
            return;
        }
        var tn = m.ContainingType.Name;
        if (tn == "ManagedActions" && m.Name is "Execute" or "Dispatch")
        {
            var sub = Str(inv.Arguments.FirstOrDefault(a => a.Parameter?.Name == "action")?.Value);
            Add(node, new SurfaceItem("composite", Name: sub ?? "*"));
            if (sub != null) EdgeKey(node, "arm:" + sub);
            return;
        }
        Edge(node, m);
        if (tn == "ReOverlay" && m.Name == "Action" && Str(inv.Arguments.FirstOrDefault(a => a.Parameter?.Name == "action")?.Value) is { } overlayAction)
        {
            overlayArms.Add(overlayAction);
            EdgeKey(node, "table:" + overlayAction);
        }
        if (m.GetDllImportData() is { } dll) Add(node, new SurfaceItem("pinvoke", Asm: dll.ModuleName, Name: dll.EntryPointName ?? m.Name));
        if (m.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == "LibraryImportAttribute") is { } li)
            Add(node, new SurfaceItem("pinvoke", Asm: li.ConstructorArguments[0].Value as string, Name: (li.NamedArguments.FirstOrDefault(x => x.Key == "EntryPoint").Value.Value as string) ?? m.Name));
        switch (tn)
        {
            case "AltiumEnum": EnumLookup(inv, node, owner); return;
            case "NativeBindings" when IsHelperType(owner): return;   // its own plumbing, not a use
            case "NativeBindings":
                // Require("op") and RequireOperations(client, "op1", "op2", ...): one binding item per operation name.
                foreach (var a in inv.Arguments.Where(a => a.Parameter?.Name is "operation" or "operations"))
                {
                    var values = a.Value is IArrayCreationOperation { Initializer: { } init } ? init.ElementValues.ToList() : [a.Value];
                    foreach (var v in values.Where(v => v.Type?.SpecialType == SpecialType.System_String))
                        Add(node, new SurfaceItem("binding", Name: Str(v) ?? "*"));
                }
                return;
            case "NativeProcessPolicy" when m.Name == "Dispatch" && inv.Arguments.Length > 1:
                Add(node, new SurfaceItem("process", Name: Str(inv.Arguments[1].Value) ?? "*"));
                break;
        }
        if (reflHelpers.TryGetValue(m.OriginalDefinition, out var ords))
            foreach (var a in inv.Arguments.Where(a => a.Parameter != null && ords.Contains(a.Parameter.Ordinal)))
            {
                if (Str(a.Value) is { } s) Add(node, new SurfaceItem("reflect", Name: s, Via: tn + "." + m.Name));
                else if (!(OwnerStringParam(a.Value, owner as IMethodSymbol) is int o && reflHelpers.TryGetValue(((IMethodSymbol)owner!).OriginalDefinition, out var mine) && mine.Contains(o)))
                    Gap(inv, node, owner, tn + "." + m.Name);
            }
    }

    void DirectReflection(IInvocationOperation inv, string node, ISymbol? owner)
    {
        var m = inv.TargetMethod;
        var strings = inv.Arguments.Where(a => a.Value.Type?.SpecialType == SpecialType.System_String).ToList();
        var lits = strings.Select(a => Str(a.Value)).OfType<string>().ToList();
        var ownerHelperParam = strings.Any(a => OwnerStringParam(a.Value, owner as IMethodSymbol) is int o
            && reflHelpers.TryGetValue(((IMethodSymbol)owner!).OriginalDefinition, out var mine) && mine.Contains(o));
        if (lits.Count > 0)
        {
            var on = inv.Instance is ITypeOfOperation to && IsAltium(to.TypeOperand) ? to.TypeOperand : null;
            Add(node, new SurfaceItem("reflect", Asm: on?.ContainingAssembly.Name, Type: on == null ? null : Names.T(on), Name: string.Join("|", lits), Via: m.Name));
        }
        else if (!ownerHelperParam && (strings.Count > 0 || m.Name.StartsWith(FunctionPointerCall, StringComparison.Ordinal)))
            Gap(inv, node, owner, m.Name);
    }

    /// <summary>AltiumEnum.Value&lt;TEnum&gt;("member") / AltiumEnum.Is(value, "member"): the runtime looks the member
    /// up by name, so the manifest needs only the type and member names.</summary>
    void EnumLookup(IInvocationOperation inv, string node, ISymbol? owner)
    {
        var m = inv.TargetMethod;
        var et = m.TypeArguments.OfType<INamedTypeSymbol>().FirstOrDefault(t => t.TypeKind == TypeKind.Enum && IsAltium(t))
            ?? inv.Arguments.Select(a => Unwrap(a.Value).Type).OfType<INamedTypeSymbol>().FirstOrDefault(t => t.TypeKind == TypeKind.Enum && IsAltium(t));
        // IsAny(value, params string[] names): the names are the elements of the implicit array.
        var strings = inv.Arguments.SelectMany(a => a.Value is IArrayCreationOperation { Initializer: { } init } ? init.ElementValues : [a.Value])
            .Where(v => v.Type?.SpecialType == SpecialType.System_String).ToList();
        if (strings.Count == 0) return;
        if (et != null && strings.All(v => Str(v) != null))
            foreach (var v in strings) Add(node, new SurfaceItem("enum-name", Asm: et.ContainingAssembly.Name, Type: Names.T(et.OriginalDefinition), Name: Str(v)));
        else Gap(inv, node, owner, "AltiumEnum." + m.Name);
    }

    readonly Dictionary<ILocalSymbol, INamedTypeSymbol> nameOfLocals = new(SymbolEqualityComparer.Default);

    /// <summary>The enum type when <paramref name="v"/> is AltiumEnum.NameOf&lt;T&gt;(x), or a local initialized from it.</summary>
    INamedTypeSymbol? NameOfType(IOperation? v)
    {
        if (v == null) return null;
        v = Unwrap(v);
        if (v is IInvocationOperation { TargetMethod: { Name: "NameOf", ContainingType.Name: "AltiumEnum" } m } && m.TypeArguments.FirstOrDefault() is INamedTypeSymbol t && IsAltium(t))
            return t.OriginalDefinition;
        return v is ILocalReferenceOperation lr && nameOfLocals.TryGetValue(lr.Local, out var lt) ? lt : null;
    }

    /// <summary>String cases compared with AltiumEnum.NameOf(x) (switch statement, switch expression, is pattern,
    /// == / !=): each case names an enum member. A renamed member would silently stop matching, so it is an item.</summary>
    void NameOfCases(IOperation op, string node)
    {
        INamedTypeSymbol? t;
        IEnumerable<IOperation> cases;
        switch (op)
        {
            case IVariableDeclaratorOperation { Initializer.Value: { } init } vd when NameOfType(init) is { } lt:
                nameOfLocals[vd.Symbol] = lt; return;
            case ISwitchExpressionOperation sw when (t = NameOfType(sw.Value)) != null:
                cases = sw.Arms.Select(a => (IOperation)a.Pattern); break;
            case ISwitchOperation ss when (t = NameOfType(ss.Value)) != null:
                cases = ss.Cases.SelectMany(c => c.Clauses).Select(c => c switch { IPatternCaseClauseOperation p => (IOperation)p.Pattern, ISingleValueCaseClauseOperation v => v.Value, _ => c }); break;
            case IIsPatternOperation ip when (t = NameOfType(ip.Value)) != null:
                cases = [ip.Pattern]; break;
            case IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals } b when (t = NameOfType(b.LeftOperand) ?? NameOfType(b.RightOperand)) != null:
                cases = [b.LeftOperand, b.RightOperand]; break;
            default: return;
        }
        foreach (var name in cases.SelectMany(c => c.DescendantsAndSelf()).Select(Str).OfType<string>().Distinct(StringComparer.Ordinal))
            Add(node, new SurfaceItem("enum-name", Asm: t.ContainingAssembly.Name, Type: Names.T(t), Name: name));
    }

    /// <summary>A reflection name that is not a compile-time constant: the owning member must name what it reaches
    /// with [AltiumSurface("Type", "Member")]; the annotation becomes the reflect item.</summary>
    void Gap(IOperation site, string node, ISymbol? owner, string via)
    {
        if (IsHelperType(owner)) return;
        var annotated = owner == null ? null : AnnotationOwner(owner);
        var attrs = annotated?.GetAttributes().Where(a => a.AttributeClass?.Name == AnnotationName).ToList();
        if (annotated == null || attrs == null || attrs.Count == 0)
        {
            errors.Add($"{Where(site.Syntax.GetLocation())}: reflection name is not a compile-time constant ({via}) in {owner?.ToDisplayString() ?? "an initializer"}; name the Altium member with [AltiumSurface(\"Type\", \"Member\")] on that member");
            return;
        }
        annotationsUsed.Add(annotated);
        foreach (var a in attrs)
        {
            var type = a.ConstructorArguments.ElementAtOrDefault(0).Value as string ?? "*";
            var member = a.ConstructorArguments.ElementAtOrDefault(1).Value as string ?? "*";
            var sym = comp.SourceModule.ReferencedAssemblySymbols.Where(x => opt.IsAltium(x)).Select(x => x.GetTypeByMetadataName(type)).FirstOrDefault(x => x != null);
            Add(node, new SurfaceItem("reflect", Asm: sym?.ContainingAssembly.Name, Type: sym == null ? type : Names.T(sym), Name: member, Via: via));
        }
    }

    static ISymbol AnnotationOwner(ISymbol owner) => owner is IMethodSymbol { AssociatedSymbol: { } assoc } ? assoc : owner;

    void TypeItem(string node, ITypeSymbol? t, string why)
    {
        while (t is IArrayTypeSymbol a) t = a.ElementType;
        if (t is not INamedTypeSymbol n) return;
        if (n.IsGenericType) foreach (var ta in n.TypeArguments) TypeItem(node, ta, why);
        if (!IsAltium(n)) return;
        var d = n.OriginalDefinition;
        if (why == "qi" && d.TypeKind == TypeKind.Interface)
        {
            var g = d.GetAttributes().FirstOrDefault(x => x.AttributeClass?.Name == "GuidAttribute")?.ConstructorArguments.FirstOrDefault().Value as string;
            Add(node, new SurfaceItem("qi", Asm: d.ContainingAssembly.Name, Type: Names.T(d), Iid: g?.ToUpperInvariant()));
        }
        else Add(node, new SurfaceItem("type", Asm: d.ContainingAssembly.Name, Type: Names.T(d)));
    }

    void Member(string node, ISymbol s, bool remove = false)
    {
        var d = s.OriginalDefinition;
        if (d is IEventSymbol e)
        {
            if ((remove ? e.RemoveMethod : e.AddMethod) is { } acc) Member(node, acc);
            return;
        }
        var asm = d.ContainingAssembly.Name;
        var type = Names.T(d.ContainingType);
        SurfaceItem? item = d switch
        {
            IMethodSymbol m => new SurfaceItem(m.MethodKind == MethodKind.Constructor ? "ctor" : "method", asm, type, m.MetadataName,
                m.Parameters.Select(Names.P).ToArray(), Names.T(m.ReturnType), Arity: m.Arity),
            IPropertySymbol p => new SurfaceItem("property", asm, type, p.MetadataName, p.Parameters.Length > 0 ? p.Parameters.Select(Names.P).ToArray() : null, Names.T(p.Type)),
            IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum } f => new SurfaceItem("enum-name", asm, type, f.MetadataName),
            IFieldSymbol { IsConst: true } f => new SurfaceItem("const", asm, type, f.MetadataName, Value: Convert.ToString(f.ConstantValue, CultureInfo.InvariantCulture)),
            IFieldSymbol f => new SurfaceItem("field", asm, type, f.MetadataName, Ret: Names.T(f.Type)),
            _ => null
        };
        if (item != null) Add(node, item);
    }
}
