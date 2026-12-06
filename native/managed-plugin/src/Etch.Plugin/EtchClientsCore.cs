using System.Linq;
using System.Net;
using System.Threading;

namespace Etch.Plugin;

/// <summary>One client the plugin has seen recently. A client is the remote address plus what the X-Etch-Client
/// header says (kind, label, MCP mode). All instances share one bearer token, so there is no per-client token id;
/// no token or token-derived value is ever stored here.</summary>
internal sealed record EtchClient(
    string Address,
    bool IsRemote,
    string Kind,
    string? Label,
    string? Mode,
    bool Refused,
    DateTimeOffset FirstSeenUtc,
    DateTimeOffset LastSeenUtc,
    int Requests,
    int Changes,
    string? LastRefusal,
    string? HostName)
{
    internal bool IsActive(DateTimeOffset now) => now - LastSeenUtc <= EtchClientsCore.ActiveFor;
}

/// <summary>
/// The panel's "Connected clients" table without Altium or Windows types (the test tool compiles this file as is).
/// HTTP is stateless, so "connected" means a request seen recently: active for <see cref="ActiveFor"/> after the last
/// request, then listed as idle until <see cref="ForgetAfter"/>, then dropped. Unauthenticated (401) requests are a
/// separate "refused" row per address, so someone knocking with a wrong token shows. In memory only; addresses also
/// go into the local access log (never anywhere else). Thread-safe; never throws from <see cref="Seen"/>.
/// </summary>
internal sealed class EtchClientsCore
{
    internal static readonly TimeSpan ActiveFor = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan ForgetAfter = TimeSpan.FromMinutes(35);   // 5 active + 30 idle
    internal const int MaxClients = 64;

    private readonly object _gate = new();
    private readonly Dictionary<(string Address, string Kind, string? Label, string? Mode, bool Refused), EtchClient> _clients = [];
    private long _version;

    internal long Version => Interlocked.Read(ref _version);

    /// <summary>This machine's own addresses (a request from the host's LAN address is local, not remote).</summary>
    internal IReadOnlySet<string> OwnAddresses { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Remote = neither loopback nor one of this machine's own addresses.</summary>
    internal bool IsRemoteHere(string? address) => IsRemote(address) && !OwnAddresses.Contains(Normalize(address));

    internal static string Normalize(string? address)
    {
        var text = (address ?? "").Trim().Trim('[', ']');
        return IPAddress.TryParse(text, out var ip) ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString() : text;
    }

    /// <summary>True for any address that is not this machine's loopback (IPv4 127/8, IPv6 ::1, IPv4-mapped loopback).
    /// An unparsable or missing address counts as remote: unknown origin is shown, not hidden.</summary>
    internal static bool IsRemote(string? address)
    {
        if (string.IsNullOrWhiteSpace(address) || !IPAddress.TryParse(address.Trim().Trim('[', ']'), out var ip))
            return true;
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        return !IPAddress.IsLoopback(ip);
    }

    /// <summary>One HTTP request. <paramref name="unauthenticated"/>: refused before or at authentication (401 wrong or
    /// missing token, 403 address not allowed or plain HTTP); such requests never take the client header's word.</summary>
    internal void Seen(DateTimeOffset now, string? address, string? clientHeader, bool unauthenticated, string? refusedCode)
    {
        try
        {
            var where = string.IsNullOrWhiteSpace(address) ? "unknown" : address.Trim();
            var (kind, label, mode) = unauthenticated ? ("other", null, null) : AccessLogCore.ParseClient(clientHeader);
            var key = (where, kind, label, mode, unauthenticated);
            lock (_gate)
            {
                Prune(now);
                if (_clients.TryGetValue(key, out var known))
                    _clients[key] = known with
                    {
                        LastSeenUtc = now,
                        Requests = known.Requests + 1,
                        LastRefusal = refusedCode ?? known.LastRefusal,
                    };
                else
                {
                    if (_clients.Count >= MaxClients)
                        _clients.Remove(_clients.MinBy(pair => pair.Value.LastSeenUtc).Key);
                    _clients[key] = new EtchClient(where, IsRemoteHere(where), kind, label, mode, unauthenticated, now, now, 1, 0, refusedCode, null);
                }
                _version++;
            }
        }
        catch (Exception) { }
    }

    /// <summary>A change made by an authenticated client (an access-log "change" row that succeeded).</summary>
    internal void Changed(string? address, string kind, string? label, string? mode)
    {
        try
        {
            var key = (string.IsNullOrWhiteSpace(address) ? "unknown" : address.Trim(), kind, label, mode, false);
            lock (_gate)
            {
                if (_clients.TryGetValue(key, out var known))
                {
                    _clients[key] = known with { Changes = known.Changes + 1 };
                    _version++;
                }
            }
        }
        catch (Exception) { }
    }

    /// <summary>The reverse-DNS name of an address, once looked up (never blocks a request).</summary>
    internal void SetHostName(string address, string hostName)
    {
        lock (_gate)
        {
            foreach (var key in _clients.Keys.Where(key => key.Address == address).ToArray())
                _clients[key] = _clients[key] with { HostName = hostName };
            _version++;
        }
    }

    /// <summary>The table for the panel: remote first, then active before idle, then newest first.</summary>
    internal EtchClient[] Snapshot(DateTimeOffset now)
    {
        lock (_gate)
        {
            Prune(now);
            return _clients.Values
                .OrderByDescending(client => client.IsRemote)
                .ThenByDescending(client => client.IsActive(now))
                .ThenByDescending(client => client.LastSeenUtc)
                .ToArray();
        }
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var key in _clients.Where(pair => now - pair.Value.LastSeenUtc > ForgetAfter).Select(pair => pair.Key).ToArray())
        {
            _clients.Remove(key);
            _version++;
        }
    }

    /// <summary>"2 clients (1 remote)" over the active, authenticated clients; refused knocks are counted apart.</summary>
    internal static string Summary(IReadOnlyCollection<EtchClient> clients, DateTimeOffset now)
    {
        var active = clients.Where(client => !client.Refused && client.IsActive(now)).ToArray();
        var remote = active.Count(client => client.IsRemote);
        var refused = clients.Count(client => client.Refused && client.IsActive(now));
        var text = active.Length == 1 ? "1 client" : $"{active.Length} clients";
        if (remote > 0) text += $" ({remote} remote)";
        if (refused > 0) text += $", {refused} refused";
        return text;
    }

    /// <summary>One panel row: "remote  192.0.2.20 (host) · mcp restricted · night-agent · 14:02:11 · 37 requests · 2 changes".</summary>
    internal static string Row(EtchClient client, DateTimeOffset now, TimeSpan utcOffset)
    {
        var where = client.HostName is null ? client.Address : $"{client.Address} ({client.HostName})";
        var at = client.LastSeenUtc.ToOffset(utcOffset).ToString("HH:mm:ss");
        var state = client.IsActive(now) ? "" : " · idle";
        if (client.Refused)
            return $"refused  {where} · {client.Requests}× {client.LastRefusal ?? "UNAUTHORIZED"} · last {at}{state}";
        var who = client.Kind + (client.Mode is null ? "" : " " + client.Mode) + (client.Label is null ? "" : " · " + client.Label);
        var writes = client.Changes == 0 ? "read only" : client.Changes == 1 ? "1 change" : $"{client.Changes} changes";
        var requests = client.Requests == 1 ? "1 request" : $"{client.Requests} requests";
        return $"{(client.IsRemote ? "remote" : "local")}  {where} · {who} · {at} · {requests} · {writes}{state}";
    }
}
