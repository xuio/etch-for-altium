using System.Net;

namespace Etch.Plugin;

/// <summary>The plugin's live client table (<see cref="EtchClientsCore"/>) for the panel's "Connected clients" section,
/// plus a non-blocking reverse-DNS name per remote address (looked up once, in the background, 2 s at most).</summary>
internal static class EtchClients
{
    internal static readonly EtchClientsCore Table = new() { OwnAddresses = OwnAddresses() };

    // This machine's unicast addresses: a request to the LAN listener from Altium's own host is local.
    private static HashSet<string> OwnAddresses()
    {
        var own = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                    own.Add(EtchClientsCore.Normalize(unicast.Address.ToString()));
        }
        catch (Exception) { }
        return own;
    }
    private static readonly HashSet<string> Looked = [];

    /// <summary>One HTTP request (from the listener thread). Never throws, never blocks on DNS.</summary>
    internal static void Seen(string? address, string? clientHeader, bool unauthenticated, string? refusedCode)
    {
        Table.Seen(DateTimeOffset.UtcNow, address, clientHeader, unauthenticated, refusedCode);
        try
        {
            if (address is null || !Table.IsRemoteHere(address)) return;
            lock (Looked)
            {
                if (Looked.Count > EtchClientsCore.MaxClients || !Looked.Add(address)) return;
            }
            _ = LookUpAsync(address);
        }
        catch (Exception) { }
    }

    private static async Task LookUpAsync(string address)
    {
        try
        {
            var lookup = Dns.GetHostEntryAsync(address);
            if (await Task.WhenAny(lookup, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false) != lookup) return;
            var name = lookup.Result.HostName;
            if (!string.IsNullOrWhiteSpace(name) && name != address)
                Table.SetHostName(address, name.Length > 64 ? name[..64] : name);
        }
        catch (Exception) { }
    }
}
