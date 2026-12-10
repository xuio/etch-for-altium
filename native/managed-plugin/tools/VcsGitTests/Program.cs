using System.Diagnostics;
using System.Text.Json.Nodes;
using Etch.Plugin;

// usage: VcsGitTests — branch/tag/fetch/fast-forward pull/remote readback against temp repos with local bare remotes.
var passed = 0;
var failed = 0;
void Case(string name, bool ok, string detail = "")
{
    if (ok) { passed++; Console.WriteLine("PASS " + name); }
    else { failed++; Console.WriteLine("FAIL " + name + ": " + detail); }
}
string? Refused(Action action)
{
    try { action(); return null; }
    catch (VcsGitRefusal refusal) { return refusal.Code; }
}
var git = VcsGitCore.FindGit() ?? throw new InvalidOperationException("git not found");
var root = Path.Combine(Path.GetTempPath(), "etch-vcs-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
string G(string cwd, params string[] args)
{
    var start = new ProcessStartInfo(git) { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    foreach (var a in args) start.ArgumentList.Add(a);
    start.Environment["GIT_TERMINAL_PROMPT"] = "0";
    using var p = Process.Start(start)!;
    var output = p.StandardOutput.ReadToEnd();
    var error = p.StandardError.ReadToEnd();
    p.WaitForExit();
    if (p.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)}: {error}");
    return output.Trim();
}
void Identity(string repo)
{
    G(repo, "config", "user.name", "Test");
    G(repo, "config", "user.email", "test@example.invalid");
    G(repo, "config", "commit.gpgsign", "false");
    G(repo, "config", "tag.gpgsign", "false");
}
void Commit(string repo, string file, string text, string message)
{
    File.WriteAllText(Path.Combine(repo, file), text);
    G(repo, "add", file);
    G(repo, "commit", "-q", "-m", message);
}
try
{
    var bare = Path.Combine(root, "remote.git");
    G(root, "init", "-q", "--bare", "-b", "main", bare);
    var work = Path.Combine(root, "work");
    G(root, "clone", "-q", bare, work);
    Identity(work);
    G(work, "switch", "-q", "-c", "main");
    var project = Path.Combine(work, "demo");
    Directory.CreateDirectory(project);
    Commit(work, "demo/Demo.PrjPcb", "[Design]\n", "project");
    Commit(work, "demo/Board.PcbDoc", "R1 value=10k\n", "board");
    G(work, "push", "-q", "-u", "origin", "main");
    G(work, "remote", "add", "vault", "https://alice:s3cr3t-token@example.invalid/vault.git");
    var board = Path.Combine(project, "Board.PcbDoc");
    var projFile = Path.Combine(project, "Demo.PrjPcb");
    var gate = new FakeGate();
    var core = new VcsGitCore(git, project);

    // ------------------------------------------------------------ readback and redaction
    var refs = core.Refs();
    var text = refs.ToJsonString();
    Case("refs: current branch, head and upstream", (string?)refs["branch"] == "main" && (string?)refs["upstream"] == "origin/main" && (int?)refs["ahead"] == 0 && (int?)refs["behind"] == 0 && (bool?)refs["clean"] == true, text);
    Case("refs: working copy root is the repository top in the caller's spelling", (string?)refs["working_copy_root"] == new DirectoryInfo(work).FullName, text);
    Case("refs: remotes listed with credentials redacted", text.Contains("https://***@example.invalid/vault.git") && !text.Contains("s3cr3t") && !text.Contains("alice"), text);
    Case("redact: user and password in any URL", VcsGitCore.Redact("fatal: https://u:p@h/x and ssh://git@h2/y") == "fatal: https://***@h/x and ssh://***@h2/y");
    Case("redact: plain paths and scp-style untouched", VcsGitCore.Redact(@"C:\r\remote.git git@host:x.git") == @"C:\r\remote.git git@host:x.git");
    // Process exception scope: git only, allow-listed subcommands, never push, refused before any process starts.
    var launched = Path.Combine(root, "launched.txt");
    var shell = OperatingSystem.IsWindows() ? @"C:\Windows\System32\cmd.exe" : "/bin/sh";
    Case("launcher: any other executable refused", Refused(() => GitProcess.Run(shell, root, TimeSpan.FromSeconds(5), ["-c", "echo x > " + launched])) == "VCS_PROCESS_REFUSED" && !File.Exists(launched));
    Case("launcher: powershell refused", Refused(() => GitProcess.Run("powershell.exe", root, TimeSpan.FromSeconds(5), ["status"])) == "VCS_PROCESS_REFUSED");
    Case("launcher: git-named lookalike refused", Refused(() => GitProcess.Run(Path.Combine(root, "git.cmd"), root, TimeSpan.FromSeconds(5), ["status"])) == "VCS_PROCESS_REFUSED");
    Case("launcher: push refused", Refused(() => GitProcess.Run(git, work, TimeSpan.FromSeconds(5), ["push", "origin", "main"])) == "VCS_PUSH_REFUSED");
    Case("launcher: PUSH (any case) refused", Refused(() => GitProcess.Run(git, work, TimeSpan.FromSeconds(5), ["Push"])) == "VCS_PUSH_REFUSED");
    Case("launcher: send-pack refused", Refused(() => GitProcess.Run(git, work, TimeSpan.FromSeconds(5), ["send-pack", bare])) == "VCS_PUSH_REFUSED");
    Case("launcher: core push via Run refused", Refused(() => new VcsGitCore(git, project).Run("push")) == "VCS_PUSH_REFUSED");
    Case("launcher: subcommand outside allow-list refused", Refused(() => GitProcess.Run(git, work, TimeSpan.FromSeconds(5), ["remote", "add", "x", bare])) == "VCS_GIT_SUBCOMMAND_REFUSED");
    Case("launcher: leading -c refused", Refused(() => GitProcess.Run(git, work, TimeSpan.FromSeconds(5), ["-c", "core.sshCommand=x", "fetch"])) == "VCS_GIT_SUBCOMMAND_REFUSED");
    Case("launcher: upload-pack helper refused", Refused(() => GitProcess.Run(git, work, TimeSpan.FromSeconds(5), ["fetch", "--upload-pack=touch " + launched, "origin"])) == "VCS_GIT_SUBCOMMAND_REFUSED" && !File.Exists(launched));
    Case("launcher: config write refused", Refused(() => GitProcess.Run(git, work, TimeSpan.FromSeconds(5), ["config", "core.sshCommand", "x"])) == "VCS_GIT_SUBCOMMAND_REFUSED");
    Case("launcher: config read allowed", GitProcess.Run(git, work, TimeSpan.FromSeconds(5), ["config", "user.name"]).Out.Trim() == "Test");
    Case("launcher: allow-list has no push", !GitProcess.Subcommands.Contains("push") && !GitProcess.Subcommands.Contains("remote"));
    Case("not a working copy: typed refusal", Refused(() => new VcsGitCore(git, root).Refs()) == "VCS_NOT_A_GIT_WORKING_COPY");

    // ------------------------------------------------------------ plan validation
    JsonObject Req(string op, string? name = null, string? message = null) => new() { ["operation"] = op, ["name"] = name, ["message"] = message };
    Case("unknown operation refused", Refused(() => core.PlanRefs(Req("merge"), gate)) == "VCS_REF_OPERATION_UNKNOWN");
    Case("branch name starting with a dash refused", Refused(() => core.PlanRefs(Req("branch.create", "-f"), gate)) == "VCS_REF_NAME_INVALID");
    Case("branch name with .. refused", Refused(() => core.PlanRefs(Req("branch.create", "a..b"), gate)) == "VCS_REF_NAME_INVALID");
    Case("missing branch name refused", Refused(() => core.PlanRefs(Req("branch.create"), gate)) == "VCS_REF_NAME_REQUIRED");

    // ------------------------------------------------------------ branch create / tag
    var plan = core.PlanRefs(Req("branch.create", "rev-b"), gate);
    Case("branch.create: plan is applicable and hash-bound", (bool?)plan["applicable"] == true && ((string)plan["plan_hash"]!).Length == 64, plan.ToJsonString());
    Case("plan hash is stable", (string?)core.PlanRefs(Req("branch.create", "rev-b"), gate)["plan_hash"] == (string?)plan["plan_hash"]);
    Case("apply with a wrong hash: stale", Refused(() => core.ApplyRefs(Req("branch.create", "rev-b"), new string('0', 64), gate)) == "VCS_REF_PLAN_STALE");
    var applied = core.ApplyRefs(Req("branch.create", "rev-b"), (string)plan["plan_hash"]!, gate);
    Case("branch.create: readback lists the branch at HEAD", applied["readback"]!["branches"]!.AsArray().Any(b => (string?)b!["name"] == "rev-b" && (string?)b["commit"] == (string?)applied["head_before"] && (bool?)b["current"] == false), applied.ToJsonString());
    var again = core.PlanRefs(Req("branch.create", "rev-b"), gate);
    Case("branch.create: existing branch is refused in the plan", (bool?)again["applicable"] == false && (string?)again["refusal"]!["code"] == "VCS_BRANCH_EXISTS");
    Case("branch.create: apply of a refused plan throws the refusal", Refused(() => core.ApplyRefs(Req("branch.create", "rev-b"), (string)again["plan_hash"]!, gate)) == "VCS_BRANCH_EXISTS");
    Case("tag.create: blank message refused", Refused(() => core.PlanRefs(Req("tag.create", "v1", "  "), gate)) == "VCS_TAG_MESSAGE_REQUIRED");
    Case("tag.create: message plans an annotated tag", (string?)core.PlanRefs(Req("tag.create", "v1", "first release"), gate)["plan"]!["effects"]!["tag_kind"] == "annotated");
    plan = core.PlanRefs(Req("tag.create", "v1", "first release"), gate);
    applied = core.ApplyRefs(Req("tag.create", "v1", "first release"), (string)plan["plan_hash"]!, gate);
    var tag = applied["readback"]!["tags"]!.AsArray().FirstOrDefault(t => (string?)t!["name"] == "v1");
    Case("tag.create: annotated tag on HEAD", tag is not null && (bool?)tag["annotated"] == true && (string?)tag["commit"] == (string?)applied["head_before"] && G(work, "cat-file", "-t", "v1") == "tag", applied.ToJsonString());
    Case("tag.create: existing tag never moved", (string?)core.PlanRefs(Req("tag.create", "v1", "again"), gate)["refusal"]!["code"] == "VCS_TAG_EXISTS");
    plan = core.PlanRefs(Req("tag.delete", "v1"), gate);
    core.ApplyRefs(Req("tag.delete", "v1"), (string)plan["plan_hash"]!, gate);
    Case("tag.delete: tag gone", G(work, "tag", "--list") == "");
    // A repository without a Git identity (as vcs.initialize makes it): lightweight tags work, annotated ones are
    // refused with the lightweight route named. Global and system config are hidden so the host's identity cannot leak in.
    var noIdentity = Path.Combine(root, "no-identity");
    var emptyConfig = Path.Combine(root, "empty.gitconfig");
    File.WriteAllText(emptyConfig, "");
    var priorGlobal = Environment.GetEnvironmentVariable("GIT_CONFIG_GLOBAL");
    var priorNoSystem = Environment.GetEnvironmentVariable("GIT_CONFIG_NOSYSTEM");
    Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", emptyConfig);
    Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
    try
    {
        G(root, "init", "-q", "-b", "main", noIdentity);
        File.WriteAllText(Path.Combine(noIdentity, "Demo.PrjPcb"), "[Design]\n");
        G(noIdentity, "add", "Demo.PrjPcb");
        G(noIdentity, "-c", "user.name=Init", "-c", "user.email=init@example.invalid", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "init");
        var plain = new VcsGitCore(git, noIdentity);
        var refusedAnnotated = plain.PlanRefs(Req("tag.create", "v0", "needs identity"), gate);
        Case("tag.create: annotated tag without identity refused in plan", (string?)refusedAnnotated["refusal"]?["code"] == "VCS_GIT_IDENTITY_REQUIRED" && ((string?)refusedAnnotated["refusal"]?["message"] ?? "").Contains("omit message"), refusedAnnotated.ToJsonString());
        var light = plain.PlanRefs(Req("tag.create", "v0"), gate);
        Case("tag.create: lightweight tag planned without identity", (bool?)light["applicable"] == true && (string?)light["plan"]!["effects"]!["tag_kind"] == "lightweight", light.ToJsonString());
        var lightApplied = plain.ApplyRefs(Req("tag.create", "v0"), (string)light["plan_hash"]!, gate);
        var lightTag = lightApplied["readback"]!["tags"]!.AsArray().FirstOrDefault(t => (string?)t!["name"] == "v0");
        Case("tag.create: lightweight tag on HEAD", lightTag is not null && (bool?)lightTag["annotated"] == false && G(noIdentity, "cat-file", "-t", "v0") == "commit", lightApplied.ToJsonString());
    }
    finally
    {
        Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", priorGlobal);
        Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", priorNoSystem);
    }

    // ------------------------------------------------------------ switch
    G(work, "switch", "-q", "rev-b");
    Commit(work, "demo/Board.PcbDoc", "R1 value=22k\n", "value change on rev-b");
    G(work, "switch", "-q", "main");
    Case("switch: already on branch refused", (string?)core.PlanRefs(Req("branch.switch", "main"), gate)["refusal"]!["code"] == "VCS_ALREADY_ON_BRANCH");
    Case("switch: unknown branch", Refused(() => core.PlanRefs(Req("branch.switch", "nope"), gate)) == "VCS_BRANCH_NOT_FOUND");
    File.WriteAllText(board, "R1 value=dirty\n");
    var dirty = core.PlanRefs(Req("branch.switch", "rev-b"), gate);
    Case("switch: dirty tree refused with the files", (string?)dirty["refusal"]!["code"] == "VCS_WORKING_TREE_DIRTY" && dirty["refusal"]!["details"]!.ToJsonString().Contains("Board.PcbDoc"), dirty.ToJsonString());
    G(work, "checkout", "--", "demo/Board.PcbDoc");
    File.WriteAllText(Path.Combine(project, "untracked.txt"), "x");
    Case("switch: untracked files do not count as dirty", (bool?)core.PlanRefs(Req("branch.switch", "rev-b"), gate)["applicable"] == true);
    gate.Open[board] = ("PCB", true);
    Case("switch: unsaved open document refused", (string?)core.PlanRefs(Req("branch.switch", "rev-b"), gate)["refusal"]!["code"] == "VCS_UNSAVED_DOCUMENTS");
    gate.Open[board] = ("PCB", false);
    gate.Open[projFile] = ("PRJPCB", false);
    plan = core.PlanRefs(Req("branch.switch", "rev-b"), gate);
    Case("switch: plan lists the changed files", plan["plan"]!["changed_files"]!.ToJsonString() == "[\"demo/Board.PcbDoc\"]", plan.ToJsonString());
    applied = core.ApplyRefs(Req("branch.switch", "rev-b"), (string)plan["plan_hash"]!, gate);
    Case("switch: on the branch with its content", (string?)applied["readback"]!["branch"] == "rev-b" && File.ReadAllText(board).Contains("22k"), applied.ToJsonString());
    Case("switch: only the changed open document was closed and reopened", gate.Log.SequenceEqual(new[] { "close " + board, "reopen " + board }), string.Join("|", gate.Log));
    Case("switch: reopened document is not modified", applied["reopened_documents"]!.ToJsonString().Contains("\"modified\":false"), applied.ToJsonString());
    gate.Log.Clear();
    G(work, "switch", "-q", "main");
    G(work, "switch", "-q", "-c", "proj-change");
    Commit(work, "demo/Demo.PrjPcb", "[Design]\nX=1\n", "project change");
    G(work, "switch", "-q", "main");
    Case("switch: changing the open project file refused (would raise a reload dialog)", (string?)core.PlanRefs(Req("branch.switch", "proj-change"), gate)["refusal"]!["code"] == "VCS_CHANGES_OPEN_PROJECT_FILE");
    plan = core.PlanRefs(Req("branch.switch", "rev-b"), gate);
    Commit(work, "demo/other.txt", "y", "moves HEAD after review");
    Case("switch: HEAD moved after review is stale", Refused(() => core.ApplyRefs(Req("branch.switch", "rev-b"), (string)plan["plan_hash"]!, gate)) == "VCS_REF_PLAN_STALE" && gate.Log.Count == 0);
    G(work, "reset", "-q", "--hard", "HEAD~1");

    // ------------------------------------------------------------ branch delete
    Case("branch.delete: current branch refused", (string?)core.PlanRefs(Req("branch.delete", "main"), gate)["refusal"]!["code"] == "VCS_BRANCH_IS_CURRENT");
    Case("branch.delete: unmerged branch refused", (string?)core.PlanRefs(Req("branch.delete", "rev-b"), gate)["refusal"]!["code"] == "VCS_BRANCH_NOT_MERGED");
    G(work, "branch", "merged-one");
    plan = core.PlanRefs(Req("branch.delete", "merged-one"), gate);
    applied = core.ApplyRefs(Req("branch.delete", "merged-one"), (string)plan["plan_hash"]!, gate);
    Case("branch.delete: merged branch deleted", !applied["readback"]!["branches"]!.AsArray().Any(b => (string?)b!["name"] == "merged-one"));

    // ------------------------------------------------------------ fetch / pull (local bare remote only)
    var other = Path.Combine(root, "other");
    G(root, "clone", "-q", bare, other);
    Identity(other);
    Commit(other, "demo/Board.PcbDoc", "R1 value=47k\n", "remote change");
    G(other, "push", "-q", "origin", "main");
    Case("fetch: unknown remote", Refused(() => core.PlanRefs(Req("fetch", null) is var r && (r["remote"] = "nope") is not null ? r : r, gate)) == "VCS_REMOTE_NOT_FOUND");
    plan = core.PlanRefs(Req("fetch"), gate);
    applied = core.ApplyRefs(Req("fetch"), (string)plan["plan_hash"]!, gate);
    Case("fetch: upstream remote fetched, working copy untouched", (int?)applied["readback"]!["behind"] == 1 && File.ReadAllText(board).Contains("10k"), applied.ToJsonString());
    gate.Log.Clear();
    plan = core.PlanRefs(Req("pull"), gate);
    applied = core.ApplyRefs(Req("pull"), (string)plan["plan_hash"]!, gate);
    Case("pull: fast-forwarded to the upstream", (int?)applied["readback"]!["behind"] == 0 && (string?)applied["readback"]!["head"] == G(bare, "rev-parse", "main") && File.ReadAllText(board).Contains("47k"), applied.ToJsonString());
    Case("pull: changed open document closed and reopened", gate.Log.SequenceEqual(new[] { "close " + board, "reopen " + board }), string.Join("|", gate.Log));
    plan = core.PlanRefs(Req("pull"), gate);
    Case("pull: up to date is a no-op", (string?)core.ApplyRefs(Req("pull"), (string)plan["plan_hash"]!, gate)["status"] == "up-to-date");
    Commit(other, "demo/Board.PcbDoc", "R1 value=68k\n", "remote diverges");
    G(other, "push", "-q", "origin", "main");
    Commit(work, "demo/Board.PcbDoc", "R1 value=33k\n", "local diverges");
    var headBefore = G(work, "rev-parse", "HEAD");
    gate.Log.Clear();
    plan = core.PlanRefs(Req("pull"), gate);
    Case("pull: non-fast-forward refused, nothing merged", Refused(() => core.ApplyRefs(Req("pull"), (string)plan["plan_hash"]!, gate)) == "VCS_PULL_NOT_FAST_FORWARD"
        && G(work, "rev-parse", "HEAD") == headBefore && File.ReadAllText(board).Contains("33k") && gate.Log.Count == 0 && !File.Exists(Path.Combine(work, ".git", "MERGE_HEAD")));
    G(work, "switch", "-q", "rev-b");
    Case("pull: branch without upstream refused", Refused(() => core.PlanRefs(Req("pull"), gate)) == "VCS_NO_UPSTREAM");
    G(work, "switch", "-q", "main");

    // ------------------------------------------------------------ non-interactive, redacted failures
    G(work, "remote", "add", "closed", "https://bob:hunter2-token@127.0.0.1:9/x.git");
    var watch = Stopwatch.StartNew();
    string? message = null;
    try
    {
        var r = Req("fetch");
        r["remote"] = "closed";
        core.ApplyRefs(r, (string)core.PlanRefs(r, gate)["plan_hash"]!, gate);
    }
    catch (VcsGitRefusal refusal) { message = refusal.Code + " " + refusal.Message; }
    Case("fetch failure: typed, fast, no prompt, credentials redacted", message is not null && message.StartsWith("VCS_FETCH_FAILED") && !message.Contains("hunter2") && !message.Contains("bob") && watch.Elapsed < TimeSpan.FromSeconds(60), message ?? "no refusal");
}
catch (Exception ex)
{
    failed++;
    Console.WriteLine("FAIL harness: " + ex);
}
finally
{
    try
    {
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(root, true);
    }
    catch { }
}
Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;

sealed class FakeGate : IVcsDocumentGate
{
    internal readonly Dictionary<string, (string Kind, bool Modified)> Open = new(StringComparer.OrdinalIgnoreCase);
    internal readonly List<string> Log = [];
    public IReadOnlyList<string> Modified(string root) => Open.Where(d => d.Value.Modified && d.Key.StartsWith(root, StringComparison.OrdinalIgnoreCase)).Select(d => d.Key).ToArray();
    public bool IsOpenProject(string path) => Open.TryGetValue(path, out var d) && d.Kind == "PRJPCB";
    public IReadOnlyList<(string Path, string Kind)> Close(IReadOnlyCollection<string> paths)
    {
        var closed = new List<(string, string)>();
        foreach (var path in paths)
            if (Open.TryGetValue(path, out var d))
            {
                Log.Add("close " + path);
                Open.Remove(path);
                closed.Add((path, d.Kind));
            }
        return closed;
    }
    public JsonArray Reopen(IReadOnlyList<(string Path, string Kind)> closed)
    {
        var rows = new JsonArray();
        foreach (var (path, kind) in closed)
        {
            Log.Add("reopen " + path);
            Open[path] = (kind, false);
            rows.Add(new JsonObject { ["path"] = path, ["open"] = true, ["modified"] = false });
        }
        return rows;
    }
}
