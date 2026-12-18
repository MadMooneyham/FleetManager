using System.Management.Automation;
using System.Security;
using Microsoft.Management.Infrastructure;
using Microsoft.Management.Infrastructure.Options;

namespace FleetConsole.Services;

/// <summary>
/// Holds the optional alternate credential and hands out the two different shapes the rest
/// of the app needs: a CimCredential for the native path and a PSCredential for the hosted
/// PowerShell path. Null everywhere means "use the logged-on account", which on a domain
/// gets Kerberos and is the common case.
/// </summary>
public sealed class CredentialStore
{
    private SecureString? _password;

    public string? Domain { get; private set; }
    public string? UserName { get; private set; }

    public bool HasCredential => UserName is not null;

    public string DisplayName => HasCredential
        ? (string.IsNullOrEmpty(Domain) ? UserName! : $@"{Domain}\{UserName}")
        : $@"{Environment.UserDomainName}\{Environment.UserName}";

    public void Set(string userNameWithDomain, SecureString password)
    {
        var (d, u) = SplitUser(userNameWithDomain);
        Domain = d; UserName = u;
        _password?.Dispose();
        _password = password.Copy();
        _password.MakeReadOnly();
    }

    public void Clear()
    {
        _password?.Dispose();
        _password = null;
        Domain = UserName = null;
    }

    public PSCredential? ToPSCredential() =>
        HasCredential && _password is not null
            ? new PSCredential(string.IsNullOrEmpty(Domain) ? UserName! : $@"{Domain}\{UserName}", _password)
            : null;

    public CimCredential? ToCimCredential() =>
        HasCredential && _password is not null
            ? new CimCredential(PasswordAuthenticationMechanism.Default, Domain, UserName, _password)
            : null;

    public static (string domain, string user) SplitUser(string s)
    {
        s = (s ?? "").Trim();
        int slash = s.IndexOf('\\');
        if (slash > 0) return (s[..slash], s[(slash + 1)..]);
        int at = s.IndexOf('@');
        if (at > 0) return ("", s);        // UPN: leave whole, the stack understands it
        return ("", s);
    }
}

/// <summary>Everything one inventory pass collects. Null means "not determined".</summary>
public sealed class InventoryResult
{
    public string Computer { get; init; } = "";
    public bool Success { get; init; }
    public string? Error { get; init; }

    public string? Ip { get; init; }
    public string? Mac { get; init; }
    public string? Os { get; init; }
    public string? Build { get; init; }
    public string? Model { get; init; }
    public string? Serial { get; init; }
    public string? Cpu { get; init; }
    public string? ConsoleUser { get; init; }
    public DateTime? LastBoot { get; init; }
    public double? RamGb { get; init; }
    public double? DiskFreeGb { get; init; }
    public double? DiskSizeGb { get; init; }
    public bool? PendingReboot { get; init; }
    /// <summary>Which of the flags set it, comma-separated. Blank when no reboot is pending.</summary>
    public string? PendingRebootWhy { get; init; }
    public string? LastUpdate { get; init; }
    /// <summary>Fast Startup (HiberbootEnabled). When on, Shut down is a hibernate of the kernel
    /// and does not reset LastBootUpTime; only Restart does, so uptime keeps counting across
    /// what users think of as switching the machine off.</summary>
    public bool? FastStartup { get; init; }
}

/// <summary>
/// Inventory over CIM/WSMan rather than PowerShell remoting. One session per target carries
/// four WQL queries and a handful of registry reads, which is materially cheaper than
/// standing up a remote runspace — and it is why this app can afford to inventory on demand.
///
/// Note what is NOT here: Get-HotFix. Walking the COM update history costs 5-30 seconds per
/// machine. The build/UBR pair plus Windows Update's own LastSuccessTime answer the same
/// question from two registry values.
/// </summary>
public static class CimInventoryService
{
    private const uint HKLM = 0x80000002;
    private const string CimV2 = @"root\cimv2";
    private const string DefaultNs = @"root\default";

    public static async Task<InventoryResult> GetAsync(string computer, CredentialStore creds, CancellationToken ct)
        => await Task.Run(() => Get(computer, creds, Timing.Current.InventoryTimeoutSeconds, ct), ct).ConfigureAwait(false);

    private static InventoryResult Get(string computer, CredentialStore creds, int timeoutSeconds, CancellationToken ct)
    {
        CimSession? session = null;
        // CimInstance holds native memory; every one read is disposed with the session rather
        // than left for the finaliser, which a fleet-wide sweep every few minutes adds up to.
        var held = new List<IDisposable>();
        CimInstance? Keep(CimInstance? i) { if (i is not null) held.Add(i); return i; }
        try
        {
            var opts = new WSManSessionOptions { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
            var cred = creds.ToCimCredential();
            if (cred is not null) opts.AddDestinationCredentials(cred);
            session = CimSession.Create(computer, opts);

            var op = new CimOperationOptions { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };

            ct.ThrowIfCancellationRequested();
            var os = Keep(First(session, CimV2, "SELECT Caption, LastBootUpTime, TotalVisibleMemorySize, SystemDrive FROM Win32_OperatingSystem", op));
            var cs = Keep(First(session, CimV2, "SELECT Manufacturer, Model, UserName, TotalPhysicalMemory, NumberOfLogicalProcessors FROM Win32_ComputerSystem", op));
            var bios = Keep(First(session, CimV2, "SELECT SerialNumber FROM Win32_BIOS", op));
            var cpu = Keep(First(session, CimV2, "SELECT Name FROM Win32_Processor", op));

            // Read the real system drive rather than assuming C:. Rare, but a machine booted
            // from D: would otherwise report someone else's free space as its own.
            var sysDrive = Val<string>(os, "SystemDrive") ?? "C:";
            if (sysDrive.Length != 2 || sysDrive[1] != ':' || !char.IsLetter(sysDrive[0])) sysDrive = "C:";
            var disk = Keep(First(session, CimV2, $"SELECT FreeSpace, Size FROM Win32_LogicalDisk WHERE DeviceID='{sysDrive}'", op));

            // First IPv4 that is not link-local, plus the MAC of that same adapter.
            string? ip = null, mac = null;
            foreach (var nic in session.QueryInstances(CimV2, "WQL",
                     "SELECT IPAddress, MACAddress FROM Win32_NetworkAdapterConfiguration WHERE IPEnabled=TRUE", op))
            {
                Keep(nic);
                if (Val<string[]>(nic, "IPAddress") is not { } addrs) continue;
                var v4 = addrs.FirstOrDefault(a => a.Count(c => c == '.') == 3 && !a.StartsWith("169.254."));
                if (v4 is null) continue;
                ip = v4;
                mac = Val<string>(nic, "MACAddress");
                break;
            }

            // Registry reads. Pending reboot is the four flags that only Windows itself sets and
            // only a restart clears. Not PendingFileRenameOperations: ordinary installers set it
            // constantly and it would light up half the fleet (the asset window lists those
            // operations separately, as detail rather than as the flag).
            string? displayVersion = RegString(session, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "DisplayVersion", op);
            string? currentBuild   = RegString(session, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "CurrentBuildNumber", op);
            uint?   ubr            = RegDword (session, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "UBR", op);
            string? lastSuccess    = RegString(session, @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\Results\Install", "LastSuccessTime", op);
            uint?   hiberboot      = RegDword (session, @"SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled", op);

            var why = new List<string>();
            if (RegKeyExists(session, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending", op))
                why.Add("Windows servicing");
            if (RegKeyExists(session, @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired", op))
                why.Add("Windows Update");
            string? activeName  = RegString(session, @"SYSTEM\CurrentControlSet\Control\ComputerName\ActiveComputerName", "ComputerName", op);
            string? pendingName = RegString(session, @"SYSTEM\CurrentControlSet\Control\ComputerName\ComputerName", "ComputerName", op);
            if (activeName is not null && pendingName is not null && !activeName.Equals(pendingName, StringComparison.OrdinalIgnoreCase))
                why.Add($"rename to {pendingName}");
            if (RegKeyExists(session, @"SYSTEM\CurrentControlSet\Services\Netlogon\JoinDomain", op) ||
                RegKeyExists(session, @"SYSTEM\CurrentControlSet\Services\Netlogon\AvoidSpnSet", op))
                why.Add("domain join");

            var caption = Val<string>(os, "Caption")?.Replace("Microsoft ", "").Trim();
            if (!string.IsNullOrEmpty(displayVersion)) caption = $"{caption} {displayVersion}";

            var build = currentBuild ?? "";
            if (ubr is { } u && build.Length > 0) build = $"{build}.{u}";

            double? ramGb = Val<ulong?>(cs, "TotalPhysicalMemory") is { } tp
                ? Math.Round(tp / 1024d / 1024d / 1024d, 1)
                : Val<ulong?>(os, "TotalVisibleMemorySize") is { } vm ? Math.Round(vm / 1024d / 1024d, 1) : null;

            return new InventoryResult
            {
                Computer = computer,
                Success = true,
                Ip = ip,
                Mac = mac,
                Os = caption,
                Build = build,
                Model = Join(Val<string>(cs, "Manufacturer"), Val<string>(cs, "Model")),
                Serial = Val<string>(bios, "SerialNumber")?.Trim(),
                Cpu = Val<string>(cpu, "Name")?.Trim(),
                ConsoleUser = Val<string>(cs, "UserName"),   // console session only; use quser for RDP
                LastBoot = Val<DateTime?>(os, "LastBootUpTime"),
                RamGb = ramGb,
                DiskFreeGb = Val<ulong?>(disk, "FreeSpace") is { } f ? Math.Round(f / 1024d / 1024d / 1024d, 1) : null,
                DiskSizeGb = Val<ulong?>(disk, "Size") is { } sz ? Math.Round(sz / 1024d / 1024d / 1024d, 1) : null,
                PendingReboot = why.Count > 0,
                PendingRebootWhy = string.Join(", ", why),
                LastUpdate = FirstWord(lastSuccess),
                FastStartup = hiberboot is { } h ? h != 0 : null
            };
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new InventoryResult { Computer = computer, Success = false, Error = Clean(ex) };
        }
        finally
        {
            foreach (var d in held) { try { d.Dispose(); } catch { } }
            session?.Dispose();
        }
    }

    // ---- helpers -------------------------------------------------------------------------

    private static CimInstance? First(CimSession s, string ns, string wql, CimOperationOptions op)
    {
        foreach (var i in s.QueryInstances(ns, "WQL", wql, op)) return i;
        return null;
    }

    private static T? Val<T>(CimInstance? inst, string property)
    {
        if (inst is null) return default;
        try
        {
            var p = inst.CimInstanceProperties[property];
            if (p?.Value is null) return default;
            if (p.Value is T t) return t;
            var target = Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T);
            return (T)Convert.ChangeType(p.Value, target);
        }
        catch { return default; }
    }

    private static CimMethodResult? Reg(CimSession s, string method, CimOperationOptions op,
                                        string subKey, string? valueName)
    {
        var ps = new CimMethodParametersCollection
        {
            CimMethodParameter.Create("hDefKey", HKLM, CimType.UInt32, CimFlags.In),
            CimMethodParameter.Create("sSubKeyName", subKey, CimType.String, CimFlags.In)
        };
        if (valueName is not null)
            ps.Add(CimMethodParameter.Create("sValueName", valueName, CimType.String, CimFlags.In));

        try { return s.InvokeMethod(DefaultNs, "StdRegProv", method, ps, op); }
        catch { return null; }
        finally { ps.Dispose(); }
    }

    private static string? RegString(CimSession s, string subKey, string valueName, CimOperationOptions op)
    {
        using var r = Reg(s, "GetStringValue", op, subKey, valueName);
        if (r is null || Convert.ToUInt32(r.ReturnValue?.Value ?? 1u) != 0) return null;
        return r.OutParameters["sValue"]?.Value as string;
    }

    private static uint? RegDword(CimSession s, string subKey, string valueName, CimOperationOptions op)
    {
        using var r = Reg(s, "GetDWORDValue", op, subKey, valueName);
        if (r is null || Convert.ToUInt32(r.ReturnValue?.Value ?? 1u) != 0) return null;
        var v = r.OutParameters["uValue"]?.Value;
        return v is null ? null : Convert.ToUInt32(v);
    }

    /// <summary>EnumKey returns 0 only when the key is really there, which is the test we want.</summary>
    private static bool RegKeyExists(CimSession s, string subKey, CimOperationOptions op)
    {
        using var r = Reg(s, "EnumKey", op, subKey, null);
        return r is not null && Convert.ToUInt32(r.ReturnValue?.Value ?? 1u) == 0;
    }

    private static string Join(string? a, string? b) => string.Join(' ',
        new[] { a, b }.Where(x => !string.IsNullOrWhiteSpace(x))).Trim();

    private static string? FirstWord(string? s) =>
        string.IsNullOrWhiteSpace(s) ? null : s.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];

    /// <summary>
    /// WSMan exceptions arrive with a wall of boilerplate. Keep the sentence that says what
    /// went wrong; the operator does not need the transport's autobiography.
    /// </summary>
    public static string Clean(Exception ex)
    {
        var m = ex.Message?.Trim() ?? ex.GetType().Name;
        int cut = m.IndexOf(" For more information", StringComparison.OrdinalIgnoreCase);
        if (cut > 0) m = m[..cut];
        return m.Replace("\r", " ").Replace("\n", " ").Trim();
    }
}
