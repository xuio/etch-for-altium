using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Etch.Plugin;

/// <summary>What the window-free sign-in state read returned (SIGNIN-PRE3). Only <see cref="SignInReadState.Read"/>
/// carries real values; every other state means "not proven signed in".</summary>
internal enum SignInReadState
{
    /// <summary>No reader in this build (the read path lives in the private overlay).</summary>
    Unavailable,
    /// <summary>Altium's EDMS module is not loaded (never loaded by etch).</summary>
    ModuleNotLoaded,
    /// <summary>The module image did not match the verified layout: nothing was read.</summary>
    Unverified,
    /// <summary>Altium has not created its server-manager singleton (never created by etch).</summary>
    NoSingleton,
    /// <summary>The two field reads ran (IsConnected, IsLoggedInToCloud).</summary>
    Read,
}

internal readonly record struct SignInRead(SignInReadState State, bool Connected, bool LoggedInToCloud, string Detail = "");

/// <summary>
/// SIGNIN-PRE3: two window-free preflights, run BEFORE any native call of an action that opens a PrjMbd and runs
/// Altium's multi-board ERC (WorkspaceManager:RunERC). Altium-free (file text + an injected state read) so the
/// MultiBoardSystemPlanTests table runs it on fakes.
/// (a) MULTIBOARD_CHILD_PROJECT_MISSING: a child .PrjPcb listed by the PrjMbd does not exist. Cause confirmed by
///     SIGNIN-CAUSE1/3: with a child missing, Run ERC looks the project up on the server and raises a sign-in window.
/// (b) ALTIUM_SIGN_IN_REQUIRED (OWNER H244): a project with non-empty Workspace/A365 link fields runs only when
///     IsConnected AND IsLoggedInToCloud read true. Offline projects (all link fields empty) are not gated and the
///     state is not even read.
/// </summary>
internal static class MultiBoardPreflightCore
{
    internal const string ChildMissingCode = "MULTIBOARD_CHILD_PROJECT_MISSING";
    /// <summary>Same code as DialogStructuralIdentity.SignInCode; the preflight refusal carries subtype "preflight"
    /// (no window was raised, no dialog stop is set).</summary>
    internal const string SignInCode = "ALTIUM_SIGN_IN_REQUIRED";
    internal const string SignInHint = "Sign in to Altium yourself, then retry. etch never signs in.";

    /// <summary>Project-file keys that link a project to a Workspace / Altium 365 server when their value is non-empty
    /// (SIGNIN-PRE1 detector). ContentTypeGUID (a project-kind constant), WORKSPACECOL* (view colours), DesignItemId and
    /// SourceLibraryName are not links.</summary>
    internal static readonly string[] WorkspaceLinkKeys =
        ["ManagedProjectGUID", "VaultGUID", "RevisionGUID", "DItemRevisionGUID", "ReleaseItemID", "PrefsVaultGUID", "PrefsRevisionGUID"];

    private static readonly Regex Section = new(@"^\s*\[(?<name>[^\]]+)\]\s*$", RegexOptions.CultureInvariant);
    private static readonly Regex DocumentSection = new(@"^Document[0-9]+$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static IEnumerable<(string Section, string Key, string Value)> Entries(string text)
    {
        var section = "";
        foreach (var raw in text.TrimStart('\uFEFF').Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var header = Section.Match(line);
            if (header.Success) { section = header.Groups["name"].Value.Trim(); continue; }
            var eq = line.IndexOf('=');
            if (eq > 0)
                yield return (section, line[..eq].Trim(), line[(eq + 1)..].Trim());
        }
    }

    /// <summary>The DocumentPath values of the PrjMbd's [DocumentN] sections that name a .PrjPcb, as written.</summary>
    internal static string[] ChildProjectPaths(string prjMbdText) =>
        Entries(prjMbdText).Where(e => DocumentSection.IsMatch(e.Section) && e.Key.Equals("DocumentPath", StringComparison.OrdinalIgnoreCase)
                && e.Value.EndsWith(".PrjPcb", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Value).ToArray();

    /// <summary>Windows path of <paramref name="value"/> relative to the folder of <paramref name="baseFile"/>
    /// ("." and ".." folded; absolute and UNC values kept). Pure string work, the same on the Mac test host.</summary>
    internal static string ResolveWindowsPath(string baseFile, string value)
    {
        var v = value.Replace('/', '\\');
        var absolute = v.StartsWith(@"\\", StringComparison.Ordinal) || (v.Length >= 3 && v[1] == ':' && v[2] == '\\');
        var b = baseFile.Replace('/', '\\');
        var folder = b.LastIndexOf('\\') is var cut and >= 0 ? b[..cut] : "";
        var full = absolute ? v : folder + "\\" + v;
        var unc = full.StartsWith(@"\\", StringComparison.Ordinal);
        var parts = new List<string>();
        foreach (var part in (unc ? full[2..] : full).Split('\\'))
        {
            if (part is "" or ".") continue;
            if (part == "..") { if (parts.Count > 1) parts.RemoveAt(parts.Count - 1); continue; }
            parts.Add(part);
        }
        return (unc ? @"\\" : "") + string.Join('\\', parts);
    }

    /// <summary>The DocumentPath values of every [DocumentN] section of a PrjMbd, as written.</summary>
    internal static string[] DocumentPaths(string prjMbdText) =>
        Entries(prjMbdText).Where(e => DocumentSection.IsMatch(e.Section) && e.Key.Equals("DocumentPath", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Value).ToArray();

    /// <summary>The PrjMbd files among <paramref name="prjMbdPaths"/> that list <paramref name="documentPath"/> (an MbsDoc /
    /// MbaDoc) as a [DocumentN] entry, resolved against the PrjMbd folder (Windows paths, case-insensitive).</summary>
    internal static string[] OwningProjects(string documentPath, IEnumerable<string> prjMbdPaths, Func<string, string> readText)
    {
        var target = ResolveWindowsPath("", documentPath);
        return prjMbdPaths.Where(prj => DocumentPaths(readText(prj))
                .Any(doc => ResolveWindowsPath(prj, doc).Equals(target, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
    }

    /// <summary>SIGNIN-PRE3B shared preflight of one PrjMbd (file reads only, no native call): (a) every listed child
    /// .PrjPcb exists, else MULTIBOARD_CHILD_PROJECT_MISSING (checked first, the state is not read); (b) OWNER H244: a
    /// Workspace-linked PrjMbd or child runs only when Altium reads signed in, else ALTIUM_SIGN_IN_REQUIRED.</summary>
    internal static void Run(string action, string prjMbdPath, Func<string, bool> exists, Func<string, string> readText, Func<SignInRead> read)
    {
        var text = readText(prjMbdPath);
        RequireChildProjects(action, prjMbdPath, text, exists);
        var children = ChildProjectPaths(text).Select(child => ResolveWindowsPath(prjMbdPath, child)).ToArray();
        RequireSignInForLinkedProjects(action, [(prjMbdPath, text), .. children.Select(child => (child, readText(child)))], read);
    }

    /// <summary>(a) Refuse when a child project listed by the PrjMbd does not exist. Details name every missing child
    /// (as written and resolved against the PrjMbd folder).</summary>
    internal static void RequireChildProjects(string action, string prjMbdPath, string prjMbdText, Func<string, bool> exists)
    {
        var missing = ChildProjectPaths(prjMbdText).Select(p => new { document_path = p, resolved = ResolveWindowsPath(prjMbdPath, p) })
            .Where(c => !exists(c.resolved)).ToArray();
        if (missing.Length > 0)
            throw new ApiException(422, ChildMissingCode,
                $"{action}: {missing.Length} child project(s) of the PrjMbd do not exist; Altium would look them up on a server (sign-in window). Nothing was opened.",
                new { action, project_path = prjMbdPath, missing_child_projects = missing.Select(c => c.resolved).ToArray(), missing });
    }

    /// <summary>The Workspace link keys with a non-empty value in a project file's text (any section).</summary>
    internal static string[] WorkspaceLinkFields(string projectText) =>
        Entries(projectText).Where(e => e.Value.Length > 0 && WorkspaceLinkKeys.Contains(e.Key, StringComparer.OrdinalIgnoreCase))
            .Select(e => e.Key).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>(b) OWNER H244. <paramref name="projects"/> = (path, file text) of the PrjMbd and its existing children.
    /// No linked project: returns without calling <paramref name="read"/>. Linked: passes only when the read state is
    /// Read and both values are true; anything else (no reader, no module, unverified image, nil singleton, signed out,
    /// a throwing read) refuses with ALTIUM_SIGN_IN_REQUIRED, subtype "preflight".</summary>
    internal static void RequireSignInForLinkedProjects(string action, IEnumerable<(string Path, string Text)> projects, Func<SignInRead> read)
    {
        var linked = projects.Select(p => new { project_path = p.Path, fields = WorkspaceLinkFields(p.Text) }).Where(p => p.fields.Length > 0).ToArray();
        if (linked.Length == 0)
            return;
        SignInRead state;
        try { state = read(); }
        catch (Exception error) { state = new SignInRead(SignInReadState.Unverified, false, false, error.GetType().Name); }
        if (state is { State: SignInReadState.Read, Connected: true, LoggedInToCloud: true })
            return;
        throw new ApiException(403, SignInCode,
            $"{action}: the project is linked to an Altium Workspace / Altium 365 server and Altium is not signed in (or the state could not be read without a window); Altium's check was not started. {SignInHint}",
            new
            {
                subtype = "preflight",
                action,
                linked_projects = linked,
                sign_in_state = new { state = state.State.ToString(), is_connected = state.Connected, is_logged_in_to_cloud = state.LoggedInToCloud, detail = state.Detail },
                hint = SignInHint,
            });
    }
}
