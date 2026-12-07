using System.Diagnostics;
using System.IO;
using System.Text;

namespace Etch.Plugin;

/// <summary>
/// The SECOND sanctioned exception to BannedSymbols "plugin-never-starts-processes" (owner decision 2026-12-07; the
/// first is the dialog recovery helper). It starts only the installed Git executable, with a fixed argument list
/// built by <see cref="VcsGitCore"/> (no shell, nothing passed through a command line string), non-interactively (no
/// credential prompt, no credential-manager or sign-in window, ssh in batch mode), and never pushes. Any other
/// executable, any Git subcommand outside <see cref="Subcommands"/> and every push are refused before a process
/// starts. tests/test_native_source_rules.py pins this file; tools/VcsGitTests proves the refusals.
/// </summary>
internal static class GitProcess
{
    /// <summary>The Git subcommands the ref core may run. "push" is never on this list.</summary>
    internal static readonly IReadOnlySet<string> Subcommands = new HashSet<string>(StringComparer.Ordinal)
    {
        "branch", "check-ref-format", "config", "diff", "fetch", "for-each-ref", "merge", "merge-base", "rev-list",
        "rev-parse", "show-ref", "status", "switch", "symbolic-ref", "tag"
    };

    /// <summary>Configuration forced on every run, ahead of the caller's arguments.</summary>
    internal static readonly string[] FixedOptions = ["credential.interactive=never", "core.askPass=", "core.quotePath=false", "advice.detachedHead=false"];

    /// <summary>Environment forced on every run: no terminal or credential-manager prompts, ssh in batch mode.</summary>
    internal static readonly IReadOnlyDictionary<string, string> FixedEnvironment = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["GIT_TERMINAL_PROMPT"] = "0",
        ["GCM_INTERACTIVE"] = "never",
        ["GIT_ASKPASS"] = "",
        ["SSH_ASKPASS"] = "",
        ["GIT_SSH_COMMAND"] = "ssh -o BatchMode=yes",
        ["GIT_OPTIONAL_LOCKS"] = "0",
        ["LC_ALL"] = "C",
        ["GIT_EDITOR"] = "true"
    };

    /// <summary>True when <paramref name="exe"/> names the Git executable (git.exe / git), whatever its folder.</summary>
    internal static bool IsGitExecutable(string? exe) =>
        !string.IsNullOrWhiteSpace(exe) && Path.GetFileName(exe) is { } name
        && (name.Equals("git.exe", StringComparison.OrdinalIgnoreCase) || name.Equals("git", StringComparison.Ordinal));

    /// <summary>Refuse anything this launcher must not run; returns normally only for an allow-listed Git call.</summary>
    internal static void Require(string exe, IReadOnlyList<string> args)
    {
        if (!IsGitExecutable(exe))
            throw new VcsGitRefusal(403, "VCS_PROCESS_REFUSED", "Only the installed Git executable may be started by the VCS ref core.");
        if (args.Count == 0 || args.Any(arg => arg is null))
            throw new VcsGitRefusal(403, "VCS_GIT_SUBCOMMAND_REFUSED", "A Git subcommand is required.");
        var subcommand = args[0];
        if (subcommand.Equals("push", StringComparison.OrdinalIgnoreCase) || subcommand.Equals("send-pack", StringComparison.OrdinalIgnoreCase))
            throw new VcsGitRefusal(403, "VCS_PUSH_REFUSED", "The Git ref core never pushes; push stays on the guarded native vcs.push route.");
        if (!Subcommands.Contains(subcommand))
            throw new VcsGitRefusal(403, "VCS_GIT_SUBCOMMAND_REFUSED", $"git {subcommand} is not on the VCS ref core's allow-list.");
        // Options that make Git run another program (fetch helpers, inline config) are never passed through.
        if (args.Skip(1).Any(arg => arg.StartsWith("--upload-pack", StringComparison.Ordinal) || arg.StartsWith("--exec", StringComparison.Ordinal)
                                    || arg.StartsWith("--receive-pack", StringComparison.Ordinal) || arg.StartsWith("--config", StringComparison.Ordinal) || arg == "-c"))
            throw new VcsGitRefusal(403, "VCS_GIT_SUBCOMMAND_REFUSED", "Git options that start another program are refused.");
        // git config is read-only here: one key, or --get/--get-regexp with one pattern.
        if (subcommand == "config" && !(args.Count == 2 && !args[1].StartsWith('-')
                                        || args.Count == 3 && args[1] is "--get" or "--get-regexp"))
            throw new VcsGitRefusal(403, "VCS_GIT_SUBCOMMAND_REFUSED", "git config is read-only here.");
    }

    internal static GitResult Run(string exe, string workingDirectory, TimeSpan timeout, IReadOnlyList<string> args)
    {
        Require(exe, args);
#pragma warning disable RS0030
        var start = new ProcessStartInfo(exe)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var option in FixedOptions)
        {
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add(option);
        }
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        foreach (var (name, value) in FixedEnvironment)
            start.Environment[name] = value;
        using var process = Process.Start(start) ?? throw new VcsGitRefusal(503, "VCS_GIT_START_FAILED", "The Git executable did not start.");
#pragma warning restore RS0030
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit((int)timeout.TotalMilliseconds))
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw new VcsGitRefusal(504, "VCS_GIT_TIMEOUT", $"git {args[0]} did not finish within {timeout.TotalSeconds:0} s.");
        }
        process.WaitForExit();
        return new GitResult(process.ExitCode, stdout.Result, stderr.Result);
    }
}
