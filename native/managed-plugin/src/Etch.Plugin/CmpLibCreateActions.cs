using System.Text.Json;
using System.IO;
using DXP;
using ComponentLib; // Altium.SDK.Interfaces: the type GlobalVars.CmplibManager returns

namespace Etch.Plugin;

/// <summary>
/// library.cmplib.create.apply: write a new, Workspace-free local .CmpLib through the public SDK (design approved by main
/// 04:25, CMPLIB-FIX1; save route (A) main 06:16). Route: IClient.OpenNewDocument(CmpLib) on a temp name (registered,
/// not shown) -> IComponentLibraryManager.GetComponentLibraryByFileName -> the document's component set (or a new set
/// attached with SetComponentSet) -> optional definitions (CreateComponentDefinition, IAbstractItem.SetId,
/// SetParentGroup(TopGroup)) with flat string parameters -> IServerDocument.DoSafeChangeFileNameAndSave(temp) -> close
/// -> LoadFromFile on a fresh set and compare (CmpLibCreateCore) -> atomic move, no overwrite.
/// Never sets vault/folder/lifecycle/template GUIDs, never generates item names, never shows the CmpLib editor.
/// </summary>
internal static class CmpLibCreateActions
{
    internal static object Create(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "library.cmplib.create.apply params", "out_dir", "name", "if_absent", "components");
        var raw = RequiredString(parameters, "out_dir");
        if (raw.Contains("://", StringComparison.Ordinal) || raw.StartsWith("a365:", StringComparison.OrdinalIgnoreCase))
            throw new ApiException(400, "LIBRARY_CMPLIB_VAULT_REFUSED", "Workspace/vault component libraries need a sign-in; only local .CmpLib files are written");
        var name = CmpLibCreateCore.ValidateName(RequiredString(parameters, "name"));
        CmpLibCreateCore.RequireIfAbsent(parameters);
        var requested = CmpLibCreateCore.ParseComponents(parameters);
        var outDir = ServerConfig.Load().RequireAllowedPath(raw);
        var manager = ComponentLib.GlobalVars.CmplibManager
            ?? throw new ApiException(422, "LIBRARY_CMPLIB_NOT_AVAILABLE", "the component library manager is not loaded in this Altium instance");
        return CmpLibCreateCore.Publish(outDir, name, requested,
            (temp, stage) => Save(client, manager, requested, temp, stage),
            temp => ReadBack(manager, temp));
    }

    // Route (A), main 06:16 (CMPLIB-SAVE5): DoSafeChangeFileNameAndSave on a manager-made document the client never
    // registered raised an access violation in UnifiedComponent.DLL (CMPLIB-SAVE4). The client now creates the CmpLib
    // document itself (server UnifiedComponent, kind CmpLib, explicit temp name, not shown), the manager returns the
    // library view of that same document, the populated set is attached when the document had none, and the registered
    // server document saves under the same name (no Save As dialog); it is always closed afterwards. Each native step
    // enters a named stage; details.set_source says whether the document supplied the set ("document") or a new one
    // was attached ("created").
    private static bool Save(IClient client, IComponentLibraryManager manager, IReadOnlyList<CmpLibComponentSpec> requested, string temp,
        CmpLibSaveStage stage)
    {
        stage.Enter("register document");
        try { client.StartServer("UnifiedComponent"); } catch (Exception) { /* already running; OpenNewDocument reports a real failure */ }
        var opened = IClientHelper.OpenNewDocument(client, "CmpLib", Path.GetFileName(temp), temp, false)
            ?? throw new ApiException(422, "LIBRARY_CMPLIB_SAVE_FAILED", "OpenNewDocument(CmpLib) returned no document: " + temp);
        try
        {
            stage.Enter("find library document");
            var document = manager.GetComponentLibraryByFileName(opened.GetFileName())
                ?? manager.GetComponentLibraryByFileName(temp)
                ?? throw new ApiException(422, "LIBRARY_CMPLIB_SAVE_FAILED", "the component library manager does not know the new document " + opened.GetFileName());
            stage.Enter("get component set");
            var set = document.GetComponentSet();
            var attach = set is null;
            stage.SetSource = attach ? "created" : "document";
            if (attach)
                stage.Enter("create component set");
            set ??= manager.CreateComponentSet()
                ?? throw new ApiException(422, "LIBRARY_CMPLIB_NOT_AVAILABLE", "CreateComponentSet returned no set");
            if (requested.Count > 0)
            {
                stage.Enter("add components");
                var top = set.TopGroup()
                    ?? throw new ApiException(422, "LIBRARY_CMPLIB_SAVE_FAILED", "the new component set has no top group");
                var required = set.RequiredParameters()
                    ?? throw new ApiException(422, "LIBRARY_CMPLIB_SAVE_FAILED", "the new component set has no required-parameter list");
                foreach (var spec in requested)
                    AddDefinition(manager, top, required, spec);
            }
            if (attach)
            {
                stage.Enter("set component set");
                document.SetComponentSet(set);
            }
            stage.Enter("save");
            opened.SetModified(true);
            return opened.DoSafeChangeFileNameAndSave(temp, "");
        }
        finally
        {
            CloseCreated(client, opened, temp, stage);
        }
    }

    // A fault while closing reports stage "close"; a clean close restores the stage of the step that ran before it.
    private static void CloseCreated(IClient client, IServerDocument document, string temp, CmpLibSaveStage stage)
    {
        var before = stage.Name;
        stage.Enter("close");
        CloseOpen(client, document, temp);
        stage.Enter(before);
    }

    private static void CloseOpen(IClient client, IServerDocument document, string temp)
    {
        try { IClientHelper.CloseDocument(client, document); } catch (Exception) { /* not registered with the client */ }
        for (var i = 0; i < 3; i++)
        {
            var open = IClientHelper.GetDocumentByPath(client, temp);
            if (open is null)
                return;
            IClientHelper.CloseDocument(client, open);
            Thread.Sleep(50);
        }
    }

    private static void AddDefinition(IComponentLibraryManager manager, IAbstractGroup top, IRequiredParameterList required, CmpLibComponentSpec spec)
    {
        var definition = manager.CreateComponentDefinition()
            ?? throw new ApiException(422, "LIBRARY_CMPLIB_SAVE_FAILED", "CreateComponentDefinition returned nothing");
        definition.SetId(spec.Id);
        var list = top.ComponentDefinitions()
            ?? throw new ApiException(422, "LIBRARY_CMPLIB_SAVE_FAILED", "the top group has no definition list");
        var before = list.Count();
        definition.SetParentGroup(top);
        // SetParentGroup may already register the definition with the group; add it only when it did not.
        if (list.Count() == before)
            list.Add(definition);
        var parameters = definition.Parameters()
            ?? throw new ApiException(422, "LIBRARY_CMPLIB_SAVE_FAILED", "the definition has no parameter list: " + spec.Id);
        foreach (var (name, value) in spec.Parameters)
        {
            var requiredParameter = required.Find(name);
            if (requiredParameter is null)
            {
                requiredParameter = manager.CreateRequiredParameter()
                    ?? throw new ApiException(422, "LIBRARY_CMPLIB_SAVE_FAILED", "CreateRequiredParameter returned nothing");
                requiredParameter.SetParameterName(name);
                required.Add(requiredParameter);
            }
            var parameter = manager.CreateParameter()
                ?? throw new ApiException(422, "LIBRARY_CMPLIB_SAVE_FAILED", "CreateParameter returned nothing");
            parameter.SetRequiredParameter(requiredParameter);
            parameter.SetValue(value);
            parameters.Add(parameter);
        }
    }

    private static IReadOnlyList<CmpLibComponentSpec>? ReadBack(IComponentLibraryManager manager, string temp)
    {
        IComponentSet? set = null;
        try
        {
            set = manager.CreateComponentSet()
                ?? throw new ApiException(422, "LIBRARY_CMPLIB_NOT_AVAILABLE", "CreateComponentSet returned no set");
            bool loaded;
            try { loaded = set.LoadFromFile(temp); }
            catch (Exception error) when (error is not ApiException)
            {
                throw new ApiException(422, "LIBRARY_CMPLIB_LOAD_FAILED", "the saved library did not load back: " + error.Message);
            }
            if (!loaded) return null;
            var specs = new List<CmpLibComponentSpec>();
            void Walk(IAbstractGroup group, int depth)
            {
                var definitions = group.ComponentDefinitions();
                for (var i = 0; i < (definitions?.Count() ?? 0); i++)
                {
                    var definition = definitions!.Get(i);
                    var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    var plist = definition.Parameters();
                    for (var j = 0; j < (plist?.Count() ?? 0); j++)
                    {
                        var p = plist!.Get(j);
                        var parameterName = p.GetName() ?? "";
                        if (parameterName.Length > 0) map[parameterName] = p.GetValue() ?? "";
                    }
                    specs.Add(new CmpLibComponentSpec(definition.GetID() ?? "", map));
                }
                var children = group.Groups();
                for (var i = 0; i < (children?.Count() ?? 0) && depth < 64; i++)
                    Walk(children!.Get(i), depth + 1);
            }
            var top = set.TopGroup();
            if (top is not null) Walk(top, 0);
            return specs;
        }
        finally
        {
            if (set is not null)
            {
                try { manager.DestroyAbstractObject(set); } catch (Exception) { /* detached set; release is best effort */ }
            }
        }
    }

    private static string RequiredString(JsonElement value, string name) =>
        value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString())
            ? item.GetString()!
            : throw new ApiException(400, "LIBRARY_CMPLIB_FILE_REQUIRED", name + " is required");
}
