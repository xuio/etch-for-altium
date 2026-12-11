using System;
using System.IO;
using System.Text.Json;

namespace Etch.Plugin;

/// <summary>SIGNIN-PRE3B: the one preflight every action that loads PrjMbd child projects natively runs before its first
/// native call (MultiBoardPreflightCore.Run on the real file system). Until the private overlay implements
/// <see cref="ISignInStateRe"/>, the state reads Unavailable and every Workspace-linked project is refused (fail closed);
/// offline projects never read the state. multiboard.project.create is excluded (it creates the PrjMbd).</summary>
internal static class MultiBoardPreflight
{
    /// <summary>Both preflights on a PrjMbd file; any other path (or a missing file) is left to the action's own lookup.</summary>
    internal static void ForProject(string action, string prjMbdPath)
    {
        if (!prjMbdPath.EndsWith(".PrjMbd", StringComparison.OrdinalIgnoreCase) || !File.Exists(prjMbdPath))
            return;
        MultiBoardPreflightCore.Run(action, prjMbdPath, File.Exists, File.ReadAllText, ReadSignInState);
    }

    /// <summary>With <c>project_path</c> given: checks that file (before the project load) and returns true. Without it the
    /// focused project is used: returns false and the caller checks the resolved path right after the lookup.</summary>
    internal static bool ForProjectParameter(string action, JsonElement parameters)
    {
        var requested = JsonFields.String(parameters, "project_path");
        if (string.IsNullOrWhiteSpace(requested))
            return false;
        ForProject(action, ServerConfig.Load().RequireAllowedPath(requested));
        return true;
    }

    /// <summary>A multiboard document: the PrjMbd itself, or an MbsDoc / MbaDoc checked through every PrjMbd in its folder
    /// that lists it (opening the document loads its owning project). A document no PrjMbd lists passes.</summary>
    internal static void ForDocument(string action, string documentPath)
    {
        if (documentPath.EndsWith(".PrjMbd", StringComparison.OrdinalIgnoreCase))
        {
            ForProject(action, documentPath);
            return;
        }
        var folder = Path.GetDirectoryName(documentPath);
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            return;
        foreach (var owner in MultiBoardPreflightCore.OwningProjects(documentPath, Directory.EnumerateFiles(folder, "*.PrjMbd"), File.ReadAllText))
            ForProject(action, owner);
    }

    /// <summary><see cref="ForDocument"/> on the allowed path in <paramref name="key"/>, when given.</summary>
    internal static void ForDocumentParameter(string action, JsonElement parameters, string key = "path")
    {
        if (JsonFields.String(parameters, key) is { Length: > 0 } value)
            ForDocument(action, ServerConfig.Load().RequireAllowedPath(value));
    }

    /// <summary>Overlay actions (multiboard.reconcile / author take an MbsDoc <c>path</c>): the preflight, then the action.</summary>
    internal static object Guarded(string action, JsonElement parameters, Func<object> run)
    {
        ForDocumentParameter(action, parameters);
        return run();
    }

    /// <summary>The window-free sign-in state read (private overlay); without it the state is Unavailable and a linked
    /// project is refused (fail closed).</summary>
    internal static SignInRead ReadSignInState() =>
        ReOverlay.Current?.SignIn?.ReadServerState() ?? new SignInRead(SignInReadState.Unavailable, false, false, "the sign-in state reader is not in this build");
}
