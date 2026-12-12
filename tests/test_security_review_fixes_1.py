"""Security confirm pass (findings 2, 3, 5 and the native part of 4).

- install-plugin.ps1: the admin root is never accepted from the runtime user, planted files are refused instead of being
  re-owned into trust, and no recursive icacls follows a junction or symbolic link.
- Dev scripts stage in the elevated account's own %TEMP%; the source-writer check covers every ancestor and -BuildOutput;
  `etch dev` (local) and `etch setup --from-source` use the same private-folder and writer rules.
- Sheet-plan and other candidate checks are anchored at a work root.
- Native output documents never name an Altium design file.

There is no PowerShell here: the .ps1 changes are covered by static order and argument tests (as SB and R2 did)."""
from __future__ import annotations

import json
import re
import subprocess
from pathlib import Path

import pytest

from test_output_folders import CLI, _error, _prepare, needs_cli

ROOT = Path(__file__).resolve().parents[1]
WINDOWS = ROOT / "windows"
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
PROVIDER = ROOT / "native/managed-plugin/src/Etch.ProviderData"


def _read(path: Path) -> str:
    return path.read_text(encoding="utf-8")


def _function(text: str, name: str) -> str:
    start = text.index(f"function {name}(")
    following = text.find("\nfunction ", start + 1)
    return text[start:following if following >= 0 else len(text)]


INSTALL = _read(WINDOWS / "install-plugin.ps1")
TREE = _function(INSTALL, "Protect-EtchTree")


# ---- finding 2(a): planted %ProgramData%\Etch -------------------------------------------------------------------

def test_admin_root_owned_by_the_runtime_user_is_refused_not_re_owned():
    # Old code: `if($allowed -notcontains $state.owner)` accepted the runtime user as owner of the RX (admin) root.
    assert "if($allowed -notcontains $state.owner)" not in TREE
    assert "$rootOwners=if($UserRights -eq 'RX'){@('S-1-5-18','S-1-5-32-544')}else{$allowed}" in TREE
    assert "if($rootOwners -notcontains $state.owner){throw" in TREE


def test_planted_files_below_the_admin_root_are_refused_before_anything_is_re_owned():
    owners = _function(INSTALL, "Assert-EtchTreeOwners")
    assert "if($UserRights -ne 'RX'){return}" in owners
    # Outside -Keep/-Writable only SYSTEM or Administrators may own a file; inside them also the runtime user.
    assert "$owners=if($Keep -contains $top -or $Writable -contains $top){$admins+@($UserSid)}else{$admins}" in owners
    assert "if($owners -notcontains $owner)" in owners and "throw \"Refusing ${Root}: files below it" in owners
    # Never a recursive re-own of the whole root (that is what laundered planted receipts and rollback scripts).
    assert "@($Root,'/setowner','*S-1-5-32-544','/T'" not in TREE
    assert "$commands+=,@($Root,'/setowner','*S-1-5-32-544','/Q')" in TREE
    first_check = TREE.index("Assert-EtchTreeOwners $Root (Get-EtchTreeEntries $Root)")
    create = TREE.index("if(-not $plan.exists){New-EtchProtectedDirectory")
    root_run = TREE.index("foreach($arguments in @($commands|Select-Object -First $rootCommandCount)){& $run $arguments}")
    second_check = TREE.index("Assert-EtchTreeOwners $Root (Get-EtchTreeEntries $Root)", root_run)
    child_owner = TREE.index("& $run @($child.FullName,'/setowner','*S-1-5-32-544','/T','/L','/Q')")
    assert first_check < create < root_run < second_check < child_owner
    # -Writable (provider-assets) is reset on every run, so the walk runs whenever a -Writable child exists.
    assert "if($plan.tree_scan){Assert-EtchTreeOwners" in TREE           # RX on every run (INSTSCAN1: M only when not right)
    # Both callers protect the admin root as RX with the Plugin tree kept and provider-assets writable.
    assert INSTALL.count("Protect-EtchTree -Root $programDataEtch -RuntimeUser $RuntimeUser -UserRights RX -Keep @('Plugin') -Writable @('provider-assets')") == 3


# ---- finding 2(b): icacls /T follows child links ----------------------------------------------------------------

def test_no_recursive_icacls_can_follow_a_junction_or_symbolic_link():
    # Old code: '/T','/Q' (no /L) on /setowner and /reset, so a child junction redirected them onto any folder.
    assert INSTALL.count("'/T','/L','/Q'") >= 6
    assert not re.search(r"'/T',(?!'/L')", INSTALL)
    walk = _function(INSTALL, "Get-EtchTreeEntries")
    assert "-Recurse" not in walk                                  # PS 5.1 -Recurse walks into junctions
    assert "$folder=$pending.Pop()" in walk and "Get-ChildItem -LiteralPath $folder -Force -ErrorAction Stop" in walk
    assert walk.count("[IO.FileAttributes]::ReparsePoint){throw") == 2       # the root and every entry
    assert "if($item.PSIsContainer){$pending.Push($item.FullName)}" in walk  # only after the link check


def test_config_acl_walks_the_tree_before_its_recursive_icacls():
    config = _function(INSTALL, "Protect-EtchConfigAcl")
    # The owner check (which walks the tree) runs first; the root is locked without /T; each recursive
    # command walks the tree again right before it runs.
    walk = config.index("Assert-EtchConfigOwners $Root $allowed")
    assert walk < config.index("$commands=@(,@($Root,'/setowner','*S-1-5-32-544','/Q'))")
    assert "{$null=Get-EtchTreeEntries $Root;& $run $arguments}" in config
    assert "@((Join-Path $Root '*'),'/reset','/T','/L','/Q')" in config
    # The writable cache is walked again right before its own recursive reset.
    assert "$null=Get-EtchTreeEntries $child;& $run @($child,'/reset','/T','/L','/Q')" in TREE


# ---- finding 3: dev scripts, writer check, etch dev local, --from-source ----------------------------------------

@pytest.mark.parametrize("name", ["etch-dev-install-host.ps1", "etch-dev-reload.ps1"])
def test_dev_scripts_stage_in_the_admins_own_temp_not_below_the_work_root(name):
    s = _read(WINDOWS / name)
    # Old code: $stage=Join-Path $WorkRoot 'src' (C:\Etch\incoming\etch-dev: the runtime user can rename etch-dev).
    assert "Join-Path $WorkRoot 'src'" not in s
    assert "$stage=Join-Path $env:TEMP ('etch-dev-' + [Guid]::NewGuid().ToString('N'))" in s
    assert "if(-not $env:TEMP -or -not [IO.Path]::IsPathRooted($env:TEMP)){throw" in s
    create = s.index("New-EtchPrivateFolder $stage\ntry {")
    assert create < s.index("tar -xzf $privateArchive -C $source") < s.index("} finally {\n    Remove-Item -LiteralPath $stage -Recurse -Force")
    assert "if(Test-Path -LiteralPath $Path){throw" in s                    # a planted name is refused, never reused


def test_dev_install_keeps_only_the_receipt_below_the_work_root():
    s = _read(WINDOWS / "etch-dev-install-host.ps1")
    assert "-ReceiptPath (Join-Path $WorkRoot $(if ($InstanceId) { \"last-install-$InstanceId.json\" } else { 'last-install.json' }))" in s
    # The stage is removed after the last script from it ran (install + server.json keys), before Altium starts.
    assert s.index("$keysScript = Join-Path $source") < s.index("} finally {") < s.index("Start-ScheduledTask -TaskName $launchTask")


def _writers(name: str) -> str:
    text = _read(WINDOWS / name)
    end = "}|Select-Object -First 5)\n}\n"
    start = text.index("# Who besides SYSTEM/Administrators")
    return text[start:text.index(end, start) + len(end)]


def test_writer_check_covers_every_ancestor_and_the_build_output():
    run = _writers("run-managed-plugin-install.ps1")
    assert run == _writers("deploy-managed-worker.ps1")
    # Old code: only Split-Path -Parent once (one parent level).
    assert "while($up){$items+=@{item=(Get-Item -LiteralPath $up -Force);rights=$ancestorRights;owners=$system}" in run
    assert "'DeleteSubdirectoriesAndFiles,Delete,ChangePermissions,TakeOwnership'" in run
    assert "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464" in run      # TrustedInstaller owns C:\
    deploy = _read(WINDOWS / "deploy-managed-worker.ps1")
    check = deploy.index("if($BuildOutput){$outputWriters=@(Get-EtchNonAdminWriters $BuildOutput)")
    assert deploy.index("$sourceWriters=@(Get-EtchNonAdminWriters $SourceRoot)") < check < deploy.index("if($writable.Count -gt 0){")


def test_setup_from_source_uses_the_same_writer_rule_verbatim():
    from etch_for_altium import etch_setup

    assert etch_setup.SOURCE_WRITERS_PS == _writers("run-managed-plugin-install.ps1")
    source = Path(etch_setup.__file__).read_text(encoding="utf-8")
    body = source[source.index("def _install_and_configure("):]
    check = body.index("check_source_root(TOOL_ROOT, allow_writable=bool(getattr(args, \"allow_writable_source\", False)), log=log)")
    assert check < body.index("build_output = build_from_source(altium, script_runner=script_runner)")
    assert "--allow-writable-source" in source


def test_setup_from_source_refuses_a_tree_a_non_admin_can_change():
    from etch_for_altium import etch_setup

    seen = []

    def runner(answer, code=0):
        def run(command):
            seen.append(command)
            return subprocess.CompletedProcess(["powershell"], code, answer, "")
        return run

    root = Path("C:/src/it's etch")
    with pytest.raises(etch_setup.SetupError) as refused:
        etch_setup.check_source_root(root, allow_writable=False, log=print, runner=runner('["C:\\\\src: S-1-5-11 can change it"]'))
    assert refused.value.code == "SOURCE_ROOT_WRITABLE"
    assert seen[-1].startswith(etch_setup.SOURCE_WRITERS_PS) and "Get-EtchNonAdminWriters 'C:" in seen[-1]
    assert "it''s etch'" in seen[-1]                                   # quoted as a PowerShell literal
    logged = []
    etch_setup.check_source_root(root, allow_writable=True, log=logged.append, runner=runner('["x: owner S-1-5-21-1"]'))
    assert logged and logged[0].startswith("WARNING (DEV): --allow-writable-source")
    etch_setup.check_source_root(root, allow_writable=False, log=print, runner=runner("[]"))
    for broken in (runner("", 1), runner("not json")):                 # fails closed when the check cannot run
        with pytest.raises(etch_setup.SetupError) as unchecked:
            etch_setup.check_source_root(root, allow_writable=True, log=print, runner=broken)
        assert unchecked.value.code == "SOURCE_ROOT_UNCHECKED"


def test_etch_dev_local_stages_in_an_owner_only_folder_and_removes_it(tmp_path, monkeypatch):
    from etch_for_altium import etch_ops, etch_platform, etch_setup

    made = []

    def private(prefix):
        made.append(prefix)
        folder = tmp_path / "private"
        folder.mkdir()
        return folder

    def powershell(script, *, file, arguments):
        assert Path(script).parent == tmp_path / "private" and Path(arguments[1]).parent == tmp_path / "private"
        return subprocess.CompletedProcess([script], 0, '{"status": "reloaded"}', "")

    monkeypatch.setattr(etch_setup, "private_temp_dir", private)
    monkeypatch.setattr(etch_ops, "_dev_archive", lambda archive: archive.write_bytes(b"tar"))
    monkeypatch.setattr(etch_platform, "run_powershell", powershell)
    # Old code: tempfile.TemporaryDirectory (not owner-only on Python < 3.12.4 or as SYSTEM).
    result = etch_ops._dev_deploy_local("etch-dev-reload.ps1", str(tmp_path / "incoming"), "default")
    assert made == ["etch-dev-"] and result["status"] == "reloaded"
    assert not (tmp_path / "private").exists()


# ---- finding 5: anchored candidate checks ---------------------------------------------------------------------

def test_sheet_plan_candidate_check_is_anchored_like_the_sheet_book():
    sheet = _read(PLUGIN / "SheetDrawingPlanActions.cs")
    # Old code: normalized.Contains("\\candidate") made C:\Etch\release\candidate_rev2\Top.SchDoc skip the sealed route.
    assert 'Contains("\\\\candidate"' not in sheet
    assert "private static bool IsCandidate(string path) => ServerConfig.IsCandidateOrDaily(path);" in sheet
    assert "private static bool IsCandidate(string path) => ServerConfig.IsCandidateOrDaily(path);" in _read(PLUGIN / "SheetDrawingBookActions.cs")
    apply = sheet[sheet.index("internal static object Apply("):]
    assert apply.index("var candidate = IsCandidate(request.TargetPath);") < apply.index("RequireSealedRoute(")
    config = _read(PLUGIN / "ServerConfig.cs")
    body = config[config.index("internal static bool IsCandidateOrDaily("):]
    assert "EtchPaths.IsCandidateTarget(full, DailyWorkRoot, Load().ReleaseRoots)" in body[:400]
    core = _read(ROOT / "native/managed-plugin/src/Etch.ProviderData/EtchPaths.cs")
    rule = core[core.index("public static bool IsCandidateTarget("):]
    assert "HasRootSegment(full, \"canaries\")" in rule[:600] and "DefaultReleaseRoots" in rule[:800]


def test_no_plugin_candidate_check_matches_a_folder_name_anywhere():
    unanchored = re.compile(r'Contains\((@?"[\\]*(candidat|canar)|\$"\{System\.IO\.Path\.DirectorySeparatorChar\}(canaries|candidates))'
                            r'|segment\.Contains\("(candidate|canar)"', re.IGNORECASE)
    hits = [f"{path.name}:{number}" for path in PLUGIN.rglob("*.cs") if not {"bin", "obj"} & set(path.parts)
            for number, line in enumerate(path.read_text(encoding="utf-8").splitlines(), 1) if unanchored.search(line)]
    assert hits == []
    assert 'EtchPaths.HasRootSegment(Path.GetFullPath(path), "canaries")' in _read(PLUGIN / "ProjectConvergenceActions.cs")
    assert 'if (!EtchPaths.HasRootSegment(full, "canaries"))' in _read(PLUGIN / "ProjectOptionsActions.cs")
    # design.swap_optimizer.run keeps the anchored canaries rule; design.pin_swap_option.set takes the candidate-target rule.
    assert _read(PLUGIN / "SwapOptimizerActions.cs").count('EtchPaths.HasRootSegment(pcbPath, "canaries")') == 1


@needs_cli
def test_a_release_folder_named_like_a_candidate_is_not_a_canary():
    def facts(path):
        return json.loads(subprocess.run(["dotnet", str(CLI), "etch-path-check", "--path", path],
                                         capture_output=True, text=True, check=True).stdout)
    for path in (r"C:\Etch\release\candidate_rev2\Top.SchDoc", r"C:\Etch\release\canaries\Top.SchDoc",
                 r"C:\Etch\work\candidate\Top.SchDoc"):
        assert not facts(path)["canaries"], path
    assert facts(r"C:\Etch\canaries\lane\Top.SchDoc")["canaries"]


# ---- finding 4 (native): output documents never name a design file ---------------------------------------------

@needs_cli
def test_design_file_test_covers_every_suffix_any_case_and_windows_name_tricks():
    def design(path):
        return json.loads(subprocess.run(["dotnet", str(CLI), "etch-path-check", "--path", path],
                                         capture_output=True, text=True, check=True).stdout)["design_file"]
    for suffix in (".SchDoc", ".PcbDoc", ".SchLib", ".PcbLib", ".IntLib", ".PrjPcb", ".PrjMbd", ".OutJob", ".LibPkg", ".DbLib"):
        assert design(rf"C:\Etch\work\x{suffix}") and design(rf"C:\Etch\work\x{suffix.upper()}"), suffix
    for trick in (r"C:\Etch\work\Main.PcbDoc.", r"C:\Etch\work\Main.PcbDoc .", r"C:\Etch\work\Main.PcbDoc::$DATA",
                  "C:/Etch/work/main.pcbdoc"):
        assert design(trick), trick
    for output in (r"C:\Etch\work\plan.json", r"C:\Etch\work\out.pdf", r"C:\Etch\work\PcbDoc.json", r"C:\Etch\work.PcbDoc\plan.json"):
        assert not design(output), output


@needs_cli
@pytest.mark.parametrize("field", ["plan_path", "state_path", "summary_path", "pdf_path", "receipt_path", "journal_path"])
def test_output_prepare_refuses_a_design_file_before_any_folder_is_created(tmp_path, field):
    body = _error(_prepare(tmp_path, f"{field}={tmp_path / 'new' / 'Main.PcbDoc'}"))
    assert body["code"] == "OUTPUT_IS_DESIGN_FILE"
    assert not (tmp_path / "new").exists()


def test_every_native_action_and_json_writer_refuses_design_outputs_first():
    core = _read(PROVIDER / "OutputFolderCore.cs")
    keys = core[core.index("DesignGuardedOutputKeys ="):]
    for key in ("plan_path", "state_path", "summary_path", "snapshot_path", "pdf_path", "publication_registry_path"):
        assert f'"{key}"' in keys.splitlines()[0], key
    managed = _read(PLUGIN / "ManagedActions.cs")
    execute = managed[managed.index("internal static object Execute("):]
    assert execute.index("OutputFolders.RefuseDesignOutputs(action, parameters);") < execute.index("PlanHandles.Run(action, parameters")
    # Calls resolved from a plan handle are checked again before they reach the dispatcher.
    assert execute.index("OutputFolders.RefuseDesignOutputs(inner, innerParameters);") < execute.index("Dispatch(client, inner, innerParameters)")
    # bulk.execute steps go through Execute, so they are checked too.
    assert "var result = Execute(client, action, itemParams);" in managed
    documents = _read(PROVIDER / "ProviderDocuments.cs")
    for writer in ("public static void Write(string path, JsonNode value)", "public static void WriteCompact(string path, JsonNode value)"):
        body = documents[documents.index(writer):]
        assert body.index('OutputFolderCore.RefuseDesignFile(path, "path");') < body.index("File.WriteAllText"), writer
    merkle = _read(PROVIDER / "DesignMerkle.cs")
    body = merkle[merkle.index("public static void WriteBomFree("):]
    assert body.index('OutputFolderCore.RefuseDesignFile(path, "path");') < body.index("File.WriteAllText")
    prepare = core[core.index("public static string[] Prepare("):]
    assert prepare.index("RefuseDesignFile(value, field);") < prepare.index("var path = requireAllowed(value);")


def test_config_tree_walks_skip_runtime_files_that_vanish_mid_walk():
    # INSTALL-LOCKS-RACE: `dev install --previous` failed after the stop because Get-EtchConfigAclState walked
    # C:\ProgramData\Etch\Plugin with `-Recurse -ErrorAction Stop` and another instance's document-locks\<hash>.json
    # vanished mid-walk. Only "not found" is skipped (a vanished file cannot carry trust); every other error stays fatal.
    vanished = _function(INSTALL, "Test-EtchVanished")
    for kind in ("ItemNotFoundException", "IO.FileNotFoundException", "IO.DirectoryNotFoundException"):
        assert kind in vanished
    assert "InnerException" in vanished
    # PS 5.1 reports a vanished folder as a plain IOException with COR_E_IO (live VM race repro); subclasses and other
    # codes (sharing violation 0x80070020) stay fatal, and so does access denied. No Test-Path guard: lock files come back
    # under the same name at once (the repro failed with one).
    assert "($e.GetType() -eq [IO.IOException] -and $e.HResult -eq -2146232800)" in vanished
    assert "UnauthorizedAccess" not in vanished and "Test-Path" not in vanished
    walk = _function(INSTALL, "Get-EtchTreeEntries")
    assert "catch{if(Test-EtchVanished $_){continue};throw}" in walk
    owners = _function(INSTALL, "Assert-EtchConfigOwners")
    assert "Get-Acl -LiteralPath $path -ErrorAction Stop" in owners
    assert "catch{if(Test-EtchVanished $_){continue};throw}" in owners
    state = _function(INSTALL, "Get-EtchConfigAclState")
    assert "-Recurse" not in state                                  # PS 5.1 -Recurse walks into junctions, and raced
    assert "Get-EtchTreeEntries $Root" in state and "$_.Name -eq 'server.json'" in state   # still every server.json
    assert "Get-Acl -LiteralPath $path -ErrorAction Stop" in state
    assert "catch{if(Test-EtchVanished $_){return};throw}" in state
