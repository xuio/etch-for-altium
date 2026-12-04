using System.IO;
using EDP;

namespace Etch.Plugin;

/// <summary>Ask the host to keep a daily work-root project's documents open after this job (see
/// WarmDocuments in DocumentLifecycle): the next ECO or output run then skips reloading them.</summary>
internal static class WarmProject
{
    internal static void Retain(IProject project)
    {
        if (!ServerConfig.IsDailyWorkPath(project.DM_ProjectFullPath()))
            return;
        var paths = Enumerable.Range(0, project.DM_LogicalDocumentCount())
            .Select(index => IProjectHelper.DM_LogicalDocuments(project, index)?.DM_FullPath())
            .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path!))
            .Select(path => path!)
            .ToArray();
        AutomationModule.RetainNativeDependencyPaths(paths);
    }
}
