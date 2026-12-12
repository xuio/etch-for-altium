using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using DXP;
using Etch.ProviderData;

namespace Etch.Plugin;

internal static class ManagedActions
{
    // AD26.10 starts the PCB server lazily (on the first PCB document); most actions read
    // PCB.GlobalVars.PCBServer directly, so start it before dispatching.
    internal static object Execute(IClient client, string action, JsonElement parameters)
    {
        // Overlay-only actions fail here, before any server start or document change (public build).
        ReOverlay.RequireActions([action]);
        OutputFolders.RefuseDesignOutputs(action, parameters);
        if (PCB.GlobalVars.PCBServer is null)
            client.StartServer("PCB");
        // A PCB display-restore failure (parked by FullPcbDisplayScope.Dispose, which never throws) fails the outermost
        // action once it has otherwise succeeded; nested Execute calls (bulk, change sets, convergence) leave it parked.
        var outermost = _executeDepth++ == 0;
        if (outermost)
            RenderActions.ResetDisplayRestoreFailure();
        object result;
        var walkSharing = BoardWalkCache.Enter(action);
        // Read actions leave the modified flags of the open documents they read as they found them (ReadOnlyJobFlags).
        ReadOnlyJobFlags? readOnlyFlags = null;
        JsonObject? readOnlyReport = null;
        IReadOnlyList<string> guardRestored = [];
        try
        {
            if (outermost)
            {
                ReadOnlyJobFlags.CurrentAction = action;
                ReadOnlyJobFlags.ResetGuardRestored();
            }
            readOnlyFlags = outermost ? ReadOnlyJobFlags.Begin(client, action, parameters) : null;
            result = OpenedModifiedDocuments.Track(() => PlanHandles.Run(action, parameters, (inner, innerParameters) =>
            {
                // A plan handle resolves paths and sidecars server-side: check the resolved call again.
                OutputFolders.RefuseDesignOutputs(inner, innerParameters);
                return Dispatch(client, inner, innerParameters);
            }));
        }
        catch (Exception error) when (outermost && MissingFile(error, action, parameters) is { } missing)
        {
            throw missing;
        }
        finally
        {
            _executeDepth--;
            BoardWalkCache.Exit(walkSharing, outermost);
            // A COM error while restoring a flag must not replace the action's own result or error.
            try { readOnlyReport = readOnlyFlags?.Finish(); }
            catch (Exception error) when (error is not OutOfMemoryException) { readOnlyReport = new JsonObject { ["restore_error"] = error.Message }; }
            if (outermost)
            {
                ReadOnlyJobFlags.CurrentAction = null;
                guardRestored = ReadOnlyJobFlags.TakeGuardRestored();
            }
        }
        if (outermost)
            RenderActions.ThrowIfDisplayRestoreFailed();
        return ReadOnlyJobFlags.Attach(result, readOnlyReport, guardRestored);
    }

    /// <summary>A missing input file the caller declared, in a read action, is the caller's bad path: 404 FILE_NOT_FOUND
    /// naming the path, with the original exception kept as the inner exception (also when a native wrapper carries the
    /// .NET exception as its inner exception). Any other missing file stays the action's own failure.</summary>
    internal static ApiException? MissingFile(Exception error, string action, JsonElement parameters)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is ApiException)
                return null;
            if (current is FileNotFoundException or DirectoryNotFoundException)
            {
                var path = (current as FileNotFoundException)?.FileName ?? ReadOnlyFlagsCore.QuotedPath(current.Message);
                var read = CapabilityCatalog.Find(action) is { Mutating: false };
                return ReadOnlyFlagsCore.MissingIsDeclared(read, path, ReadOnlyFlagsCore.DeclaredPaths(parameters))
                    ? new ApiException(404, "FILE_NOT_FOUND", current.Message, new { path }, error)
                    : null;
            }
        }
        return null;
    }

    [ThreadStatic] private static int _executeDepth;

    private static object Dispatch(IClient client, string action, JsonElement parameters) => action switch
    {
        "system.ping" => NoParams(parameters, "system.ping", () => new
        {
            status = "ok",
            process_id = Environment.ProcessId,
            process_name = Environment.ProcessPath is null ? "X2" : Path.GetFileNameWithoutExtension(Environment.ProcessPath),
            ui_thread_id = Environment.CurrentManagedThreadId,
            timestamp_utc = DateTimeOffset.UtcNow,
            native_units = NativeUnits.Contract(),
            worker = new { build = BuildIdentity.Read(typeof(ManagedActions).Assembly) }
        }),
        "system.fault_canary" => NoParams(parameters, "system.fault_canary", () => throw new InvalidOperationException("Deliberate managed HTTP fault-containment canary.")),
        "system.messages_canary" => WorkspaceActions.MessagesCanary(parameters),
        "system.server_commands" => WorkspaceActions.InspectServerCommands(client, parameters),
        "system.servers" => WorkspaceActions.InspectServers(client, parameters),
        "system.occ_probe" => OccProbeActions.Probe(parameters),
        "cam.verify.inspect" => CamVerificationActions.Inspect(client, parameters),
        "cam.verify.capture" => CamVerificationActions.Capture(client, parameters),
        "cam.verify.dialog_probe" => CamVerificationActions.ProbeDialog(client, parameters),
        "sync.document.contract" => DocumentSyncActions.Contract(parameters),
        "sync.self_write_guard.probe" => DocumentSyncActions.ProbeSelfWrite(parameters),
        "sync.mutation_guard.probe" => DocumentSyncActions.ProbeMutationGuard(parameters),
        "plan.review" => PlanLifecycleActions.Review(parameters),
        "plan.approve" => PlanLifecycleActions.Approve(parameters),
        "plan.reject" => PlanLifecycleActions.Reject(parameters),
        "plan.attribution.query" => ApprovalAttributionActions.Query(parameters),
        "state.moves.capabilities" => DeclaredMoveActions.Capabilities(parameters),
        "state.moves.plan" => DeclaredMoveActions.Plan(parameters),
        "state.moves.verify" => DeclaredMoveActions.Verify(parameters),
        "state.moves.commit" => DeclaredMoveActions.Commit(parameters),
        "workspace.inspect" => NoParams(parameters, "workspace.inspect", WorkspaceActions.Inspect),
        "workspace.show_document" => WorkspaceActions.ShowDocument(client, parameters),
        "workspace.open_project" => WorkspaceActions.OpenProject(client, parameters),
        "workspace.project_group.import" => WorkspaceProjectGroupActions.Open(client, parameters),
        "workspace.project_group.export" => WorkspaceProjectGroupActions.Save(client, parameters),
        "pcb.geometry.distance" => GeometryDistanceActions.Distance(client, parameters),
        "pcb.collision.check" => PcbCollisionActions.Check(client, parameters),
        "design.show" => ShowActions.Show(client, parameters),
        "pcb.query" => QueryActions.Pcb(client, parameters),
        "sch.query" => QueryActions.Sch(client, parameters),
        "altium.selection.get" => SelectionActions.Get(client, parameters),
        "altium.selection.validate" => SelectionActions.Validate(client, parameters),
        "workspace.save_manually_edited_sheet" => WorkspaceActions.SaveManuallyEditedSheet(client, parameters),
        "workspace.close_document" => WorkspaceActions.CloseDocument(client, parameters),
        "workspace.close_documents" => WorkspaceActions.CloseDocuments(client, parameters),
        "workspace.close_project" => WorkspaceActions.CloseProject(client, parameters),
        "design.workspace.pull" => WorkspaceMirrorActions.Pull(parameters),
        "design.workspace.query" => WorkspaceMirrorActions.Query(parameters),
        "design.workspace.plan" => WorkspaceStateActions.Plan(parameters),
        "design.workspace.apply" => WorkspaceStateActions.Apply(client, parameters),
        "project.inspect" => NoParams(parameters, "project.inspect", WorkspaceActions.Inspect),
        "project.options.pull" => ProjectOptionsActions.Pull(parameters),
        "project.options.plan" => ProjectOptionsActions.Plan(parameters),
        "project.options.apply" => ProjectOptionsActions.Apply(parameters),
        "variant.inspect" => WorkspaceActions.InspectVariants(parameters),
        "design.variant.pull" => VariantMirrorActions.Pull(client, parameters),
        "design.variant.query" => VariantMirrorActions.Query(parameters),
        "design.variant.plan" => VariantStateActions.Plan(parameters),
        "design.variant.apply" => VariantStateActions.Apply(client, parameters),
        "design.variant.delete" => VariantDeleteActions.Delete(client, parameters),
        "system.script.apply" => SystemScriptActions.Apply(client, parameters),
        "system.script.plan" => SystemScriptActions.Plan(client, parameters),
        "design.variant.delete_plan" => VariantDeleteActions.Plan(client, parameters),
        "variant.apply" => VariantActions.Apply(parameters),
        "bom.activebom.inspect" => ActiveBomActions.Inspect(client, parameters),
        "bom.activebom.plan" => ActiveBomActions.Plan(client, parameters),
        "bom.activebom.apply" => ActiveBomActions.Apply(client, parameters),
        "bom.inspect" => BomActions.Inspect(parameters),
        "bom.diff" => BomActions.Diff(parameters),
        "bom.plan" => BomActions.Plan(client, parameters),
        "bom.apply" => BomActions.Apply(client, parameters),
        "bom.export" => BomActions.Export(client, parameters),
        "bom.validate" => BomValidationActions.Validate(parameters),
        "harness.inspect" => WorkspaceActions.InspectHarnesses(parameters),
        "multiboard.inspect" => MultiBoardActions.Inspect(client, parameters),
        "multiboard.native_types" => ReOverlay.Action("multiboard.native_types", client, parameters),
        "project.save_probe" => ProjectSave.Probe(client, parameters),
        "multiboard.apply" => MultiBoardActions.Apply(client, parameters),
        "multiboard.project.create" => MultiBoardProjectActions.Create(client, parameters),
        "project.import" => ProjectImportActions.Import(client, parameters),
        "multiboard.import_children" => MultiBoardProjectActions.ImportChildren(client, parameters),
        "multiboard.system.plan" => MultiBoardActions.SystemPlan(client, parameters),
        "multiboard.system.apply" => MultiBoardActions.SystemApply(client, parameters),
        "multiboard.erc.check" => MultiBoardActions.Erc(client, parameters),
        "multiboard.reconcile" => MultiBoardPreflight.Guarded("multiboard.reconcile", parameters, () => ReOverlay.Action("multiboard.reconcile", client, parameters)),
        "multiboard.author" => MultiBoardPreflight.Guarded("multiboard.author", parameters, () => ReOverlay.Action("multiboard.author", client, parameters)),
        "multiboard.assembly.inspect" => MultiBoardAssemblyActions.Inspect(client, parameters),
        "multiboard.assembly.initialize" => MultiBoardAssemblyActions.Initialize(client, parameters),
        "multiboard.assembly.mating_candidates" => MultiBoardAssemblyActions.MatingCandidates(client, parameters),
        "multiboard.assembly.validate" => MultiBoardAssemblyActions.Validate(client, parameters),
        "multiboard.assembly.waivers.apply" => MultiBoardAssemblyActions.ApplyWaivers(parameters),
        "multiboard.assembly.plan" => MultiBoardAssemblyActions.Plan(parameters),
        "multiboard.assembly.apply" => MultiBoardAssemblyActions.Apply(client, parameters),
        "design.mba.pull" => MbaMirrorActions.Pull(client, parameters),
        "design.check" => DesignCheckActions.Check(client, parameters),
        "project.review" => ProjectReviewActions.Run(client, parameters),
        "library.inspect" => LibraryActions.Inspect(client, parameters),
        "library.schdoc_symbols.inspect" => LibraryActions.InspectSchDocSymbols(client, parameters),
        "library.model_transform.inspect" => LibraryModelActions.Inspect(client, parameters),
        "library.cmplib.inspect" => CmpLibActions.Inspect(parameters),
        "library.cmplib.create.apply" => CmpLibCreateActions.Create(parameters),
        "library.model_transform.export_probe" => LibraryModelActions.ExportProbe(client, parameters),
        "library.model_transform.board_export_probe" => LibraryModelActions.BoardExportProbe(client, parameters),
        "library.model_transform.preview" => LibraryModelActions.Preview(client, parameters),
        "library.model_transform.apply" => LibraryModelActions.ApplyPreviewed(client, parameters),
        "library.model.normalize" => LibraryModelActions.Normalize(parameters),
        "library.initialize" => LibraryMutationActions.Initialize(client, parameters),
        "library.pad_mask.probe" => LibraryMutationActions.ProbePadMask(client, parameters),
        "library.plan" => LibraryMutationActions.Plan(parameters),
        "library.apply" => LibraryMutationActions.Apply(client, parameters),
        "library.refresh" => LibraryStateActions.Refresh(client, parameters),
        "library.import" => LibraryStateActions.Import(client, parameters),
        "library.state.plan" => LibraryStateActions.Plan(client, parameters),
        "library.state.canonicalize" => LibraryStateActions.Canonicalize(parameters),
        "library.release.prepare" => LibraryReleaseActions.Prepare(client, parameters),
        "library.release.publish" => LibraryReleaseActions.Publish(client, parameters),
        "library.state.lock.inspect" => ProviderStateLock.InspectAction(parameters),
        "library.state.review" => LibraryStateActions.Review(client, parameters),
        "library.state.apply" => LibraryStateActions.Apply(client, parameters),
        "library.converge" => LibraryStateActions.Converge(client, parameters),
        "library.recover" => LibraryStateActions.Recover(client, parameters),
        "library.generator.capture" => LibraryStateActions.CaptureGenerator(client, parameters),
        "library.transfer.plan" => LibraryTransferActions.Plan(client, parameters),
        "library.transfer.apply" => LibraryTransferActions.Apply(client, parameters),
        "library.package.compile" => LibraryPackageActions.Compile(parameters),
        "dblib.inspect" => DbLibActions.Inspect(parameters),
        "dblib.create.apply" => DbLibCreateActions.Create(parameters),
        "library.component_rule_check" => LibraryRuleCheckActions.Run(client, parameters),
        "library.report" => LibraryProcessActions.Report(client, parameters),
        "library.component_report" => LibraryProcessActions.ComponentReport(client, parameters),
        "library.make_from_board" => LibraryProcessActions.MakeFromBoard(client, parameters),
        "library.template.validate" => LibrarySchemaActions.ValidateTemplate(parameters),
        "library.template.plan" => LibrarySchemaActions.PlanTemplate(parameters),
        "library.template.apply" => LibrarySchemaActions.ApplyTemplate(parameters),
        "library.schema.plan" => LibrarySchemaActions.PlanMigration(parameters),
        "library.schema.apply" => LibrarySchemaActions.ApplyMigration(parameters),
        "schema.inspect" => SchemaMigrationActions.Inspect(parameters),
        "schema.migration.preview" => SchemaMigrationActions.Preview(parameters),
        "schema.migration.compatibility" => SchemaMigrationActions.Compatibility(parameters),
        "schema.migration.apply" => SchemaMigrationActions.Apply(parameters),
        "schema.migration.rollback" => SchemaMigrationActions.Rollback(parameters),
        "render.library" => RenderActions.RenderLibrary(client, parameters),
        "render.document" => RenderActions.RenderDocument(client, parameters),
        "render.schdoc.vector.probe" => ReOverlay.Action("render.schdoc.vector.probe", client, parameters),
        "visual.inspect" => VisualInspectionActions.Inspect(client, parameters),
        "outjob.discover" => OutJobActions.Discover(parameters),
        "outjob.inspect" => OutJobActions.Inspect(client, parameters),
        "outjob.validate" => OutJobActions.Validate(client, parameters),
        "outjob.compatibility_probe" => OutJobActions.CompatibilityProbe(client, parameters),
        "pcb.movie3d.probe" => Movie3dProbeActions.Probe(client, parameters),
        "outjob.activebom.create" => OutJobActions.CreateActiveBom(client, parameters),
        "outjob.attach" => OutJobActions.Attach(client, parameters),
        "outjob.outputs.plan" => OutJobOutputsActions.Plan(client, parameters),
        "outjob.outputs.apply" => OutJobOutputsActions.Apply(client, parameters),
        "project.documents.add" => OutJobActions.AddDocuments(client, parameters),
        "work.inventory" => WorkActions.Inventory(client, parameters),
        "work.remove" => WorkActions.Remove(client, parameters),
        "work.backups.run" => WorkActions.Backups(parameters),
        "design.outjob.pull" => OutJobMirrorActions.Pull(client, parameters),
        "design.outjob.plan" => OutJobStateActions.Plan(parameters),
        "design.outjob.apply" => OutJobStateActions.Apply(client, parameters),
        "outjob.apply" => OutJobActions.Apply(client, parameters),
        "outjob.run" => OutJobActions.Run(client, parameters),
        "si_pi.carriers.capture" => SiPiCarrierActions.Capture(client, parameters),
        "release.run" => ReleaseActions.Run(client, parameters),
        "project.package.apply" => ProjectPackageActions.Apply(client, parameters),
        "project.package.unpack" => ProjectPackageActions.Unpack(client, parameters),
        "draftsman.inspect" => ReOverlay.Action("draftsman.inspect", client, parameters),
        "draftsman.initialize" => ReOverlay.Action("draftsman.initialize", client, parameters),
        "draftsman.apply" => ReOverlay.Action("draftsman.apply", client, parameters),
        "draftsman.export_pdf" => ReOverlay.Action("draftsman.export_pdf", client, parameters),
        "design.draftsman.pull" => DraftsmanMirrorActions.Pull(client, parameters),
        "design.draftsman.query" => DraftsmanMirrorActions.Query(parameters),
        "design.draftsman.capture" => DraftsmanMirrorActions.Capture(client, parameters),
        "design.draftsman.initialize" => DraftsmanStateActions.Initialize(client, parameters),
        "design.draftsman.plan" => DraftsmanStateActions.Plan(parameters),
        "design.draftsman.apply" => DraftsmanStateActions.Apply(client, parameters),
        "design.draftsman.drawing.plan" => DraftsmanDrawingActions.Plan(client, parameters),
        "design.draftsman.drawing.apply" => DraftsmanDrawingActions.Apply(client, parameters),
        "design.draftsman.drawing.export" => DraftsmanDrawingActions.Export(client, parameters),
        "schematic.refresh" => SchematicStateActions.Refresh(client, parameters),
        "schematic.project.refresh" => SchematicStateActions.RefreshProject(client, parameters),
        "schematic.state.plan" => SchematicStateActions.Plan(parameters),
        "schematic.check" => SchematicStateActions.Check(client, parameters),
        "schematic.inspect" => SchematicActions.Inspect(client, parameters),
        "schematic.unions.inspect" => SchematicUnionActions.Inspect(client, parameters),
        "schematic.unions.plan" => SchematicUnionActions.Plan(client, parameters),
        "schematic.unions.apply" => SchematicUnionActions.Apply(client, parameters),
        "schematic.plan" => SchematicActions.Plan(client, parameters),
        "schematic.apply" => SchematicActions.Apply(client, parameters),
        "schematic.sheet_plan.validate" => SheetDrawingPlanActions.Validate(parameters),
        "schematic.sheet_plan.plan" => SheetDrawingPlanActions.Plan(parameters),
        "schematic.sheet_book.plan" => SheetDrawingBookActions.Plan(parameters),
        "schematic.sheet_book.apply" => SheetDrawingBookActions.Apply(client, parameters),
        "schematic.sheet_book.accept" => SheetDrawingBookActions.Accept(parameters),
        "schematic.sheet_plan.apply" => SheetDrawingPlanActions.Apply(client, parameters),
        "schematic.sheet_plan.pull" => SheetDrawingPlanActions.Pull(client, parameters),
        "schematic.document.set-sheet" => SchematicDocumentActions.SetSheet(client, parameters),
        "schematic.port_refs.inspect" => SchematicDocumentActions.PortCrossRefsInspect(client, parameters),
        "schematic.port_refs.apply" => SchematicDocumentActions.PortCrossRefsApply(client, parameters),
        "schematic.sheets.inspect" => SchematicDocumentActions.SheetsInspect(client, parameters),
        "schematic.sheets.apply" => SchematicDocumentActions.SheetsApply(client, parameters),
        "schematic.component_links.inspect" => SchematicComponentLinkActions.Inspect(client, parameters),
        "schematic.component_links.plan" => SchematicComponentLinkActions.Plan(client, parameters),
        "schematic.component_links.apply" => SchematicComponentLinkActions.Apply(client, parameters),
        "schematic.pin_swap_groups.inspect" => SchematicPinSwapGroupActions.Inspect(client, parameters),
        "schematic.pin_swap_groups.apply" => SchematicPinSwapGroupActions.Apply(client, parameters),
        "schematic.coords.round.plan" => SchematicCoordRoundActions.Plan(client, parameters),
        "schematic.coords.round.apply" => SchematicCoordRoundActions.Apply(client, parameters),
        "schematic.junctions.cross.plan" => SchematicJunctionCrossActions.Plan(client, parameters),
        "schematic.junctions.cross.apply" => SchematicJunctionCrossActions.Apply(client, parameters),
        "schematic.library.make" => LibraryUpdateActions.MakeSchematicLibrary(client, parameters),
        "pcb.reannotate.plan" => PcbReannotateActions.Plan(client, parameters),
        "pcb.reannotate.apply" => PcbReannotateActions.Apply(client, parameters),
        "schematic.annotate.plan" => SchematicAnnotateActions.Plan(client, parameters),
        "schematic.annotate.apply" => SchematicAnnotateActions.Apply(client, parameters),
        "schematic.parts_update.plan" => LibraryUpdateActions.SchematicPlan(client, parameters),
        "schematic.parts_update.apply" => LibraryUpdateActions.SchematicApply(client, parameters),
        "pcb.footprints_update.plan" => LibraryUpdateActions.PcbPlan(client, parameters),
        "pcb.footprints_update.apply" => LibraryUpdateActions.PcbApply(client, parameters),
        "schematic.connectivity.inspect" => ConnectivityActions.InspectSchematic(parameters),
        "fpga.pins.compare" => FpgaPinActions.Compare(parameters),
        "design.annotation_swap.inspect" => AnnotationSwapActions.Inspect(client, parameters),
        "design.annotation_swap.plan" => AnnotationSwapActions.Plan(client, parameters),
        "design.annotation_swap.apply" => AnnotationSwapActions.Apply(client, parameters),
        "design.annotation_swap.trial" => AnnotationSwapActions.Trial(client, parameters),
        "design.pad_ownership.probe" => PadOwnershipProbeActions.Probe(client, parameters),
        "harness.apply" => SchematicActions.Apply(client, parameters),
        "harness.document.create" => HarnessDocumentActions.Create(client, parameters),
        "harness.document.inspect" => HarnessDocumentActions.Inspect(client, parameters),
        "harness.wiring.apply" => HarnessWiringActions.Apply(client, parameters),
        "schematic.block.inspect" => ReusableBlockActions.Inspect(client, parameters),
        "schematic.block.apply" => ReusableBlockActions.Apply(client, parameters),
        "schematic.block.plan" => ReusableBlockActions.Plan(client, parameters),
        "schematic.block.from_sheet" => ReusableBlockActions.FromSheet(client, parameters),
        "schematic.block.sheet_from_symbol.plan" => ReusableBlockActions.SheetFromSymbol(client, parameters, false),
        "schematic.block.sheet_from_symbol.apply" => ReusableBlockActions.SheetFromSymbol(client, parameters, true),
        "schematic.block.sync.plan" => ReusableBlockActions.Sync(client, parameters, false),
        "schematic.block.sync.apply" => ReusableBlockActions.Sync(client, parameters, true),
        "schematic.channels.inspect" => ChannelActions.Inspect(client, parameters),
        "schematic.channels.plan" => ChannelActions.Plan(client, parameters),
        "schematic.channels.apply" => ChannelActions.Apply(client, parameters),
        "bulk.execute" => ExecuteBulk(client, parameters),
        "change_set.plan" => ChangeSetActions.Plan(client, parameters),
        "change_set.apply" => ChangeSetActions.Apply(client, parameters),
        "ipc_footprint.discover" => NoParams(parameters, "ipc_footprint.discover", () => IpcFootprintActions.Discover(client)),
        "ipc_footprint.options" => NoParams(parameters, "ipc_footprint.options", IpcFootprintActions.Options),
        "ipc_footprint.control_profile" => NoParams(parameters, "ipc_footprint.control_profile", IpcControlProfile.Inspect),
        "ipc_footprint.launcher_probe" => NoParams(parameters, "ipc_footprint.launcher_probe", () => IpcFootprintActions.LauncherProbe(client)),
        "ipc_footprint.batch" => IpcFootprintActions.Batch(client, parameters),
        "ipc_footprint.status" => IpcFootprintActions.Status(parameters),
        "ipc_footprint.single_probe" => IpcFootprintActions.SingleProbe(client, parameters),
        "ipc_footprint.finalize_focused" => IpcFootprintActions.FinalizeFocused(client, parameters),
        "pcb.inspect" => PcbActions.Inspect(client, parameters),
        "design.pcb.census" => PcbCensusActions.Inspect(client, parameters),
        "design.pcb.pull" => PcbMirrorActions.Pull(client, parameters),
        "design.pcb.plan" => DesignPcbStateActions.Plan(parameters),
        "design.pcb.apply" => DesignPcbStateActions.Apply(client, parameters),
        "design.pcb.copper.apply" => PcbCopperApplyActions.Apply(client, parameters),
        "pcb.grids.inspect" => PcbGridActions.Inspect(client, parameters),
        "pcb.grids.apply" => PcbGridActions.Apply(client, parameters),
        "pcb.advanced.inspect" => PcbAdvancedActions.Inspect(client, parameters),
        "pcb.construction.apply" => PcbConstructionActions.Apply(client, parameters),
        "pcb.maintenance.run" => PcbAdvancedActions.Maintain(client, parameters),
        "pcb.routing.inspect" => PcbAdvancedActions.Inspect(client, parameters),
        "pcb.routing.topology.inspect" => PcbTopologyActions.RoutingInspect(client, parameters),
        "pcb.readouts.inspect" => PcbReadoutActions.Inspect(client, parameters),
        "pcb.routing.context" => PcbRoutingPathActions.Context(client, parameters),
        "pcb.routing.paths.check" => PcbRoutingPathActions.Check(client, parameters),
        "pcb.routing.quality" => PcbRoutingPathActions.Quality(client, parameters),
        "pcb.routing.corridors" => PcbRoutingPathActions.Corridors(client, parameters),
        "pcb.routing.vias.suggest" => PcbRoutingPathActions.ViaSites(client, parameters),
        "pcb.routing.topology.apply" => PcbTopologyActions.RoutingApply(client, parameters),
        "pcb.routing.interactive.inspect" => PcbInteractiveRouteActions.Inspect(client, parameters),
        "pcb.routing.process.apply" => PcbInteractiveRouteActions.ProcessApply(client, parameters),
        "pcb.routing.fanout.plan" => PcbFanoutActions.Plan(client, parameters),
        "pcb.routing.fanout.apply" => PcbFanoutActions.Apply(client, parameters),
        "pcb.routing.tuning.plan" => PcbTuningActions.Plan(client, parameters),
        "pcb.routing.tuning.apply" => PcbTuningActions.Apply(client, parameters),
        "pcb.planes.inspect" => PcbTopologyActions.PlanesInspect(client, parameters),
        "pcb.planes.apply" => PcbTopologyActions.PlanesApply(client, parameters),
        "pcb.teardrops.inspect" => PcbTopologyActions.TeardropsInspect(client, parameters),
        "pcb.teardrops.apply" => PcbTopologyActions.TeardropsApply(client, parameters),
        "pcb.unions.inspect" => PcbBoardFinishActions.UnionsInspect(client, parameters),
        "pcb.unions.create" => PcbBoardFinishActions.UnionsCreate(client, parameters),
        "pcb.panel.inspect" => PanelActions.Inspect(client, parameters),
        "pcb.panel.plan" => PanelActions.Plan(client, parameters),
        "pcb.panel.apply" => PanelActions.Apply(client, parameters),
        "pcb.stitching.inspect" => PcbBoardFinishActions.StitchingInspect(client, parameters),
        "pcb.stitching.plan" => PcbBoardFinishActions.StitchingPlan(client, parameters),
        "pcb.diff_pairs.plan" => PcbDiffPairActions.Plan(client, parameters),
        "pcb.diff_pairs.apply" => PcbDiffPairActions.Apply(client, parameters),
        "pcb.xsignals.plan" => PcbXSignalActions.PlanAction(client, parameters),
        "pcb.xsignals.apply" => PcbXSignalActions.Apply(client, parameters),
        "pcb.stitching.apply" => PcbBoardFinishActions.StitchingApply(client, parameters),
        "pcb.unroute.plan" => PcbRoutingPathActions.UnroutePlan(client, parameters),
        "pcb.unroute.apply" => PcbRoutingPathActions.UnrouteApply(client, parameters),
        "pcb.via_fence.plan" => PcbRoutingPathActions.ViaFencePlan(client, parameters),
        "pcb.via_fence.apply" => PcbRoutingPathActions.ViaFenceApply(client, parameters),
        "pcb.pads.unused.plan" => PcbRoutingPathActions.UnusedPadsPlan(client, parameters),
        "pcb.pads.unused.apply" => PcbRoutingPathActions.UnusedPadsApply(client, parameters),
        "pcb.silkscreen.plan" => PcbBoardFinishActions.SilkscreenPlan(client, parameters),
        "pcb.placement.plan" => PcbPlacementActions.Plan(client, parameters),
        "pcb.groups.derive" => PcbGroupActions.Derive(client, parameters),
        "pcb.groups.plan" => PcbGroupActions.Plan(client, parameters),
        "pcb.components.rotation.plan" => PcbComponentRotationActions.Plan(client, parameters),
        "pcb.components.rotation.apply" => PcbComponentRotationActions.Apply(client, parameters),
        "pcb.groups.apply" => PcbGroupActions.Apply(client, parameters),
        "pcb.groups.move" => PcbGroupActions.Move(client, parameters),
        "pcb.silkscreen.apply" => PcbBoardFinishActions.SilkscreenApply(client, parameters),
        "pcb.testpoints.inspect" => PcbTopologyActions.TestpointsInspect(client, parameters),
        "pcb.testpoints.allocate" => PcbTopologyActions.TestpointsAllocate(client, parameters),
        "pcb.testpoints.validate" => PcbTopologyActions.TestpointsValidate(client, parameters),
        "pcb.testpoints.release" => PcbTopologyActions.TestpointsRelease(client, parameters),
        "pcb.drill_pairs.inspect" => PcbDrillActions.Inspect(client, parameters),
        "pcb.via_types.inspect" => PcbHoleActions.ViaTypesInspect(client, parameters),
        "pcb.padvia_links.inspect" => PadViaLibraryActions.LinksInspect(client, parameters),
        "library.pvlib.inspect" => PadViaLibraryActions.PvLibInspect(client, parameters),
        "library.pvlib.export" => PadViaLibraryActions.PvLibExport(client, parameters),
        "pcb.via_types.plan" => PcbHoleActions.ViaTypesPlan(client, parameters),
        "pcb.via_types.apply" => PcbHoleActions.ViaTypesApply(client, parameters),
        "pcb.holes.inspect" => PcbHoleActions.HolesInspect(client, parameters),
        "pcb.counterholes.plan" => PcbHoleActions.CounterholesPlan(client, parameters),
        "pcb.counterholes.apply" => PcbHoleActions.CounterholesApply(client, parameters),
        "pcb.board_regions.inspect" => PcbHoleActions.BoardRegionsInspect(client, parameters),
        "pcb.embedded_components.inspect" => PcbEmbeddedComponentActions.Inspect(client, parameters),
        "pcb.embedded_components.apply" => PcbEmbeddedComponentActions.Apply(client, parameters),
        "pcb.board_regions.plan" => PcbHoleActions.BoardRegionsPlan(client, parameters),
        "pcb.board_regions.apply" => PcbHoleActions.BoardRegionsApply(client, parameters),
        "pcb.drill_pairs.apply" => PcbDrillActions.Apply(client, parameters),
        "pcb.board_setup.inspect" => BoardSetupActions.Inspect(client, parameters),
        "pcb.mcad.inspect" => McadActions.Inspect(client, parameters),
        "pcb.mcad.apply" => McadActions.Apply(client, parameters),
        "pcb.enclosure.plan" => EnclosureActions.PlanAction(client, parameters),
        "pcb.enclosure.apply" => EnclosureActions.Apply(client, parameters),
        "pcb.mcad.export_step" => McadActions.ExportStep(client, parameters),
        "multiboard.assembly.export" => MbaExportActions.Export(client, parameters),
        "pcb.routing.constraints.apply" => PcbRuleActions.Apply(client, parameters),
        "pcb.mechanical.validate" => PcbAdvancedActions.ValidateMechanical(client, parameters),
        "pcb.eco.plan" => PcbEcoStateActions.Plan(client, parameters),
        "pcb.eco.preview" => PcbEcoActions.Preview(client, parameters),
        "pcb.eco.describe" => PcbEcoActions.Preview(client, parameters),
        "design.sync.check" => PcbEcoActions.SyncCheck(client, parameters),
        "pcb.eco_from_schematic" => PcbEcoStateActions.Apply(client, parameters),
        "pcb.connectivity.inspect" => ConnectivityActions.InspectPcb(client, parameters),
        "pcb.connectivity.plan" => ConnectivityActions.Plan(client, parameters),
        "pcb.connectivity.apply" => ConnectivityActions.Apply(client, parameters),
        "pcb.convert.plan" => PcbConvertActions.Plan(client, parameters),
        "pcb.convert.apply" => PcbConvertActions.Apply(client, parameters),
        "pcb.component_links.inspect" => ConnectivityActions.InspectPcb(client, parameters, linksOnly: true),
        "pcb.component_links.plan" => ConnectivityActions.Plan(client, parameters, linksOnly: true),
        "pcb.component_links.apply" => ConnectivityActions.Apply(client, parameters, linksOnly: true),
        "pcb.initialize" => PcbActions.Initialize(client, parameters),
        "pcb.drc" => PcbActions.RunDrc(client, parameters),
        "pcb.impedance.apply" => PcbActions.ApplyImpedance(client, parameters),
        "pcb.stackup.apply" => PcbStackupActions.Apply(client, parameters),
        "pcb.rules.apply" => PcbRuleActions.Apply(client, parameters),
        "pcb.dfm_fix.plan" => PcbDfmFixActions.Plan(client, parameters),
        "pcb.dfm_fix.apply" => PcbDfmFixActions.Apply(client, parameters),
        "pcb.rules.import" => PcbRuleImportActions.Import(client, parameters),
        "pcb.rules.export" => PcbRuleExportActions.Export(client, parameters),
        "pcb.constraints.inspect" => PcbRuleSystem.Inspect(client, parameters),
        "project.constraint_manager.migrate" => PcbRuleSystem.Migrate(client, parameters),
        "pcb.constraints.schematic_probe.apply" => PcbRuleSystem.SchematicProbeApply(client, parameters),
        "pcb.constraints.schematic.plan" => PcbRuleSystem.SchematicPlan(client, parameters),
        "pcb.constraints.schematic.apply" => PcbRuleSystem.SchematicApply(client, parameters),
        "pcb.constraints.clearance.plan" => PcbConstraintRuleWrite.Plan(client, parameters),
        "pcb.constraints.clearance.apply" => PcbConstraintRuleWrite.Apply(client, parameters),
        "pcb.constraints.rule.plan" => PcbConstraintRuleWrite.RulePlan(client, parameters),
        "pcb.constraints.rule.apply" => PcbConstraintRuleWrite.RuleApply(client, parameters),
        "pcb.board_shape.apply" => PcbActions.ApplyBoardShape(client, parameters),
        "design.snippet.inspect" => SnippetActions.List(client, parameters),
        "design.snippet.create.plan" => SnippetActions.CreatePlan(client, parameters),
        "design.snippet.create.apply" => SnippetActions.CreateApply(client, parameters),
        "design.snippet.place.plan" => SnippetActions.PlacePlan(client, parameters),
        "design.snippet.place.apply" => SnippetActions.PlaceApply(client, parameters),
        "pcb.room.inspect" => RoomActions.Inspect(client, parameters),
        "pcb.rooms.inspect" => PcbRoomStateActions.Inspect(client, parameters),
        "pcb.components.inspect" => PcbComponentStateActions.Inspect(client, parameters),
        "pcb.jumpers.inspect" => PcbJumperActions.Inspect(client, parameters),
        "pcb.jumpers.apply" => PcbJumperApplyActions.Apply(client, parameters),
        "pcb.copper.inspect" => PcbCopperActions.Inspect(client, parameters),
        "pcb.component_primitives.inspect" => PcbComponentStateActions.InspectPrimitives(client, parameters),
        "pcb.components.validate_placement" => PcbComponentStateActions.ValidatePlacement(client, parameters),
        "pcb.room.plan" => RoomPlanActions.Plan(client, parameters),
        "pcb.room.apply" => RoomActions.Apply(client, parameters),
        "pcb.room.verify" => RoomActions.Verify(client, parameters),
        "pcb.layout.replicate.plan" => RoomActions.ReplicatePlan(client, parameters),
        "pcb.cutouts.apply" => RoomActions.ApplyCutouts(client, parameters),
        "pcb.primitives.inspect" => PcbPrimitiveActions.Inspect(client, parameters),
        "pcb.primitives.apply" => PcbPrimitiveActions.Apply(client, parameters),
        "pcb.assembly_designators.apply" => PcbPrimitiveActions.AssemblyApply(client, parameters),
        "pcb.mechanical_layers.inspect" => PcbLayerActions.Inspect(client, parameters),
        "pcb.mechanical_layers.apply" => PcbLayerActions.Apply(client, parameters),
        "pcb.exchange.discover" => PcbExchangeActions.Discover(client, parameters),
        "pcb.import" => PcbExchangeActions.Import(client, parameters),
        "pcb.export" => PcbExchangeActions.Export(client, parameters),
        "schematic.export" => SchematicExchangeActions.Export(client, parameters),
        "project.scaffold.plan" => ProjectScaffoldActions.Plan(parameters),
        "project.scaffold.apply" => ProjectScaffoldActions.Apply(client, parameters),
        "project.convergence.plan" => ProjectConvergenceActions.Plan(client, parameters),
        "project.convergence.apply" => ProjectConvergenceActions.Apply(client, parameters),
        "logical.connectivity.plan" => LogicalConnectivityActions.Plan(parameters),
        "logical.connectivity.apply" => LogicalConnectivityActions.Apply(client, parameters),
        "symbol.placement.plan" => SymbolPlacementActions.Plan(parameters),
        "symbol.placement.apply" => SymbolPlacementActions.Apply(client, parameters),
        "schematic.pin.terminal.hunt" => PinTerminalActions.Hunt(client, parameters),
        "schematic.pin.terminal.dm.hunt" => PinTerminalActions.HuntCompiled(parameters),
        "schematic.pin.terminal.svg.hunt" => PinTerminalActions.HuntSvg(client, parameters),
        "project.compile" => WorkspaceActions.Compile(client, parameters, includeDiagnostics: false),
        "project.compile_diagnostics" => WorkspaceActions.Compile(client, parameters, includeDiagnostics: true),
        "project.snapshot" => ProjectSnapshotActions.Snapshot(client, parameters),
        "project.semantic_diff" => ProjectSnapshotActions.Diff(parameters),
        "project.documents.compare" => DocumentCompareActions.Compare(client, parameters),
        "project.compile_incremental" => ProjectSnapshotActions.CompileIncremental(client, parameters),
        "project.compile.explain" => CompileExplainActions.Explain(client, parameters),
        "design.state.inspect" => DesignStateActions.Inspect(client, parameters),
        "design.state.diff" => DesignStateActions.Diff(parameters),
        "design.state.plan" => DesignStateActions.Plan(client, parameters),
        "design.state.apply" => DesignStateActions.Apply(client, parameters),
        "schematic.topology.inspect" => SchematicTopologyActions.Inspect(client, parameters),
        "project.parameters.inspect" => ProjectParameterActions.Inspect(parameters),
        "project.parameters.apply" => ProjectParameterActions.Apply(client, parameters),
        "workspace.messages" => WorkspaceActions.InspectMessages(parameters),
        "workspace.messages.clear" => WorkspaceActions.ClearMessages(parameters),
        "diagnostic.resolve" => DiagnosticActions.Resolve(client, parameters),
        "design.cross_probe.inspect" => CrossProbeActions.Inspect(client, parameters),
        "design.swap_optimizer.probe" => SwapOptimizerActions.Probe(client, parameters),
        "design.swap_optimizer.run" => SwapOptimizerActions.Run(client, parameters),
        "design.pin_swap_option.set" => SwapOptimizerActions.PinSwapOption(client, parameters),
        "system.native_bindings.status" => NativeBindings.Status(client, parameters),
        "altium.settings.get" => SettingsActions.Get(client, parameters),
        "altium.settings.apply" => SettingsActions.Apply(client, parameters),
        "altium.settings.census" => SettingsCensus.Census(client, parameters),
        "altium.settings.backup_probe" => SettingsCensus.BackupProbe(client, parameters),
        "settings.inspect" => SettingsUmbrella.Inspect(client, parameters),
        "settings.plan" => SettingsUmbrella.Plan(client, parameters),
        "settings.apply" => SettingsUmbrella.Apply(client, parameters),
        "settings.restore" => SettingsUmbrella.Restore(client, parameters),
        "settings.export" => SettingsUmbrella.Export(client, parameters),
        "settings.import" => SettingsUmbrella.Import(client, parameters),
        "system.upgrade_gate.fingerprint" => UpgradeGateState.FingerprintAction(parameters),
        "system.upgrade_gate.status" => UpgradeGateState.Status(parameters),
        "system.upgrade_gate.run" => UpgradeGateState.Run(client, parameters),
        "system.upgrade_gate.accept_canary" => UpgradeGateState.AcceptCanary(parameters),
        "system.process_policy.inspect" => NativeProcessPolicy.Inspect(client, parameters),
        "vcs.inspect" => VcsActions.Inspect(client, parameters),
        "vcs.initialize" => VcsActions.Initialize(client, parameters),
        "vcs.stage" => VcsActions.Stage(client, parameters),
        "vcs.commit" => VcsActions.Commit(client, parameters),
        "vcs.update" => VcsActions.Update(client, parameters),
        "vcs.revert" => VcsActions.Revert(client, parameters),
        "vcs.push" => VcsActions.Push(client, parameters),
        "vcs.refs.plan" => VcsActions.RefsPlan(client, parameters),
        "vcs.refs.apply" => VcsActions.RefsApply(client, parameters),
        _ => TestHostDiagnostics.TryRun(client, action, parameters) ?? throw new ApiException(409, "CAPABILITY_NOT_PROMOTED", $"Action {action} has no promoted managed handler.")
    };

    private static object ExecuteBulk(IClient client, JsonElement parameters)
    {
        JsonFields.Only(parameters, "bulk.execute params", "operations", "continue_on_error");
        if (parameters.ValueKind != JsonValueKind.Object || !parameters.TryGetProperty("operations", out var operations) || operations.ValueKind != JsonValueKind.Array)
            throw new ApiException(400, "OPERATIONS_REQUIRED", "bulk.execute requires params.operations array.");
        var values = operations.EnumerateArray().ToArray();
        if (values.Length == 0 || values.Length > 256)
            throw new ApiException(400, "INVALID_OPERATION_COUNT", "bulk.execute requires 1..256 operations.");
        var continueOnError = JsonFields.Bool(parameters, "continue_on_error", false);
        // Capability pre-flight: an overlay-only step fails the whole request before the first step runs.
        ReOverlay.RequireActions(values.Where(value => value.ValueKind == JsonValueKind.Object && value.TryGetProperty("action", out var name) && name.ValueKind == JsonValueKind.String)
            .Select(value => value.GetProperty("action").GetString()!));
        var results = new List<object>();
        var failures = 0;
        var total = System.Diagnostics.Stopwatch.StartNew();
        using var batch = JobProgress.Batch();
        for (var index = 0; index < values.Length; index++)
        {
            var operation = values[index];
            if (operation.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "INVALID_BULK_OPERATION", $"Operation {index} must be an object.");
            JsonFields.Only(operation, $"bulk.execute operation {index}", "action", "params");
            if (!operation.TryGetProperty("action", out var actionValue) || actionValue.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(actionValue.GetString()))
                throw new ApiException(400, "INVALID_BULK_OPERATION", $"Operation {index} has no action.");
            var action = actionValue.GetString()!;
            batch.Step(index, values.Length, action);
            if (action == "bulk.execute")
                throw new ApiException(400, "NESTED_BULK_FORBIDDEN", "bulk.execute cannot contain itself.");
            if (action is "ipc_footprint.batch" or "ipc_footprint.single_probe")
                throw new ApiException(400, "ASYNC_ACTION_IN_BULK_FORBIDDEN", $"{action} owns Altium after returning a session id and cannot be safely composed inside bulk.execute.");
            var capability = CapabilityCatalog.Find(action) ?? throw new ApiException(404, "UNKNOWN_ACTION", $"Unknown bulk action: {action}");
            if (!capability.Maturity.StartsWith("available", StringComparison.Ordinal))
                throw new ApiException(409, "CAPABILITY_NOT_PROMOTED", $"Bulk action {action} is not promoted.");
            var itemParams = operation.TryGetProperty("params", out var paramsValue) ? paramsValue : EmptyObject;
            if (itemParams.ValueKind != JsonValueKind.Object)
                throw new ApiException(400, "INVALID_BULK_OPERATION", $"Operation {index} params must be an object.");
            if ((action is "library.inspect" or "schematic.inspect" or "pcb.inspect" or "schematic.block.inspect" or "pcb.room.inspect") && !itemParams.TryGetProperty("artifact_path", out _))
                throw new ApiException(400, "BULK_INSPECTION_REQUIRES_ARTIFACT", $"{action} inside bulk.execute requires an allowlisted artifact_path so primitive data is not retained in the bulk result.");
            using var profOperation = Prof.Span("bulk.operation", action);
            var timer = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var result = Execute(client, action, itemParams);
                timer.Stop();
                results.Add(new
                {
                    index,
                    action,
                    status = "succeeded",
                    elapsed_ms = Math.Round(timer.Elapsed.TotalMilliseconds, 3),
                    result
                });
            }
            catch (Exception ex)
            {
                failures++;
                timer.Stop();
                // A declared missing input file is the caller's bad path here too (the outermost Execute maps it the same way).
                var error = ex is ApiException api ? new ApiError(api.Code, api.Message, api.Details)
                    : MissingFile(ex, action, itemParams) is { } missingFile ? new ApiError(missingFile.Code, missingFile.Message, missingFile.Details)
                    : new ApiError("ALTIUM_OPERATION_FAILED", ex.Message);
                results.Add(new
                {
                    index,
                    action,
                    status = "failed",
                    elapsed_ms = Math.Round(timer.Elapsed.TotalMilliseconds, 3),
                    error
                });
                if (!continueOnError)
                    break;
            }
        }
        total.Stop();
        return new
        {
            status = failures == 0 && results.Count == values.Length ? "succeeded" : "partial",
            requested = values.Length,
            completed = results.Count,
            failures,
            elapsed_ms = Math.Round(total.Elapsed.TotalMilliseconds, 3),
            results
        };
    }

    private static object NoParams(JsonElement parameters, string action, Func<object> execute)
    {
        JsonFields.Only(parameters, $"{action} params");
        return execute();
    }

    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement.Clone();
}
