using System.Net.Http;
using System.Runtime.Versioning;
using FleetConsole.Models;
using FleetConsole.Services;
using FleetConsole.Views;

namespace FleetConsole.ViewModels;

/// <summary>
/// Dell warranty lookups. Outside the job engine for the same reason network discovery is: the
/// call goes from this workstation to Dell, nothing touches the targets, so there is no reason
/// to take a target gate or queue behind a deployment. Results are applied after the await,
/// which resumes on the UI thread, so model objects are only ever touched there.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed partial class MainViewModel
{
    public RelayCommand WarrantyExportCommand { get; private set; } = null!;
    public RelayCommand WarrantyImportCommand { get; private set; } = null!;
    public RelayCommand EnterWarrantyCommand { get; private set; } = null!;

    private DellWarrantyService? _dell;
    private (string Id, string Cipher) _dellKey;
    private bool _warrantyRunning;

    public int OutOfWarrantyCount => Targets.Count(t => t.WarrantyExpired);

    private void LoadSavedWarranty()
    {
        var saved = AssetStore.LoadWarranty();
        foreach (var t in Targets)
            if (saved.TryGetValue(t.Name, out var w)) t.Warranty = w;
    }

    public void SaveWarranty() =>
        AssetStore.SaveWarranty(Targets.Where(t => t.Warranty is not null).Select(t => (t.Name, t.Warranty!)));

    /// <summary>The service tag to ask Dell about, or null with the reason it was skipped.</summary>
    private static (string? Tag, string? Skip) TagFor(FleetTarget t)
    {
        if (t.Serial.Length > 0)
            return DellWarrantyService.IsDell(t.Model) && DellWarrantyService.IsServiceTag(t.Serial)
                ? (t.Serial.ToUpperInvariant(), null)
                : (null, "not a Dell");
        // No serial: never inventoried, or inventory.csv was lost. A tag Dell itself answered for
        // is the same machine's and can be re-asked. A hand-entered one cannot: it may be another
        // vendor's serial, and with no model on record there is no telling.
        return t.Warranty is { IsManual: false } w ? (w.ServiceTag, null) : (null, "no service tag yet");
    }

    /// <summary>
    /// The key for a hand-entered record: any vendor's serial, since nothing is sent anywhere.
    /// Falls back to the record's own tag when inventory has not supplied a serial.
    /// </summary>
    private static string? ManualTagFor(FleetTarget t)
    {
        if (t.IsLinux) return null;
        if (t.Serial.Length > 0)
            return Lifecycle.IsPhysicalSerial(t.Model, t.Serial) ? t.Serial.ToUpperInvariant() : null;
        return t.Warranty?.ServiceTag;
    }

    /// <summary>A cached client, rebuilt only when the key changes so the hour-long token is reused.</summary>
    private (DellWarrantyService? Svc, string? Problem) DellClient()
    {
        if (Settings.DellClientId.Length == 0 || Settings.DellClientSecretDpapi.Length == 0)
            return (null, "Dell warranty lookups need a TechDirect API key. Enter the client ID and secret under File > Settings.");

        var key = (Settings.DellClientId, Settings.DellClientSecretDpapi);
        if (_dell is not null && _dellKey == key) return (_dell, null);

        if (SecretProtector.Unprotect(Settings.DellClientSecretDpapi) is not { } secret)
            return (null, "The saved Dell API secret could not be decrypted. It is tied to the Windows account that saved it; " +
                          "re-enter it under File > Settings.");
        _dell = new DellWarrantyService(Settings.DellClientId, secret);
        _dellKey = key;
        return (_dell, null);
    }

    /// <summary>
    /// onlyDue: skip machines that already have a recent answer (WarrantyRecheckDays) for their
    /// current tag. That is what a full scan uses, so routine scans ask Dell only about new
    /// machines, changed serials and answers old enough that an extension may have been bought.
    /// interactive: say why nothing happened in a message box rather than only in the log.
    /// </summary>
    public async Task LookUpWarrantyAsync(IReadOnlyList<FleetTarget> targets, bool onlyDue, bool interactive)
    {
        var windows = targets.Where(t => !t.IsLinux).ToList();
        if (windows.Count == 0) return;

        var (svc, problem) = DellClient();
        if (svc is null)
        {
            // An unconfigured key is normal for anyone without Dell hardware; a full scan says nothing.
            if (interactive) Info(problem! + ManualHint);
            else if (Settings.DellClientId.Length > 0) Log.Write("Warranty: " + problem);
            return;
        }
        if (_warrantyRunning)
        {
            if (interactive) Info("A warranty lookup is already running.");
            return;
        }

        var byTag = new Dictionary<string, List<FleetTarget>>(StringComparer.OrdinalIgnoreCase);
        // Names, not just counts: "3 not a Dell" does not tell the operator which three to look at.
        var skipped = new Dictionary<string, List<string>>();
        var recheckBefore = DateTime.Now.AddDays(-Math.Max(1, Settings.WarrantyRecheckDays));
        foreach (var t in windows)
        {
            var (tag, skip) = TagFor(t);
            if (tag is null)
            {
                if (!skipped.TryGetValue(skip!, out var names)) skipped[skip!] = names = new();
                names.Add(t.Name);
                continue;
            }
            // Hand-entered records are always due: they stand in for Dell's answer until it is available.
            if (onlyDue && t.Warranty is { IsManual: false } w && w.ServiceTag.Equals(tag, StringComparison.OrdinalIgnoreCase)
                && w.LookedUp >= recheckBefore) continue;
            if (!byTag.TryGetValue(tag, out var list)) byTag[tag] = list = new();
            list.Add(t);
        }

        var skipText = string.Join(", ", skipped.Select(kv => $"{kv.Value.Count} {kv.Key}"));
        var skipDetail = string.Join("\n", skipped.Select(kv =>
            $"  {kv.Value.Count} {kv.Key}{SkipHint(kv.Key)}: {string.Join(", ", kv.Value.Take(12))}" + (kv.Value.Count > 12 ? " …" : "")));
        if (byTag.Count == 0)
        {
            if (interactive)
                Info($"None of the {windows.Count} machine(s) has a Dell service tag to look up.\n\n{skipDetail}");
            return;
        }

        _warrantyRunning = true;
        Log.Write($"Warranty: asking Dell about {byTag.Count} service tag(s)" + (skipText.Length > 0 ? $"; skipped {skipText}." : "."));
        foreach (var (reason, names) in skipped) Log.Write($"Warranty: skipped ({reason}): {string.Join(", ", names)}");

        // Visible while it waits: the lookup is outside the job engine, so without this nothing on
        // screen moved for however long Dell took, and a working lookup looked like a stalled one.
        foreach (var list in byTag.Values) foreach (var t in list) t.WarrantyPending = true;
        int batches = (byTag.Count + DellWarrantyService.BatchSize - 1) / DellWarrantyService.BatchSize;
        int answered = 0;
        var started = DateTime.Now;
        void ShowProgress() => SideStatus =
            $"Dell warranty: {answered} of {byTag.Count} tag(s) answered" +
            (batches > 1 ? $" (request {Math.Min(batches, answered / DellWarrantyService.BatchSize + 1)} of {batches})" : "") +
            $", {(int)(DateTime.Now - started).TotalSeconds}s…";
        var clock = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        clock.Tick += (_, _) => ShowProgress();
        ShowProgress();
        clock.Start();
        try
        {
            int active = 0, expired = 0, notFound = 0, keptManual = 0;
            var notFoundNames = new List<string>();
            // No ConfigureAwait(false): each batch is applied to the machines, so it must land on the UI thread.
            await foreach (var answers in svc.LookupBatchesAsync(byTag.Keys))
            foreach (var (tag, w) in answers)
            {
                if (!byTag.TryGetValue(tag, out var machines)) continue;
                answered++;
                foreach (var m in machines) m.WarrantyPending = false;
                if (!w.Found) notFoundNames.AddRange(machines.Select(m => $"{m.Name} ({tag})"));
                foreach (var t in machines)
                {
                    // Dell having no record is not evidence the hand-entered dates are wrong (a
                    // tag can be missing from the API while the support site shows it), so they
                    // stay. Real dates from Dell always replace them.
                    if (!w.Found && t.Warranty is { IsManual: true })
                    {
                        keptManual++;
                        RecordEvent(t, $"Warranty: Dell has no record of tag {tag}; kept the dates entered by hand.");
                        continue;
                    }
                    t.Warranty = w;
                    RecordEvent(t, $"Warranty: {t.WarrantyText}" +
                                   (w.End is { } e ? $", ends {e:yyyy-MM-dd}" : "") +
                                   (w.ShipDate is { } s ? $", shipped {s:yyyy-MM-dd}" : "") + $" (tag {tag})");
                }
                if (!w.Found) notFound++;
                else if (machines[0].WarrantyExpired) expired++;
                else active++;
            }
            SaveWarranty();
            RaiseCounts();
            Log.Write($"Warranty lookup finished: {active} covered, {expired} expired, {notFound} not found by Dell" +
                      (keptManual > 0 ? $" ({keptManual} of those kept their hand-entered dates)." : "."));
            if (notFoundNames.Count > 0) Log.Write("Warranty: Dell has no record of: " + string.Join(", ", notFoundNames));

            // An explicit lookup says what happened. It used to say nothing on success, so there was
            // no way to tell, short of reading the Activity tab, which machines were skipped or unknown to Dell.
            if (interactive)
            {
                var sb = new System.Text.StringBuilder(
                    $"Asked Dell about {byTag.Count} service tag(s) for {byTag.Values.Sum(l => l.Count)} machine(s): " +
                    $"{active} covered, {expired} expired, {notFound} not found.");
                if (notFoundNames.Count > 0)
                    sb.Append($"\n\nDell has no record of:\n  {string.Join(", ", notFoundNames.Take(12))}" + (notFoundNames.Count > 12 ? " …" : "") +
                              (keptManual > 0 ? $"\n  ({keptManual} kept the dates entered by hand.)" : ""));
                if (skipped.Count > 0) sb.Append($"\n\nNot sent to Dell:\n{skipDetail}");
                Info(sb.ToString());
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException or System.Text.Json.JsonException)
        {
            var msg = ex.Message;
            Log.Write("Warranty lookup failed: " + msg);
            if (answered > 0) SaveWarranty();   // keep whatever batches did come back
            if (interactive) Info("Warranty lookup failed: " + msg +
                                  (answered > 0 ? $"\n\n{answered} of {byTag.Count} tag(s) had already been answered and are kept." : "") + ManualHint);
        }
        finally
        {
            clock.Stop();
            foreach (var list in byTag.Values) foreach (var t in list) t.WarrantyPending = false;
            SideStatus = "";
            _warrantyRunning = false;
        }
    }

    private string _sideStatus = "";
    /// <summary>Progress of work that runs outside the job engine (the Dell lookup), for the status bar.</summary>
    public string SideStatus
    {
        get => _sideStatus;
        private set { if (Set(ref _sideStatus, value)) Raise(nameof(HasSideStatus)); }
    }
    public bool HasSideStatus => _sideStatus.Length > 0;

    private static string SkipHint(string reason) => reason switch
    {
        "not a Dell" => " (inventory found another manufacturer, a VM, or a serial that is not a service tag)",
        "no service tag yet" => " (never inventoried: run Scan with Inventory ticked first)",
        _ => ""
    };

    private const string ManualHint =
        "\n\nUntil the API works you can enter dates by hand: Machines > Warranty > Export worksheet (many machines), " +
        "or Enter warranty by hand on one machine.";

    // ---- hand entry: worksheet ----------------------------------------------------------------
    // Export a CSV of serials, fill the dates in from the vendor's support site, import it back.
    // Matching on import is by serial first, because that is what the dates belong to; by name
    // only as a fallback, because Excel turns some tag shapes into numbers (1234E56 -> 1.23E+59).

    private const string WorksheetHeader = "Name,Serial,Model,ShipDate,WarrantyEnd,Coverage,CurrentSource";

    private void ExportWarrantyWorksheetFlow()
    {
        var chosen = Chosen(allIfNone: true).Where(t => !t.IsLinux).ToList();
        var rows = chosen.Select(t => (T: t, Tag: ManualTagFor(t))).Where(x => x.Tag is not null)
                         .OrderBy(x => DellWarrantyService.IsDell(x.T.Model) ? 0 : 1).ThenBy(x => x.T.Name).ToList();
        if (rows.Count == 0)
        {
            Info("None of those machines have a usable serial yet. Run Inventory first; virtual machines have none.");
            return;
        }

        var sfd = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV file (*.csv)|*.csv",
            FileName = $"warranty-worksheet-{DateTime.Now:yyyyMMdd}.csv"
        };
        if (sfd.ShowDialog() != true) return;

        var sb = new System.Text.StringBuilder();
        sb.AppendLine(WorksheetHeader);
        foreach (var (t, tag) in rows)
        {
            var w = t.Warranty;
            sb.AppendLine(string.Join(',', new[]
            {
                t.Name, tag!, t.Model,
                w?.ShipDate?.ToString("yyyy-MM-dd") ?? "", w?.End?.ToString("yyyy-MM-dd") ?? "", w?.ServiceLevel ?? "",
                w is null ? "" : w.Found ? w.Source : "Dell: no record"
            }.Select(Csv)));
        }
        try { System.IO.File.WriteAllText(sfd.FileName, sb.ToString(), System.Text.Encoding.UTF8); }
        catch (System.IO.IOException ex) { Info($"Could not write that file: {ex.Message}"); return; }

        int skipped = chosen.Count - rows.Count;
        Log.Write($"Warranty worksheet: {rows.Count} machine(s) exported to {sfd.FileName}" +
                  (skipped > 0 ? $"; {skipped} skipped with no usable serial." : "."));
    }

    private void ImportWarrantyWorksheetFlow()
    {
        var ofd = new Microsoft.Win32.OpenFileDialog { Filter = "CSV file (*.csv)|*.csv|All files (*.*)|*.*" };
        if (ofd.ShowDialog() != true) return;

        List<Dictionary<string, string>> rows;
        try { rows = TargetStore.ReadCsv(ofd.FileName); }
        catch (System.IO.IOException ex) { Info($"Could not read that file (is it still open in Excel?): {ex.Message}"); return; }

        var cols = rows.FirstOrDefault()?.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase) ?? new HashSet<string>();
        string? tagCol = cols.Contains("Serial") ? "Serial" : cols.Contains("ServiceTag") ? "ServiceTag" : null;
        if (tagCol is null || !(cols.Contains("ShipDate") || cols.Contains("WarrantyEnd")))
        {
            Info($"That does not look like a warranty worksheet. It needs a Serial (or ServiceTag) column and " +
                 $"ShipDate and/or WarrantyEnd. Export one from Scan > Warranty worksheet to start from.\n\nExpected: {WorksheetHeader}");
            return;
        }

        var byTag = Targets.Select(t => (T: t, Tag: ManualTagFor(t))).Where(x => x.Tag is not null)
                           .GroupBy(x => x.Tag!, StringComparer.OrdinalIgnoreCase)
                           .ToDictionary(g => g.Key, g => g.Select(x => x.T).ToList(), StringComparer.OrdinalIgnoreCase);

        int imported = 0, unchanged = 0, blank = 0, byName = 0;
        var problems = new List<string>();
        var hasDell = new List<string>();
        var samples = new List<string>();
        var now = DateTime.Now;

        for (int i = 0; i < rows.Count; i++)
        {
            var r = rows[i];
            int line = i + 2;   // header is line 1
            var tag = r.GetValueOrDefault(tagCol, "").Trim().ToUpperInvariant();
            var name = r.GetValueOrDefault("Name", "").Trim();
            var shipText = r.GetValueOrDefault("ShipDate", "");
            var endText = r.GetValueOrDefault("WarrantyEnd", "");

            if (!Lifecycle.TryParseManualDate(shipText, out var ship)) { problems.Add($"line {line}: \"{shipText}\" is not a date"); continue; }
            if (!Lifecycle.TryParseManualDate(endText, out var end)) { problems.Add($"line {line}: \"{endText}\" is not a date"); continue; }
            if (ship is null && end is null) { blank++; continue; }
            if (Lifecycle.CheckManualDates(ship, end, now.Date) is { } bad) { problems.Add($"line {line} ({name} {tag}): {bad}"); continue; }

            List<FleetTarget>? machines = null;
            if (tag.Length > 0) byTag.TryGetValue(tag, out machines);
            if (machines is null && name.Length > 0 && Find(name) is { } named && ManualTagFor(named) is { } namedTag)
            {
                machines = new() { named };
                tag = namedTag;
                byName++;
            }
            if (machines is null) { problems.Add($"line {line}: no machine with serial \"{tag}\"" + (name.Length > 0 ? $" or name {name}" : "")); continue; }

            var coverage = r.GetValueOrDefault("Coverage", "").Trim();
            var w = new WarrantyInfo(tag, true, ship, end, coverage, "", now, WarrantySource.Manual);
            foreach (var t in machines)
            {
                if (t.Warranty is { IsManual: false, Found: true }) { hasDell.Add(t.Name); continue; }
                if (t.Warranty is { } old && old with { LookedUp = now } == w) { unchanged++; continue; }
                t.Warranty = w;
                RecordEvent(t, "Warranty entered by hand (worksheet): " + DescribeManual(w));
                imported++;
                if (samples.Count < 5) samples.Add($"{t.Name}: {DescribeManual(w)}");
            }
        }

        if (imported > 0) { SaveWarranty(); RaiseCounts(); }

        var msg = new System.Text.StringBuilder($"Imported warranty dates for {imported} machine(s).");
        if (samples.Count > 0) msg.Append("\n\nCheck these read the way you meant (day and month order especially):\n  " + string.Join("\n  ", samples));
        if (byName > 0) msg.Append($"\n\n{byName} row(s) matched by name because the serial did not match (Excel may have reformatted it).");
        if (unchanged > 0) msg.Append($"\n{unchanged} already had exactly those dates.");
        if (blank > 0) msg.Append($"\n{blank} row(s) had no dates and were skipped.");
        if (hasDell.Count > 0) msg.Append($"\n{hasDell.Count} already have Dell's answer, which takes precedence: {string.Join(", ", hasDell.Take(10))}" +
                                          (hasDell.Count > 10 ? " …" : ""));
        if (problems.Count > 0) msg.Append($"\n\n{problems.Count} row(s) not imported:\n  " + string.Join("\n  ", problems.Take(15)) +
                                           (problems.Count > 15 ? $"\n  … and {problems.Count - 15} more (all listed in the activity log)" : ""));
        foreach (var p in problems) Log.Write("Warranty worksheet: " + p);
        Log.Write($"Warranty worksheet imported from {ofd.FileName}: {imported} updated, {problems.Count} not imported.");
        Info(msg.ToString());
    }

    private static string DescribeManual(WarrantyInfo w) =>
        string.Join(", ", new[]
        {
            w.ShipDate is { } s ? $"shipped {s:yyyy-MM-dd}" : null,
            w.End is { } e ? $"ends {e:yyyy-MM-dd}" : null,
            w.ServiceLevel.Length > 0 ? w.ServiceLevel : null
        }.Where(x => x is not null)) + $" (serial {w.ServiceTag})";

    // ---- hand entry: one machine -------------------------------------------------------------

    public void EnterWarrantyByHand(FleetTarget t)
    {
        if (ManualTagFor(t) is not { } tag)
        {
            Info($"{t.Name} has no usable serial yet. Run Inventory first. Hand-entered dates are tied to the serial, " +
                 "so they are dropped automatically if the hardware behind the name is replaced. Virtual machines have none.");
            return;
        }
        if (t.Warranty is { IsManual: false, Found: true } &&
            !Confirm($"{t.Name} already has Dell's answer. Replace it with dates entered by hand?\n\n" +
                     "While a Dell API key is configured, the next full scan will put Dell's answer back."))
            return;

        var owner = System.Windows.Application.Current.Windows.OfType<System.Windows.Window>().FirstOrDefault(w => w.IsActive)
                    ?? System.Windows.Application.Current.MainWindow;
        var dlg = new WarrantyEntryDialog(t.Name, tag, t.Model, t.Warranty) { Owner = owner };
        if (dlg.ShowDialog() != true) return;

        if (dlg.RemoveRequested)
        {
            t.Warranty = null;
            RecordEvent(t, "Warranty record removed by hand.");
        }
        else
        {
            var w = new WarrantyInfo(tag, true, dlg.ShipDate, dlg.EndDate, dlg.Coverage, "", DateTime.Now, WarrantySource.Manual);
            t.Warranty = w;
            RecordEvent(t, "Warranty entered by hand: " + DescribeManual(w));
        }
        SaveWarranty();
        RaiseCounts();
    }

    /// <summary>Called from ApplyInventory. A different serial under the same name is new hardware.</summary>
    private void DropWarrantyIfSerialChanged(FleetTarget t)
    {
        if (t.Warranty is not { } w || t.Serial.Length == 0 ||
            w.ServiceTag.Equals(t.Serial, StringComparison.OrdinalIgnoreCase)) return;
        RecordEvent(t, $"Serial is now {t.Serial}, was {w.ServiceTag}: warranty record for the old tag dropped.");
        t.Warranty = null;
        SaveWarranty();
    }
}
