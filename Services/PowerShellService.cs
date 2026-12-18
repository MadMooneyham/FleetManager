using System.Management.Automation;
using System.Management.Automation.Runspaces;

namespace FleetConsole.Services;

/// <summary>Uniform shape every remote action returns.</summary>
/// <param name="ExitCode">The exit code of the command the script ran, when it ran one — the
/// raw number, never interpreted here. What counts as success is the caller's decision.</param>
public sealed record RemoteOutcome(string Computer, string Result, string Text, string? Summary = null, int? ExitCode = null)
{
    public bool IsOk => Result == "OK";

    public static RemoteOutcome NotReached(string computer, string why) =>
        new(computer, "Not reached", why);
}

/// <summary>
/// Hosted PowerShell remoting. Used only where PowerShell genuinely earns its keep: running
/// operator scripts, BitLocker, the Windows Update agent, quser and power actions. Inventory
/// and liveness go the native CIM route instead, because standing up a remote runspace costs
/// far more than a handful of WQL queries.
/// </summary>
public sealed class PowerShellService
{
    private readonly CredentialStore _creds;
    public PowerShellService(CredentialStore creds) => _creds = creds;

    /// <summary>Opens a runspace against one target. Caller disposes.</summary>
    public Runspace OpenRunspace(string computer)
    {
        var info = new WSManConnectionInfo(
            new Uri($"http://{computer}:{ReachabilityService.WinRmPort}/wsman"),
            "http://schemas.microsoft.com/powershell/Microsoft.PowerShell",
            _creds.ToPSCredential())
        {
            OpenTimeout = Timing.Current.ConnectTimeoutSeconds * 1000,
            // 0 means "no client-side operation limit"; long installs need that, and the
            // per-action timeout is enforced by our own CancellationToken instead.
            OperationTimeout = 0,
            AuthenticationMechanism = AuthenticationMechanism.Default
        };
        var rs = RunspaceFactory.CreateRunspace(info);
        rs.Open();
        return rs;
    }

    /// <summary>Runs one script in its own runspace and folds the answer into a RemoteOutcome.</summary>
    public async Task<RemoteOutcome> RunAsync(string computer, string script, object?[]? args, CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            Runspace? rs = null;
            try
            {
                ct.ThrowIfCancellationRequested();
                rs = OpenRunspace(computer);
                return RunInRunspace(rs, computer, script, args, ct);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return RemoteOutcome.NotReached(computer, CimInventoryService.Clean(ex));
            }
            finally { rs?.Dispose(); }
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Runs inside an existing runspace, so a push can reuse one connection.</summary>
    public static RemoteOutcome RunInRunspace(Runspace rs, string computer, string script,
                                              object?[]? args, CancellationToken ct)
    {
        using var ps = PowerShell.Create();
        ps.Runspace = rs;
        ps.AddScript(script);
        if (args is not null)
            foreach (var a in args) ps.AddArgument(a);

        // PowerShell.Stop() is the only way to interrupt a running pipeline; without this
        // registration a cancelled job would keep the remote command going to completion.
        using var reg = ct.Register(() => { try { ps.Stop(); } catch { } });

        try
        {
            var results = ps.Invoke();
            ct.ThrowIfCancellationRequested();

            if (ps.HadErrors && results.Count == 0)
            {
                var err = string.Join(Environment.NewLine,
                    ps.Streams.Error.Select(e => e.Exception?.Message ?? e.ToString()));
                return new RemoteOutcome(computer, "Errors",
                    string.IsNullOrWhiteSpace(err) ? "The command failed with no message." : err);
            }

            var last = results.LastOrDefault();
            if (last is null) return new RemoteOutcome(computer, "OK", "(no output)");

            return new RemoteOutcome(
                computer,
                Prop(last, "Result") ?? "OK",
                Prop(last, "Text") ?? last.ToString() ?? "",
                Prop(last, "Summary"),
                int.TryParse(Prop(last, "ExitCode"), out var code) ? code : null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return RemoteOutcome.NotReached(computer, CimInventoryService.Clean(ex));
        }
    }

    private static string? Prop(PSObject o, string name)
    {
        var p = o.Properties[name];
        return p?.Value?.ToString();
    }
}
