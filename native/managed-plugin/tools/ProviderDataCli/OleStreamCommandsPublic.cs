#if !ETCH_OLE_READER
/// <summary>
/// Public build: no compound-file (OLE) stream commands. Same members as the private overlay's OleStreamCommands.cs
/// (etch-re-overlay/provider-data-cli); the CLI falls through to its public commands.
/// </summary>
static class OleStreamCommands
{
    public static readonly string[] UsageLines = [];

    public static bool TryRun(string command, Dictionary<string, List<string>> options, out int exitCode)
    {
        exitCode = 0;
        return false;
    }
}
#endif
