using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Etch.Plugin;

/// <summary>A typed refusal from the Git ref core; the host maps it to an API error unchanged.</summary>
internal sealed class VcsGitRefusal(int status, string code, string message, JsonNode? details = null) : Exception(message)
{
    internal int Status { get; } = status;
    internal string Code { get; } = code;
    internal JsonNode? Details { get; } = details;
}

/// <summary>Open-document gate supplied by the host: which project documents are open/modified, and close/reopen them.</summary>
internal interface IVcsDocumentGate
{
    /// <summary>Open documents under <paramref name="root"/> with unsaved changes.</summary>
    IReadOnlyList<string> Modified(string root);
    /// <summary>Close the open documents among <paramref name="paths"/>; returns the closed paths with their document kinds.</summary>
    IReadOnlyList<(string Path, string Kind)> Close(IReadOnlyCollection<string> paths);
    /// <summary>Reopen documents closed by <see cref="Close"/>; returns readback rows (path, open, modified).</summary>
    JsonArray Reopen(IReadOnlyList<(string Path, string Kind)> closed);
    /// <summary>True when <paramref name="path"/> is an open project file (switching it underneath Altium would raise a reload dialog).</summary>
    bool IsOpenProject(string path);
}

internal sealed record GitResult(int Code, string Out, string Err);

/// <summary>
/// Branch, tag, fetch, fast-forward pull and remote readback for a project working copy. Altium's typed VCS API has no
/// ref operations, so these run the installed Git executable with a fixed argument list (no shell), non-interactively
/// (no credential prompts, no sign-in windows), and never print credentials. Push is not part of this core.
/// </summary>
internal sealed class VcsGitCore
{
    internal static readonly string[] Operations = ["branch.create", "branch.switch", "branch.delete", "tag.create", "tag.delete", "fetch", "pull"];
    private static readonly Regex UrlCredentials = new(@"(?<scheme>[a-zA-Z][a-zA-Z0-9+.\-]*://)(?<cred>[^/@\s]+)@", RegexOptions.Compiled);
    private readonly string _exe;
    private readonly TimeSpan _timeout;
    private string? _top;
    internal string Root { get; }

    internal VcsGitCore(string exe, string root, TimeSpan? timeout = null)
    {
        _exe = exe;
        Root = Path.GetFullPath(root);
        _timeout = timeout ?? TimeSpan.FromSeconds(120);
    }

    /// <summary>The Git executable: ETCH_GIT_EXE, then PATH, then the default Git for Windows location; null when absent.</summary>
    internal static string? FindGit()
    {
        var configured = Environment.GetEnvironmentVariable("ETCH_GIT_EXE");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return configured;
        var names = OperatingSystem.IsWindows() ? new[] { "git.exe" } : new[] { "git" };
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            foreach (var name in names)
            {
                var candidate = Path.Combine(dir.Trim('"'), name);
                if (File.Exists(candidate))
                    return candidate;
            }
        foreach (var candidate in new[] { @"C:\Program Files\Git\cmd\git.exe", @"C:\Program Files\Git\bin\git.exe" })
            if (File.Exists(candidate))
                return candidate;
        return null;
    }

    /// <summary>Replace user-info (user, password, token) in every URL in <paramref name="text"/> with ***.</summary>
    internal static string Redact(string? text) => text is null ? "" : UrlCredentials.Replace(text, match => match.Groups["scheme"].Value + "***@");

    internal GitResult Run(params string[] args)
    {
        var start = new ProcessStartInfo(_exe)
        {
            WorkingDirectory = Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        // Non-interactive: never prompt for credentials, never open a credential-manager or sign-in window.
        foreach (var option in new[] { "credential.interactive=never", "core.askPass=", "core.quotePath=false", "advice.detachedHead=false" })
        {
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(option);
        }
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GCM_INTERACTIVE"] = "never";
        start.Environment["GIT_ASKPASS"] = "";
        start.Environment["SSH_ASKPASS"] = "";
        start.Environment["GIT_SSH_COMMAND"] = "ssh -o BatchMode=yes";
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        start.Environment["LC_ALL"] = "C";
        start.Environment["GIT_EDITOR"] = "true";
        using var process = Process.Start(start) ?? throw new VcsGitRefusal(503, "VCS_GIT_START_FAILED", "The Git executable did not start.");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit((int)_timeout.TotalMilliseconds))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new VcsGitRefusal(504, "VCS_GIT_TIMEOUT", $"git {args.FirstOrDefault()} did not finish within {_timeout.TotalSeconds:0} s.");
        }
        process.WaitForExit();
        return new GitResult(process.ExitCode, stdout.Result, stderr.Result);
    }

    private string Must(string code, params string[] args)
    {
        var result = Run(args);
        if (result.Code != 0)
            throw new VcsGitRefusal(422, code, Redact(result.Err.Trim() is { Length: > 0 } err ? err : result.Out.Trim()), new JsonObject { ["git"] = args.FirstOrDefault(), ["exit_code"] = result.Code });
        return result.Out;
    }

    private string? Try(params string[] args)
    {
        var result = Run(args);
        return result.Code == 0 ? result.Out.Trim() : null;
    }

    // ------------------------------------------------------------------ readback

    /// <summary>Branches, tags, remotes (credentials redacted), HEAD, upstream and ahead/behind of the working copy.</summary>
    internal JsonObject Refs()
    {
        var top = Try("rev-parse", "--show-toplevel");
        if (top is null)
            throw new VcsGitRefusal(409, "VCS_NOT_A_GIT_WORKING_COPY", "The project folder is not inside a Git working copy.", new JsonObject { ["root"] = Root });
        // Keep the caller's spelling of the path (symlinks, drive-letter case, 8.3 names): walk up from the project
        // folder by the depth of its prefix inside the working copy instead of using Git's resolved top-level path.
        var prefix = (Try("rev-parse", "--show-prefix") ?? "").Trim('/');
        var walk = new DirectoryInfo(Root);
        foreach (var _ in prefix.Split('/', StringSplitOptions.RemoveEmptyEntries))
            walk = walk.Parent ?? walk;
        _top = walk.FullName.TrimEnd(Path.DirectorySeparatorChar);
        var branch = Try("symbolic-ref", "-q", "--short", "HEAD");
        var head = Try("rev-parse", "-q", "--verify", "HEAD^{commit}");
        var upstream = branch is null ? null : Try("rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{upstream}");
        int? ahead = null, behind = null;
        if (upstream is not null && head is not null && Try("rev-list", "--left-right", "--count", "HEAD...@{upstream}") is { } counts)
        {
            var parts = counts.Split('\t', ' ');
            if (parts.Length >= 2 && int.TryParse(parts[0], out var a) && int.TryParse(parts[^1], out var b))
                (ahead, behind) = (a, b);
        }
        var branches = new JsonArray();
        var tags = new JsonArray();
        var refs = Must("VCS_GIT_READ_FAILED", "for-each-ref", "--format=%(refname)%09%(objectname)%09%(objecttype)%09%(upstream:short)%09%(*objectname)", "refs/heads", "refs/tags");
        foreach (var line in Lines(refs))
        {
            var f = line.Split('\t');
            if (f.Length < 5)
                continue;
            if (f[0].StartsWith("refs/heads/", StringComparison.Ordinal))
                branches.Add(new JsonObject { ["name"] = f[0]["refs/heads/".Length..], ["commit"] = f[1], ["upstream"] = Empty(f[3]), ["current"] = f[0] == "refs/heads/" + branch });
            else
                tags.Add(new JsonObject { ["name"] = f[0]["refs/tags/".Length..], ["annotated"] = f[2] == "tag", ["commit"] = f[2] == "tag" ? Empty(f[4]) : f[1] });
        }
        var remotes = new SortedDictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var line in Lines(Try("config", "--get-regexp", @"^remote\..*\.(url|pushurl)$") ?? ""))
        {
            var space = line.IndexOf(' ');
            if (space < 0)
                continue;
            var key = line[..space];
            var dot = key.LastIndexOf('.');
            var name = key["remote.".Length..dot];
            var row = remotes.TryGetValue(name, out var existing) ? existing : remotes[name] = new JsonObject { ["name"] = name, ["url"] = null, ["push_url"] = null };
            row[key[(dot + 1)..] == "url" ? "url" : "push_url"] = Redact(line[(space + 1)..]);
        }
        return new JsonObject
        {
            ["working_copy_root"] = _top,
            ["branch"] = branch,
            ["detached"] = branch is null,
            ["head"] = head,
            ["upstream"] = upstream,
            ["ahead"] = ahead,
            ["behind"] = behind,
            ["clean"] = DirtyFiles().Count == 0,
            ["branches"] = branches,
            ["tags"] = tags,
            ["remotes"] = new JsonArray(remotes.Values.Select(v => (JsonNode)v).ToArray()),
            ["credentials_redacted"] = true
        };
    }

    /// <summary>Tracked files with staged or unstaged changes (untracked files do not count).</summary>
    internal IReadOnlyList<string> DirtyFiles() =>
        Lines(Must("VCS_GIT_READ_FAILED", "status", "--porcelain=v1", "--untracked-files=no")).Select(line => line.Length > 3 ? line[3..] : line).ToArray();

    // ------------------------------------------------------------------ plan / apply

    /// <summary>A hash-bound plan for one ref operation. Refusals are reported (applicable false), not thrown.</summary>
    internal JsonObject PlanRefs(JsonObject request, IVcsDocumentGate gate)
    {
        var operation = Str(request, "operation") ?? throw new VcsGitRefusal(400, "VCS_REF_OPERATION_REQUIRED", "operation is required: " + string.Join(", ", Operations));
        if (!Operations.Contains(operation))
            throw new VcsGitRefusal(400, "VCS_REF_OPERATION_UNKNOWN", operation, new JsonObject { ["allowed"] = new JsonArray(Operations.Select(o => (JsonNode)o).ToArray()) });
        var refs = Refs();
        var branch = (string?)refs["branch"];
        var head = (string?)refs["head"];
        var name = Str(request, "name");
        VcsGitRefusal? refusal = null;
        var effects = new JsonObject();
        var changed = new List<string>();
        string? target = null;
        switch (operation)
        {
            case "branch.create":
            {
                RefName(name, branch: true);
                target = Resolve(Str(request, "start_point") ?? "HEAD");
                if (RefExists("refs/heads/" + name))
                    refusal = new(409, "VCS_BRANCH_EXISTS", $"Branch '{name}' already exists.");
                effects["creates"] = "refs/heads/" + name;
                break;
            }
            case "branch.switch":
            {
                RefName(name, branch: true);
                if (!RefExists("refs/heads/" + name))
                    throw new VcsGitRefusal(404, "VCS_BRANCH_NOT_FOUND", $"Branch '{name}' does not exist.");
                target = Resolve("refs/heads/" + name);
                if (name == branch)
                    refusal = new(409, "VCS_ALREADY_ON_BRANCH", $"The working copy is already on '{name}'.");
                changed.AddRange(Changed(head, target));
                refusal ??= WorkingCopyRefusal(gate, changed);
                effects["switches_to"] = name;
                break;
            }
            case "branch.delete":
            {
                RefName(name, branch: true);
                if (!RefExists("refs/heads/" + name))
                    throw new VcsGitRefusal(404, "VCS_BRANCH_NOT_FOUND", $"Branch '{name}' does not exist.");
                target = Resolve("refs/heads/" + name);
                if (name == branch)
                    refusal = new(409, "VCS_BRANCH_IS_CURRENT", $"Refusing to delete the checked-out branch '{name}'; switch first.");
                else if (Run("merge-base", "--is-ancestor", target, "HEAD").Code != 0)
                    refusal = new(409, "VCS_BRANCH_NOT_MERGED", $"Branch '{name}' has commits not in the current branch; it is not deleted.");
                effects["deletes"] = "refs/heads/" + name;
                break;
            }
            case "tag.create":
            {
                RefName(name, branch: false);
                if (string.IsNullOrWhiteSpace(Str(request, "message")))
                    throw new VcsGitRefusal(400, "VCS_TAG_MESSAGE_REQUIRED", "tag.create makes annotated tags and requires a non-empty message.");
                target = Resolve(Str(request, "target") ?? "HEAD");
                if (RefExists("refs/tags/" + name))
                    refusal = new(409, "VCS_TAG_EXISTS", $"Tag '{name}' already exists; tags are never moved.");
                else if (string.IsNullOrWhiteSpace(Try("config", "user.email")) || string.IsNullOrWhiteSpace(Try("config", "user.name")))
                    refusal = new(409, "VCS_GIT_IDENTITY_REQUIRED", "Annotated tags need user.name and user.email in the repository's Git configuration.");
                effects["creates"] = "refs/tags/" + name;
                break;
            }
            case "tag.delete":
            {
                RefName(name, branch: false);
                if (!RefExists("refs/tags/" + name))
                    throw new VcsGitRefusal(404, "VCS_TAG_NOT_FOUND", $"Tag '{name}' does not exist.");
                target = Resolve("refs/tags/" + name);
                effects["deletes"] = "refs/tags/" + name;
                break;
            }
            case "fetch":
            {
                var remote = Str(request, "remote") ?? UpstreamRemote(branch) ?? "origin";
                if (Try("config", "--get", $"remote.{remote}.url") is null)
                    throw new VcsGitRefusal(404, "VCS_REMOTE_NOT_FOUND", $"No remote named '{remote}' is configured.");
                name = remote;
                effects["updates"] = $"refs/remotes/{remote}/*";
                break;
            }
            case "pull":
            {
                if (branch is null)
                    throw new VcsGitRefusal(409, "VCS_DETACHED_HEAD", "Pull needs a checked-out branch.");
                if (refs["upstream"] is null)
                    throw new VcsGitRefusal(409, "VCS_NO_UPSTREAM", $"Branch '{branch}' has no upstream to pull from.");
                name = (string?)refs["upstream"];
                refusal = WorkingCopyRefusal(gate, Array.Empty<string>());
                effects["fast_forward_only"] = true;
                effects["fetches"] = UpstreamRemote(branch);
                break;
            }
        }
        var plan = new JsonObject
        {
            ["schema"] = "org.etch.vcs-ref-plan",
            ["version"] = "1.0.0",
            ["operation"] = operation,
            ["name"] = name,
            ["message"] = operation == "tag.create" ? Str(request, "message") : null,
            ["target_commit"] = target,
            ["working_copy_root"] = refs["working_copy_root"]!.GetValue<string>(),
            ["branch"] = branch,
            ["head"] = head,
            ["changed_files"] = new JsonArray(changed.OrderBy(v => v, StringComparer.Ordinal).Select(v => (JsonNode)v).ToArray()),
            ["effects"] = effects,
            ["never"] = new JsonArray("merge", "rebase", "push", "force-move a ref")
        };
        return new JsonObject
        {
            ["plan"] = plan,
            ["plan_hash"] = Hash(plan),
            ["applicable"] = refusal is null,
            ["refusal"] = refusal is null ? null : new JsonObject { ["code"] = refusal.Code, ["message"] = refusal.Message, ["details"] = refusal.Details?.DeepClone() }
        };
    }

    /// <summary>Re-plan, require the reviewed hash, then apply. Switch/pull close changed open documents first and reopen them after.</summary>
    internal JsonObject ApplyRefs(JsonObject request, string expectedPlanHash, IVcsDocumentGate gate)
    {
        var planned = PlanRefs(request, gate);
        var actual = planned["plan_hash"]!.GetValue<string>();
        if (!string.Equals(actual, expectedPlanHash?.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new VcsGitRefusal(409, "VCS_REF_PLAN_STALE", "The ref plan changed after review; plan again.", new JsonObject { ["expected"] = expectedPlanHash, ["actual"] = actual });
        if (planned["refusal"] is JsonObject refusal)
            throw new VcsGitRefusal(409, refusal["code"]!.GetValue<string>(), refusal["message"]!.GetValue<string>(), refusal["details"]?.DeepClone());
        var plan = (JsonObject)planned["plan"]!;
        var operation = plan["operation"]!.GetValue<string>();
        var name = (string?)plan["name"];
        var target = (string?)plan["target_commit"];
        var before = (string?)plan["head"];
        JsonArray? reopened = null;
        var result = new JsonObject { ["status"] = "completed", ["operation"] = operation, ["plan_hash"] = actual };
        switch (operation)
        {
            case "branch.create":
                Must("VCS_BRANCH_CREATE_FAILED", "branch", "--no-track", name!, target!);
                break;
            case "branch.delete":
                Must("VCS_BRANCH_DELETE_FAILED", "branch", "-d", name!);
                break;
            case "tag.create":
                Must("VCS_TAG_CREATE_FAILED", "tag", "-a", name!, "-m", plan["message"]!.GetValue<string>(), target!);
                break;
            case "tag.delete":
                Must("VCS_TAG_DELETE_FAILED", "tag", "-d", name!);
                break;
            case "fetch":
                Must("VCS_FETCH_FAILED", "fetch", "--no-write-fetch-head", name!);
                break;
            case "branch.switch":
            {
                var paths = plan["changed_files"]!.AsArray().Select(v => Full(v!.GetValue<string>())).ToArray();
                var closed = gate.Close(paths);
                try
                {
                    Must("VCS_SWITCH_FAILED", "switch", "--no-guess", name!);
                }
                finally
                {
                    reopened = gate.Reopen(closed);
                }
                break;
            }
            case "pull":
            {
                var remote = UpstreamRemote((string?)plan["branch"])!;
                Must("VCS_FETCH_FAILED", "fetch", "--no-write-fetch-head", remote);
                var upstream = Resolve("@{upstream}");
                result["upstream_commit"] = upstream;
                if (upstream == before)
                {
                    result["status"] = "up-to-date";
                    break;
                }
                if (Run("merge-base", "--is-ancestor", "HEAD", upstream).Code != 0)
                    throw new VcsGitRefusal(409, "VCS_PULL_NOT_FAST_FORWARD", $"'{name}' has diverged from the local branch; pull only fast-forwards and never merges or rebases. Nothing in the working copy changed (remote-tracking refs were fetched).", new JsonObject
                    {
                        ["head"] = before,
                        ["upstream_commit"] = upstream,
                        ["merge_base"] = Try("merge-base", "HEAD", upstream)
                    });
                var changed = Changed(before, upstream);
                var unsaved = gate.Modified(_top ?? Root);
                if (unsaved.Count > 0)
                    throw new VcsGitRefusal(409, "VCS_UNSAVED_DOCUMENTS", "Save or close the modified open documents first.", Arr(unsaved));
                if (changed.Select(Full).FirstOrDefault(gate.IsOpenProject) is { } project)
                    throw new VcsGitRefusal(409, "VCS_CHANGES_OPEN_PROJECT_FILE", "The incoming commits change the open project file; Altium would ask to reload it. Close the project first.", new JsonObject { ["project"] = project });
                var closed = gate.Close(changed.Select(Full).ToArray());
                try
                {
                    Must("VCS_PULL_FAILED", "merge", "--ff-only", "--no-edit", upstream);
                }
                finally
                {
                    reopened = gate.Reopen(closed);
                }
                result["changed_files"] = Arr(changed);
                break;
            }
        }
        result["head_before"] = before;
        result["readback"] = Refs();
        result["reopened_documents"] = reopened;
        result["authority"] = "installed Git CLI (fixed argument list, non-interactive, credentials redacted) for refs; Altium native document close/reopen";
        return result;
    }

    // ------------------------------------------------------------------ helpers

    private VcsGitRefusal? WorkingCopyRefusal(IVcsDocumentGate gate, IReadOnlyCollection<string> changed)
    {
        var dirty = DirtyFiles();
        if (dirty.Count > 0)
            return new(409, "VCS_WORKING_TREE_DIRTY", "The working copy has uncommitted changes; commit or revert them first (a switch or pull never carries them along).", Arr(dirty));
        var unsaved = gate.Modified(_top ?? Root);
        if (unsaved.Count > 0)
            return new(409, "VCS_UNSAVED_DOCUMENTS", "Open documents have unsaved changes; save or close them first.", Arr(unsaved));
        if (changed.Select(Full).FirstOrDefault(gate.IsOpenProject) is { } project)
            return new(409, "VCS_CHANGES_OPEN_PROJECT_FILE", "The target changes the open project file; Altium would ask to reload it. Close the project first.", new JsonObject { ["project"] = project });
        return null;
    }

    private IReadOnlyList<string> Changed(string? from, string? to) =>
        from is null || to is null || from == to ? Array.Empty<string>() : Lines(Must("VCS_GIT_READ_FAILED", "diff", "--name-only", "--no-renames", from, to)).ToArray();

    private string? UpstreamRemote(string? branch) => branch is null ? null : Try("config", "--get", $"branch.{branch}.remote");

    private bool RefExists(string reference) => Run("show-ref", "--verify", "--quiet", reference).Code == 0;

    private string Resolve(string revision)
    {
        if (revision.StartsWith('-'))
            throw new VcsGitRefusal(400, "VCS_REVISION_INVALID", revision);
        return Try("rev-parse", "-q", "--verify", revision + "^{commit}") ?? throw new VcsGitRefusal(404, "VCS_REVISION_NOT_FOUND", $"'{revision}' does not name a commit.");
    }

    private void RefName(string? name, bool branch)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new VcsGitRefusal(400, "VCS_REF_NAME_REQUIRED", "name is required.");
        var ok = !name.StartsWith('-') && name != "HEAD" && name.Length <= 200
            && Run("check-ref-format", (branch ? "refs/heads/" : "refs/tags/") + name).Code == 0;
        if (!ok)
            throw new VcsGitRefusal(400, "VCS_REF_NAME_INVALID", $"'{name}' is not a valid {(branch ? "branch" : "tag")} name.");
    }

    private string Full(string relative) => Path.GetFullPath(Path.Combine(_top ?? Root, relative.Replace('/', Path.DirectorySeparatorChar)));

    private static JsonArray Arr(IEnumerable<string> values) => new(values.Select(v => (JsonNode)v).ToArray());
    private static string? Empty(string value) => string.IsNullOrEmpty(value) ? null : value;
    private static string? Str(JsonObject request, string key) => request[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    private static IEnumerable<string> Lines(string text) => text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0);
    internal static string Hash(JsonNode node) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(node.ToJsonString(new JsonSerializerOptions { WriteIndented = false })))).ToLowerInvariant();
}
