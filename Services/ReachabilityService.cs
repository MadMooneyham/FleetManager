using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using FleetConsole.Models;

namespace FleetConsole.Services;

/// <summary>
/// One liveness probe. WinRm is only probed for Windows targets and Ssh only for Linux ones, so
/// the other flag is simply false. Ip is what the name resolved to (IPv4 preferred), whether or
/// not the machine answered.
/// </summary>
public readonly record struct Reachability(string Computer, bool Ping, int? Ms, bool WinRm, bool Ssh = false, string? Ip = null)
{
    /// <summary>Windows needs WinRM to count as manageable. Linux has no management channel here,
    /// so any sign of life (ping or SSH) is Online.</summary>
    public TargetStatus ToStatus(TargetKind kind = TargetKind.Windows) =>
        kind == TargetKind.Linux ? (Ping || Ssh ? TargetStatus.Online : TargetStatus.Offline)
        : WinRm ? TargetStatus.Online
        : Ping  ? TargetStatus.NoWinRm
                : TargetStatus.Offline;

    public bool Answered(TargetKind kind) => kind == TargetKind.Linux ? Ping || Ssh : WinRm;
}

/// <summary>
/// Cheap liveness: ICMP plus a TCP connect to the management port (WinRM 5985 for Windows, SSH
/// 22 for Linux). No session, no WMI, no admin rights, and no dependency on the target trusting
/// us. This is what makes a whole-list refresh cost seconds instead of minutes.
/// </summary>
public static class ReachabilityService
{
    public const int WinRmPort = 5985;
    public const int SshPort = 22;

    public static async Task<Reachability> CheckAsync(string computer, CancellationToken ct,
                                                      TargetKind kind = TargetKind.Windows)
    {
        var timing = Timing.Current;
        // Resolved once, up front, so every probe talks to the same address and the answer can be
        // reported. An unresolvable name is offline immediately instead of timing out three times.
        var ip = await ResolveAsync(computer, timing.DnsTimeoutSeconds, ct).ConfigureAwait(false);
        if (ip is null) return new Reachability(computer, false, null, false, false, null);

        var pingTask = PingAsync(ip, timing.PingTimeoutMs, ct);
        var tcpTask  = PortAsync(ip, kind == TargetKind.Linux ? SshPort : WinRmPort, timing.PortTimeoutMs, ct);
        // Started together on purpose: a machine that blocks ICMP but answers on its port is
        // perfectly manageable, and sequencing these would double the wait for every host.
        var (ping, ms) = await pingTask.ConfigureAwait(false);
        var open = await tcpTask.ConfigureAwait(false);
        return new Reachability(computer, ping, ms,
                                WinRm: kind == TargetKind.Windows && open,
                                Ssh: kind == TargetKind.Linux && open,
                                Ip: ip.ToString());
    }

    private static async Task<IPAddress?> ResolveAsync(string host, int timeoutSeconds, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var literal)) return literal;
        try
        {
            var addrs = await Dns.GetHostAddressesAsync(host, ct).WaitAsync(TimeSpan.FromSeconds(timeoutSeconds), ct).ConfigureAwait(false);
            return addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addrs.FirstOrDefault();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        // No such host, no DNS, or our own timeout: all mean "cannot reach it", not "crash the sweep".
        catch { return null; }
    }

    private static async Task<(bool ok, int? ms)> PingAsync(IPAddress ip, int timeoutMs, CancellationToken ct)
    {
        using var p = new Ping();
        try
        {
            var reply = await p.SendPingAsync(ip, timeoutMs).WaitAsync(ct).ConfigureAwait(false);
            return reply.Status == IPStatus.Success ? (true, (int)reply.RoundtripTime) : (false, null);
        }
        catch (OperationCanceledException) { throw; }
        // Unreachable networks throw here rather than returning a failure status, so the catch
        // is load-bearing, not defensive noise.
        catch { return (false, null); }
    }

    internal static async Task<bool> PortAsync(IPAddress ip, int port, int timeoutMs, CancellationToken ct)
    {
        using var client = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(timeoutMs);
        try
        {
            await client.ConnectAsync(ip, port, timeout.Token).ConfigureAwait(false);
            return client.Connected;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        // A refused connection and our own timeout both land here.
        catch { return false; }
    }

    /// <summary>
    /// Wake-on-LAN magic packet: six 0xFF bytes then the MAC sixteen times, broadcast to
    /// UDP 9. This is a *subnet* broadcast — it will not cross a router unless directed
    /// broadcasts are enabled there, so a machine on another VLAN needs help from the
    /// network side no matter what this app does.
    /// </summary>
    public static void SendWakeOnLan(string mac)
    {
        var bytes = ParseMac(mac);
        var packet = new byte[102];
        for (int i = 0; i < 6; i++) packet[i] = 0xFF;
        for (int rep = 0; rep < 16; rep++) Array.Copy(bytes, 0, packet, 6 + rep * 6, 6);

        using var udp = new UdpClient { EnableBroadcast = true };
        udp.Send(packet, packet.Length, new System.Net.IPEndPoint(System.Net.IPAddress.Broadcast, 9));
    }

    public static byte[] ParseMac(string mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) throw new InvalidOperationException("No MAC address stored.");
        var parts = mac.Split(':', '-', '.').Where(p => p.Length > 0).ToArray();
        if (parts.Length == 1 && parts[0].Length == 12)             // bare AABBCCDDEEFF
            parts = Enumerable.Range(0, 6).Select(i => parts[0].Substring(i * 2, 2)).ToArray();
        if (parts.Length != 6) throw new InvalidOperationException($"Unusable MAC address: {mac}");
        try { return parts.Select(p => Convert.ToByte(p, 16)).ToArray(); }
        catch { throw new InvalidOperationException($"Unusable MAC address: {mac}"); }
    }
}
