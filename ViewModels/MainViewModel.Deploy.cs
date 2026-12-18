using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using System.Windows;
using FleetConsole.Models;
using FleetConsole.Services;
using FleetConsole.Views;

namespace FleetConsole.ViewModels;

/// <summary>Software deployment / remediation: package picking, applicability checks, and the
/// actual multi-step install. See PackageRunner for what a step sequence actually does.</summary>
[SupportedOSPlatform("windows")]
public sealed partial class MainViewModel
{
    private void DeployDialogFlow()
    {
        var packages = PackageStore.List();
        var dlg = new DeployDialog(packages) { Owner = Application.Current.MainWindow };
        if (dlg.ShowDialog() != true || dlg.SelectedPackage is not { IsValid: true } pkg) return;

        if (dlg.ChosenAction == DeployAction.CheckApplicability)
        {
            var targets = Require(allIfNone: true);
            if (targets.Count > 0) Observe(CheckApplicabilityAsync(targets, pkg), "Applicability check");
        }
        else
        {
            var targets = Require();
            if (targets.Count > 0) Observe(DeployFlowAsync(targets, pkg), "Deployment");
        }
    }

    private async Task DeployFlowAsync(List<FleetTarget> targets, Package pkg)
    {
        var manifest = pkg.Manifest!;
        var hasReboot = manifest.Steps.Any(s => s.Type.Equals(PackageStepType.RebootAndWait, StringComparison.OrdinalIgnoreCase));

        var plan = _packages.PlanTitles(pkg, Settings.PushDestination);
        var sb = new StringBuilder(
            $"Deploy '{manifest.Name}' {manifest.Version} to {targets.Count} target(s)?\n\nEach machine runs these steps:\n");
        for (int i = 0; i < plan.Count; i++) sb.AppendLine($"  {i + 1}. {plan[i]}");
        sb.AppendLine("  then: rescan inventory and installed software");
        if (manifest.Detect is { Command.Length: > 0 })
            sb.AppendLine("\nMachines already at or above the required version are skipped automatically.");
        if (hasReboot)
            sb.AppendLine("\nThis restarts machines mid-deployment and waits for each one to come back before continuing.");
        sb.AppendLine().AppendLine(NameList(targets));
        if (!Confirm(sb.ToString())) return;

        var who = $@"{Environment.UserDomainName}\{Environment.UserName}";
        Log.Write($"Deploy '{manifest.Name}' {manifest.Version} by {who} on {targets.Count} target(s): " +
                  string.Join(", ", targets.Select(t => t.Name)));

        await DeployJobAsync(targets, pkg);
    }

    private Task CheckApplicabilityAsync(List<FleetTarget> targets, Package pkg)
    {
        var manifest = pkg.Manifest!;
        var titles = new[] { "Read the installed version" };
        return RunJobAsync($"Check applicability: {manifest.Name}",
            $"minimum {(string.IsNullOrWhiteSpace(manifest.Detect?.MinVersion) ? "(no detection defined)" : manifest.Detect!.MinVersion)}",
            targets,
            async (t, ctx, ct) =>
            {
                ctx.Rep.Plan(titles);
                DetectResult? r = null;
                await ctx.Rep.TrackAsync(0, async () =>
                {
                    r = await _packages.DetectAsync(t.Name, pkg, ct).ConfigureAwait(false);
                    return r.Error is null ? new RemoteOutcome(t.Name, "OK", r.Text) : new RemoteOutcome(t.Name, r.ErrorKind, r.Text);
                }).ConfigureAwait(false);
                return r!;
            },
            (t, r) => new JobLine
            {
                Computer = t.Name,
                Outcome = r.Error is not null ? r.ErrorKind : r.Needed ? "Needed" : "Current",
                Detail = r.Error is not null ? r.Text
                       : string.IsNullOrEmpty(r.Installed) ? "Not detected on this machine." : $"Installed version: {r.Installed}"
            });
    }

    private void OpenPackagesFolderFlow()
    {
        try
        {
            PackageStore.EnsureCreated();
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{PackageStore.Root}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { Info(ex.Message); }
    }
}
