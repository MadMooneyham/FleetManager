using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace FleetConsole.Services;

/// <summary>One address that answered something. Name is the reverse-DNS name, blank if there is none.</summary>
public sealed record DiscoveredHost(string Ip, string Name, bool Pinged, int? Ms, int? Ttl, List<int> OpenPorts, string Mac);

/// <summary>What a subnet/range/address box parsed into. Addresses are IPv4 as numbers, sorted and
/// de-duplicated (overlapping entries are counted once).</summary>
public sealed record AddressParse(List<uint> Addresses, List<string> Errors);

public sealed record ProbeOptions(int PingMs = 900, int TcpMs = 700, int DnsMs = 2000);

/// <summary>
/// Manual network discovery: parse what the operator typed, probe each address (ping plus a TCP
/// connect to a short list of ports), and make an honest guess at what answered. Nothing is sent
/// beyond a ping, a few TCP connects, a reverse-DNS lookup and, for hosts on the local segment, an
/// ARP request. No credentials are used and nothing is installed or changed on anything it finds.
/// </summary>
public static class DiscoveryService
{
    public const int MaxAddresses = 65536;
    public const int MaxPorts = 40;
    public const string DefaultPortsText = "22,80,135,443,445,3389,5985";

    private static readonly Dictionary<int, string> PortNames = new()
    {
        [21] = "ftp", [22] = "ssh", [23] = "telnet", [25] = "smtp", [53] = "dns", [80] = "http", [135] = "rpc",
        [139] = "netbios", [443] = "https", [445] = "smb", [515] = "lpd", [631] = "ipp", [3306] = "mysql",
        [3389] = "rdp", [5985] = "winrm", [5986] = "winrm-ssl", [8080] = "http-alt", [9100] = "jetdirect"
    };

    public static string PortLabel(int p) => PortNames.TryGetValue(p, out var n) ? $"{p} {n}" : p.ToString();

    // ---- parsing ---------------------------------------------------------------------------------

    /// <summary>
    /// Accepts, separated by newlines, commas, semicolons or spaces: CIDR (192.168.1.0/24), a range
    /// (10.0.0.1-10.0.0.50), a last-octet range (10.0.0.5-60) and single addresses. IPv4 only.
    /// For a CIDR of /30 or larger the network and broadcast addresses are left out, since nothing
    /// answers on them as a host.
    /// </summary>
    public static AddressParse ParseTargets(string? text)
    {
        var set = new HashSet<uint>();
        var errors = new List<string>();

        foreach (var raw in (text ?? "").Split(new[] { '\r', '\n', ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var tok = raw.Trim();
            try
            {
                uint first, last;
                if (tok.Contains(':')) throw new FormatException("IPv6 is not supported; use IPv4 addresses");

                if (tok.Contains('/'))
                {
                    var parts = tok.Split('/');
                    if (parts.Length != 2 || !TryIp(parts[0], out var ip) || !int.TryParse(parts[1], out var bits) || bits is < 0 or > 32)
                        throw new FormatException("not a valid subnet (expected a.b.c.d/length)");
                    long size = 1L << (32 - bits);
                    if (size > MaxAddresses)
                        throw new FormatException($"covers {size:n0} addresses; the limit is {MaxAddresses:n0} per scan (a /16 or smaller)");
                    uint mask = bits == 0 ? 0 : uint.MaxValue << (32 - bits);
                    first = ip & mask;
                    last = first | ~mask;
                    if (bits <= 30) { first++; last--; }
                }
                else if (tok.Contains('-'))
                {
                    var parts = tok.Split('-');
                    if (parts.Length != 2 || !TryIp(parts[0], out var start)) throw new FormatException("not a valid range");
                    uint end;
                    if (TryIp(parts[1], out var e)) end = e;
                    else if (!parts[1].Contains('.') && int.TryParse(parts[1], out var octet) && octet is >= 0 and <= 255)
                        end = (start & 0xFFFFFF00u) | (uint)octet;
                    else throw new FormatException("the end of the range is not an address or a last-octet number");
                    if (end < start) throw new FormatException("the range ends before it starts");
                    if ((long)end - start + 1 > MaxAddresses) throw new FormatException($"range is larger than {MaxAddresses:n0} addresses");
                    first = start; last = end;
                }
                else
                {
                    if (!TryIp(tok, out var ip)) throw new FormatException("not an IPv4 address, range or subnet");
                    first = last = ip;
                }

                for (long a = first; a <= last; a++) set.Add((uint)a);
            }
            catch (FormatException ex) { errors.Add($"'{tok}': {ex.Message}."); }

            if (set.Count > MaxAddresses)
            {
                errors.Add($"Together these cover more than {MaxAddresses:n0} addresses; split the scan up.");
                break;
            }
        }

        var list = set.ToList();
        list.Sort();
        return new AddressParse(list, errors);
    }

    /// <summary>"22,80,135-139,443" to a sorted list. Returns null and an error for junk.</summary>
    public static List<int>? ParsePorts(string? text, out string? error)
    {
        error = null;
        var ports = new SortedSet<int>();
        foreach (var raw in (text ?? "").Split(new[] { ',', ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = raw.Split('-');
            if (parts.Length is < 1 or > 2 || !int.TryParse(parts[0], out var lo) || lo is < 1 or > 65535 ||
                (parts.Length == 2 && (!int.TryParse(parts[1], out var hi) || hi < lo || hi > 65535)))
            {
                error = $"'{raw}' is not a port or port range (1-65535).";
                return null;
            }
            int top = parts.Length == 2 ? int.Parse(parts[1]) : lo;
            for (int p = lo; p <= top; p++) ports.Add(p);
            if (ports.Count > MaxPorts) { error = $"At most {MaxPorts} ports per scan."; return null; }
        }
        return ports.ToList();   // none is fine: ping only
    }

    private static bool TryIp(string s, out uint value)
    {
        value = 0;
        // IPAddress.TryParse accepts "1" and "1.2" as addresses; an operator typing a short number
        // almost certainly did not mean 0.0.0.1.
        if (s.Count(c => c == '.') != 3 || !IPAddress.TryParse(s, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork)
            return false;
        value = ToUInt(ip);
        return true;
    }

    public static uint ToUInt(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    public static IPAddress FromUInt(uint v) =>
        new(new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v });

    // ---- this machine's own networks -----------------------------------------------------------

    private static IEnumerable<(uint Address, uint Mask)> LocalV4()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up ||
                nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask is null) continue;
                var a = ToUInt(ua.Address);
                if ((a >> 16) == 0xA9FE) continue;   // 169.254/16 link-local: no network behind it
                yield return (a, ToUInt(ua.IPv4Mask));
            }
        }
    }

    /// <summary>The subnets this machine is on, as CIDR text. A network larger than a /16 is cut down
    /// to the /24 around this machine's address, since scanning a /8 by accident is never wanted.</summary>
    public static List<string> LocalSubnets()
    {
        var result = new List<string>();
        foreach (var (addr, realMask) in LocalV4())
        {
            int bits = System.Numerics.BitOperations.PopCount(realMask);
            var mask = realMask;
            if (bits < 16) { bits = 24; mask = 0xFFFFFF00u; }
            var cidr = $"{FromUInt(addr & mask)}/{bits}";
            if (!result.Contains(cidr)) result.Add(cidr);
        }
        return result;
    }

    /// <summary>True when the address is on a network this machine is directly attached to. Only then
    /// is an ARP answer the host's own MAC; for anything else Windows may answer with the router's.</summary>
    public static bool IsOnLink(IPAddress ip)
    {
        var v = ToUInt(ip);
        return LocalNetworks().Any(l => (v & l.Mask) == (l.Address & l.Mask));
    }

    // Asked for every host a scan finds; enumerating every interface each time was most of the
    // cost of the ARP step. A minute is far shorter than an address change on this workstation.
    private static (uint Address, uint Mask)[] _local = Array.Empty<(uint, uint)>();
    private static DateTime _localRead;
    private static readonly object LocalGate = new();

    private static (uint Address, uint Mask)[] LocalNetworks()
    {
        lock (LocalGate)
        {
            if (DateTime.UtcNow - _localRead > TimeSpan.FromMinutes(1))
            {
                _local = LocalV4().ToArray();
                _localRead = DateTime.UtcNow;
            }
            return _local;
        }
    }

    // ---- probing -----------------------------------------------------------------------------------

    public static async Task<DiscoveredHost?> ProbeAsync(IPAddress ip, IReadOnlyList<int> ports, ProbeOptions o, CancellationToken ct)
    {
        // Ping and every port at once: a host that drops ICMP but answers on 445 is still a host,
        // and doing these one after another would multiply the wait on every empty address.
        var pingTask = PingAsync(ip, o.PingMs, ct);
        var tcp = ports.Select(p => ReachabilityService.PortAsync(ip, p, o.TcpMs, ct)).ToArray();
        var (pinged, ms, ttl) = await pingTask.ConfigureAwait(false);
        var open = await Task.WhenAll(tcp).ConfigureAwait(false);
        var openPorts = ports.Where((_, i) => open[i]).ToList();
        if (!pinged && openPorts.Count == 0) return null;

        var name = await ReverseAsync(ip, o.DnsMs, ct).ConfigureAwait(false);
        var mac = await Task.Run(() => ArpMac(ip), ct).ConfigureAwait(false);
        return new DiscoveredHost(ip.ToString(), name, pinged, ms, ttl, openPorts, mac);
    }

    private static async Task<(bool ok, int? ms, int? ttl)> PingAsync(IPAddress ip, int timeoutMs, CancellationToken ct)
    {
        using var p = new Ping();
        try
        {
            var reply = await p.SendPingAsync(ip, timeoutMs).WaitAsync(ct).ConfigureAwait(false);
            return reply.Status == IPStatus.Success ? (true, (int)reply.RoundtripTime, reply.Options?.Ttl) : (false, null, null);
        }
        catch (OperationCanceledException) { throw; }
        catch { return (false, null, null); }
    }

    private static async Task<string> ReverseAsync(IPAddress ip, int timeoutMs, CancellationToken ct)
    {
        try
        {
            var entry = await Dns.GetHostEntryAsync(ip).WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct).ConfigureAwait(false);
            var name = entry.HostName?.Trim().TrimEnd('.') ?? "";
            // No PTR record comes back as the address itself.
            return IPAddress.TryParse(name, out _) ? "" : name;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return ""; }
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int SendARP(uint destIp, uint srcIp, byte[] mac, ref int macLen);

    public static string ArpMac(IPAddress ip)
    {
        try
        {
            if (ip.AddressFamily != AddressFamily.InterNetwork || !IsOnLink(ip)) return "";
            var mac = new byte[6];
            int len = 6;
            if (SendARP(BitConverter.ToUInt32(ip.GetAddressBytes(), 0), 0, mac, ref len) != 0 || len != 6) return "";
            return mac.All(b => b == 0) ? "" : string.Join(":", mac.Select(b => b.ToString("X2")));
        }
        catch { return ""; }
    }

    // ---- classification ----------------------------------------------------------------------------

    /// <summary>
    /// A guess, and labelled as one. Open ports are the strong signal; the ping reply's TTL is a weak
    /// one (Windows starts at 128, Linux and macOS at 64, network gear at 255, minus one per router
    /// crossed). Returns the guess and the reason, for the tooltip.
    /// </summary>
    public static (string Guess, string Why) Classify(IReadOnlyCollection<int> open, int? ttl)
    {
        string ttlNote = ttl is { } t ? $" (reply TTL {t})" : "";
        if (open.Contains(5985)) return ("Windows", "WinRM (5985) is open" + ttlNote);
        if (open.Contains(135) || open.Contains(3389))
            return ("Windows", (open.Contains(135) ? "RPC (135)" : "Remote Desktop (3389)") + " is open" + ttlNote);
        bool smb = open.Contains(445), ssh = open.Contains(22);
        if (smb && !ssh && ttl is > 64 and <= 128) return ("Windows", "SMB (445) is open, no SSH, and the TTL looks like Windows" + ttlNote);
        if (ssh && !smb) return ("Linux/Unix", "SSH (22) is open and nothing Windows-specific is" + ttlNote + ". Could also be a Mac, a router or an appliance");
        if (ssh && smb && ttl is <= 64) return ("Linux/Unix", "SSH and SMB are open and the TTL looks like Linux/Unix (Samba?)" + ttlNote);
        if (ttl is > 128 && open.Count == 0) return ("Network device", "Answers ping with a TTL above 128, which is typical of routers and switches" + ttlNote);
        if (open.Contains(9100) || open.Contains(515) || open.Contains(631)) return ("Printer?", "A print port is open" + ttlNote);
        if (open.Contains(80) || open.Contains(443) || open.Contains(8080)) return ("Web device", "Only web ports are open" + ttlNote);
        return ("Unknown", open.Count == 0 ? "Answers ping only" + ttlNote : "No port that identifies it" + ttlNote);
    }
}
