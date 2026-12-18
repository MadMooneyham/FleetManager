# Fleet Console — working notes

WPF desktop tool for administering a hand-maintained list of Windows computers. Runs on the
admin workstation; nothing is installed on the targets. Ported from an earlier PowerShell
script (`FleetConsole.ps1`), which is why some design choices below are phrased as contrasts.

## Build

```
dotnet build -c Release      # .NET 10 SDK. Do not target .NET 8 or 9 — both EOL Nov 2026.
dotnet run
```

`EnableWindowsTargeting` is set so the project also compiles on a non-Windows agent. It has
no effect on a Windows build or at run time.

## Architecture: the split is deliberate

**Native CIM/WSMan** (`CimInventoryService`, `ReachabilityService`) for the hot path —
liveness and inventory. One `CimSession` per target carries four WQL queries plus a handful
of `StdRegProv` registry reads. Much cheaper than a remote runspace, which is what makes
inventory affordable on demand.

**Hosted PowerShell** (`PowerShellService`, `PushService`) for operator scripts, BitLocker,
Windows Update, `quser`, power actions. All of it executes *on the target* through the
target's own Windows PowerShell endpoint, so the BitLocker/WUA modules live there. This app
embedding PowerShell 7 is irrelevant to those scripts.

Do not "simplify" by routing inventory through PowerShell remoting. That was measured and
rejected: session setup dominates and it makes on-demand inventory too slow to use.

## Traps already hit — do not reintroduce

- **Single-quoted PowerShell strings do not process escapes.** `'{0}`t{1}'` yields a literal
  backtick-t, not a tab. All remote scripts use `-join [char]9` instead. This bug silently
  emptied the software and updates views.
- **`DataGridColumn` is not in the visual tree.** Binding its `Visibility` to a view model
  does nothing. Columns are generated from `ColumnCatalog` in `MainWindow.BuildColumns()`.
- **A WPF `DataGrid` does not select a row on right-click.** `Grid_RightButtonDown` fixes it;
  without it the context menu acts on the previous selection.
- **`x:Name` inside an inline `ContextMenu`** is not reliably reachable via the window's name
  scope. The context menu is built in code.
- **Never `ConfigureAwait(false)` on the `Parallel.ForEachAsync` await in `RunJobAsync`.** The
  continuation and `finally` block touch UI-bound collections and must resume on the UI
  thread. Only worker bodies run on the pool.
- **`Task.Wait()` throws** on refused connections and unresolvable names. Every probe in
  `ReachabilityService` needs its own try/catch or one dead host aborts the sweep.
- **WSMan's default `MaxEnvelopeSize` is 500 KB.** The WinRM copy fallback in `PushService`
  chunks at 192 KB and verifies the landed length; a whole file in one message is rejected.
- **`Win32_Product` triggers an MSI consistency check** on every product it touches. Software
  inventory reads the uninstall registry keys instead. Cost: no per-user or Store apps.
- **PowerShell does not wait for GUI-subsystem exes** (`msiexec`, `setup.exe`) run as `& $scriptblock *>&1`;
  the exit code is lost and the step "succeeds" instantly. `RemoteScripts.RunPrelude` installs a
  `PreCommandLookupAction` shim (PE-header GUI detection -> `Start-Process -Wait -PassThru`, sets
  `$global:LASTEXITCODE`). `cmd /c <gui>` does wait (the Uninstall script relies on it); `start /wait` does not.
- **The main list sorts through `TargetComparer`, never the DataGrid's own sort** (`Grid_Sorting` sets
  `e.Handled`). The DataGrid sorted on displayed text ("10d" before "2d", build .946 after .4061, IP .10
  before .9) and dropped the group ordering. A column whose text does not sort correctly needs a
  `ColumnDef.SortPath` naming a real value property, and that property must raise PropertyChanged, or live
  sorting will not move the row. Clock-based keys use `FleetTarget.SortClock`, not `DateTime.Now`, so a sort
  stays consistent between comparisons.
- **Never start work with `_ = SomethingAsync()`.** The discarded task takes its exception with it, so a
  scan that threw after its job finished never rebuilt the Applications tab, and nothing said why. Use
  `MainViewModel.Observe(task, "what")`, which reports the failure in the Activity log, fleet.log and a
  message box. (`AsyncCommand` and the timer handlers already surface theirs.)
- **WPF bindings to properties that no longer exist compile fine and silently do nothing.** After removing
  or renaming a command, check every `{Binding …Command}` in the XAML against the view model.
- **The App-level `DataGrid` style sets `IsReadOnly="True"`**, which overrides per-column settings. A grid with
  editable checkbox columns must set `IsReadOnly="False"` on the grid itself.
- **`StaticResourceExtension` is not valid as a code-built `Setter.Value`**, and an implicit style with
  `BasedOn="{StaticResource {x:Type T}}"` in the same dictionary recurses to a stack overflow at startup.
- **Workers must never touch model objects.** Step and rescan results go through `JobContext.Ui`
  (`Progress<Action>` built on the UI thread) or the step reporter; `TrackAsync` wraps a step so an
  exception is recorded as a failed step instead of escaping.
- **`Get-HotFix` walks the COM update history**, 5–30 s per machine. Inventory uses the
  build/UBR pair plus Windows Update's `LastSuccessTime` — two registry reads.

## Rules that are load-bearing, not stylistic

- **BitLocker suspend verifies before rebooting.** If protection was on and did not actually
  go off, that machine is reported and left running. Rebooting a still-protected machine
  after a firmware change strands it at a recovery prompt.
- **An MSI product's recorded `UninstallString` is often the MODIFY command** (`MsiExec.exe /I{GUID}`), not a
  remove. `RemoteScripts.Uninstall` rewrites `/I` / `/package` to `/x`, falls back to `msiexec /x <key name>` when
  there is no remove switch, forces `/qn /norestart`, and says in the step output what it changed. Do not run the
  recorded string as-is.
- **Cleanup deletes by bare name only** (`RemoteScripts.RemovePushed` refuses separators, `:`, `.`, `..`) and
  only what earlier Copy steps copied. Do not widen it to patterns or paths: it runs with the operator's
  admin rights on the target, and after failures, unattended.
- **A step only succeeds on an exit code it lists** (default 0 and 3010). Never treat "no exit code"
  as success silently: `PushService.Judge` says so in the step output.
- **Jobs run concurrently, but one job per machine at a time.** `RunJobAsync` takes a per-target gate
  (`_gates`); a job that wants a machine another job is working on shows that line as Queued, "waiting for X",
  while its other machines proceed. A worker holds at most one gate and never waits while holding one -
  keep it that way or jobs can deadlock. Every job has its own `CancellationTokenSource` (`_running`); do not
  reintroduce a single shared `_cts`. The quick check opts out of the gate (`queuePerTarget: false`) on purpose:
  it is a harmless probe and is what you want while a restart is waiting for a machine to return.
- **Every scan goes through `ScanAsync` (MainViewModel.Scan.cs).** Each machine runs the chosen `ScanParts`
  as the steps of ONE job, in `ScanPartsInfo.All` order; once the quick check or inventory finds it unreachable
  the rest are skipped. Do not go back to one job per part: every offline machine then waits out a timeout in
  every part. Software results are applied to the machine only for an unfiltered scan (a filtered one is a
  lookup), and the rollup is rebuilt once per scan, or via `RequestReindex` when results trickle in.
  Updates-tab rows are replaced per machine and per `Source`, never cleared wholesale.
- **Timer-driven jobs pass `background: true`** (heartbeat, automatic full scan): they must not set
  `SelectedJob` or pull the Jobs tab forward, and `PruneJobs` keeps only the last few, so they cannot push the
  operator's own jobs off the list.
- **Pending reboot has one definition**, in `CimInventoryService`: CBS RebootPending, WU RebootRequired, a
  pending rename (ActiveComputerName differs from ComputerName), a pending domain join (Netlogon JoinDomain /
  AvoidSpnSet). The asset window's pending-reboot check runs an inventory rather than repeating the test.
  PendingFileRenameOperations is detail, never the flag.
- **Values computed from the clock (`UptimeText`, `StalenessText`, `IsStale`) are re-raised once a minute**
  (`FleetTarget.RefreshClock`, from MainWindow's clock timer). Nothing else changes them.
- **Anything that subscribes to a `FleetTarget`'s events from a window must unsubscribe when the window
  closes** (`AssetViewModel.Detach`, `AssetWindow` Closed). The target outlives every window.
- **Messages opt out of the target gate too** (`SendMessageAsync`, `queuePerTarget: false`), for the same
  reason as the quick check: a popup is harmless alongside any job, and "restarting in 10 minutes" must reach
  people while a deployment is still running there. Messages go to the selection only, never `allIfNone`.
  "No users" (nobody signed in) is an answer, not a failure (`JobLine.IsProblem`). Text is reduced to ASCII
  with `MessageText.ToPlain` before sending, because 5.1 pipes to native programs as ASCII.
- **Uninstall is preview-then-run.** `RemoteScripts.Uninstall` with `$PreviewOnly` returns the command it
  would run (with the MSI fixes); the operator approves or edits it; the run call executes exactly `$Command`
  with no rewriting. Keep the rewrite logic in that one script - never duplicate it on the workstation.
- **The "ask first" restart (`AskFirstPowerAsync`, `RemoteScripts.AskUsers`) asks before it sends anything, and
  anything short of a clear answer sends nothing.** Yes or no answer goes ahead; a No from anyone is
  outcome "Declined" (a person's answer, so not an `IsProblem`); a prompt that could not be shown (or a
  session list that could not be read) is Failed and the restart is NOT sent. Do not turn "could not ask"
  into "go ahead". The helper is C# compiled by Add-Type on the target: Windows PowerShell 5.1 means C# 5, so
  no `$""`, `?.`, `nameof` or `out var` in it. The wait blocks inside WTSSendMessage, which a pipeline stop
  cannot interrupt, so `RebootTracker.AskAsync` stops WAITING on cancel (the prompt stays on the target until
  answered or timed out). The default button is No on purpose. Test the Yes/No aggregation by pre-defining a
  stand-in `FleetAsk` type in the runspace: the script only compiles its own when none exists.
- **The heartbeat has two schedules and a transition rule.** Machines seen Offline / NoWinRm are probed every
  `Timing.HeartbeatOfflineSeconds`; the rest wait for `HeartbeatAgeMinutes` (`HeartbeatDue`,
  `HeartbeatTickInterval` in MainViewModel.Commands.cs). A full scan is started by a quick check only when
  the machine was Offline/NoWinRm and is now Online (outside the flap cooldown), or was Unknown with no
  `LastFullScan`. Unknown to Online alone must NOT trigger one: every machine is Unknown at every launch.
  The trigger lives in the apply callback in `QuickCheckAsync`, never in `ApplyQuick`, because the scan's own
  quick-check step calls `ApplyQuick` and would start a scan from inside a scan. Come-online scans are
  batched per heartbeat pass, delayed by `ComeOnlineSettleSeconds`, skip machines a job holds, and are
  de-duplicated through `_onlineScanning`. Automatic quick checks do not log their "finished" line (they run
  every few seconds while anything is offline).
- **The uninstall list is a tick box on the product (`InstalledApp.UninstallQueued`), not the grid selection.**
  A selection is lost whenever the filter changes, and finding each product means changing the filter.
  The ticks are never saved with the snapshot and are replaced by a rescan. `AssetViewModel` listens to each
  product's PropertyChanged and must unhook in `Detach`. The checkbox is a template column (one click ticks;
  a checkbox column needs a click to select and another to edit).
- **The heartbeat is a hidden job (`hidden: true`, `JobRecord.IsHidden`).** It is not in `Jobs`, writes no
  per-machine history line, does not count towards `IsBusy` or the status bar, and logs no start/finish
  lines. Without that, a 30-second offline retry filled the Jobs list, every machine's history file and the
  Activity log. It still goes through `RunJobAsync` (so `CancelAll` reaches it) and the transitions that matter
  are recorded by `ApplyQuick`. Do not hide anything an operator started, or the automatic full scans: those
  are background but visible.
- **Startup items (`RemoteScripts.StartupList` / `StartupAct`) switch items with `StartupApproved`, never by
  editing the Run entry.** An odd first byte in the 12-byte value is disabled; that is what Task Manager writes,
  so a disable is reversible from either place. `StartupAct` trusts nothing it is sent: kind from a fixed list,
  registry location matched against exactly the Run keys, folder equal to the all-users or a profile's Startup
  folder (with that profile's SID), bare file names only, tasks never under `\Microsoft\` and never removed.
  Do not widen those checks. Another user's hive is loaded under a temporary name and must always be unloaded
  in a `finally` (`Dismount-Hive`); a hive left loaded locks that profile at its next sign-in. `Test-Path` on
  another profile's files can throw access-denied: pass `-ErrorAction SilentlyContinue`. `param()` must be the
  first statement of `StartupAct`, so its helpers are concatenated after it.
- **A scheduled restart (`ScheduledPowerAsync`) does not wait or hold a gate** for the hours until it
  happens. The time goes to the target as a UTC instant and the countdown is computed on the target's clock.
- **Reboot waits hold their machine's gate** for the whole wait, so a second job on that machine queues until
  it is back. Wait-for-down / wait-for-return are steps like any other so they are visible and cancellable; do
  not move them to a background task that outlives the job.
- **Network discovery is deliberately outside the job engine** (`DiscoveryViewModel`): it is not an action on
  targets, so it has its own progress and cancel and never takes a target gate. Its worker callbacks go through
  `Progress<T>` built on the UI thread like everything else. Whether a found host is "already added" is decided in
  one place (`FindExisting`): IP, then MAC, then DNS name - keep the DNS-resolved IPs of target names in that
  match, because a target added by name usually has no IP recorded. The Windows/Linux guess (`Classify`) is a
  guess; never act on it without the operator choosing (unclassifiable hosts are skipped, not defaulted).
- **Linux targets get the quick check only.** `RunJobAsync` skips a Linux target (outcome "Skipped", nothing
  sent) unless the job passes `linux: true`; only the quick check does. Do not let a Windows-only job reach
  one - it would fail confusingly against WinRM. Background sweeps (`FullScanTick`) skip machines a job is
  working on rather than queueing behind them.
- **`Environment.GetFolderPath(ApplicationData)` ignores the `APPDATA` environment variable.** Tests and
  portable runs set `FLEETCONSOLE_DATA` (see `Paths.AppDir`); setting `APPDATA` still writes to the real profile.
- **Destructive actions never fall back to "all targets".** `Chosen(allIfNone: true)` is for
  read-only sweeps only.
- **A filtered software scan is not saved as a snapshot.** Otherwise a three-row lookup would
  replace a machine's full inventory.
- **Dell warranty lookups only send tags from machines whose own firmware says Dell/Alienware**
  (`DellWarrantyService.IsDell`). Do not widen it to "anything that looks like a tag": a VM's or another
  vendor's serial can match an unrelated Dell machine. Like discovery, the lookup is outside the job engine
  (it talks to Dell, not the target) and must not take target gates. `ApplyInventory` drops a warranty
  record whose tag no longer matches the serial: a hardware refresh usually keeps the hostname.
- **Hand-entered warranty records (`WarrantySource.Manual`) are a fallback, never an authority.** A Dell
  answer with real dates replaces them, an import never overwrites a Dell answer, and Dell "no record" leaves
  them alone. They may be keyed on any vendor's serial, so `TagFor` (what is sent to Dell) must never fall
  back to a manual record's tag: only `ManualTagFor` may. Hand entry is one machine at a time, or by worksheet
  matched on serial, never applied to a whole selection.
- **Hardware age falls back to the CPU generation, never the BIOS release date.** `Win32_BIOS.ReleaseDate`
  is the installed firmware's date, so updated old machines read as new: the exact machines the age column
  exists to find. Unrecognised CPUs get null, not a guess. Replacement weights live only in
  `Lifecycle.Replacement`, and the README table mirrors them.
- **`InventoryStore` must not persist IP, console user or status.** Discovery's `FindExisting` matches on
  target IPs, so a stale persisted IP marks an unrelated DHCP host "already added". Status is live-only:
  Unknown until checked. Add new inventory fields to `InventoryStore.Fields` (one list for save and load).
- **The Dell API secret is DPAPI-encrypted** (`SecretProtector`, current user). Never write it to
  `settings.json` in plain text or log it. `ProtectedData` comes with the Windows Desktop framework, so do
  not add the NuGet package (NU1510).
- **No hard-coded timeouts, retries or polling intervals.** Each lives in `TimingSettings`, read through
  `Timing.Current` at the moment of use, and has exactly one `TimingSettings.Fields` entry. The settings
  dialog is generated from `Fields`, so a value without an entry has no UI. `HttpClient.Timeout` cannot change
  after the first request, so the Dell API timeout is per request (`DellWarrantyService.Limited`).
  `RunSingleAsync` must keep its own time limit: nothing else can cancel it.
- **Vendor versions come only from the products in `VendorCatalog.All`, matched by exact name pattern.** Do
  not loosen a pattern to catch more names: a JDK 21 matched as Java 8, or WebView2 as Edge, flags healthy
  machines as behind. A product whose installed version cannot be put in the feed's form is left out (null),
  never counted as current or behind. Each feed is the vendor's own public, keyless endpoint, checked live when
  added. Do not add sources that need an access key lifted from a vendor's web page. The lookup runs from the
  workstation only (`VendorVersionService`), outside the job engine.
- **Dell Command | Update installs always pass `-autoSuspendBitLocker=enable` and `-reboot=disable`**
  (`DellCommandUpdate.ApplyOptions`). Restarts go through `BitLockerSuspendReboot`, never Dell's `-reboot`. A
  connection lost during `/applyUpdates` is Dell finishing a BIOS update, not a failure: wait for the machine
  instead of issuing a second restart. Options reach the target only from the fixed lists, and the remote
  script re-checks their shape. The exe is found by checking both install locations for the file, with
  AppCode only as the tie-break. The exit-code meanings are from a third-party copy of Dell's table: keep
  the raw code visible.
- **Updates are reported, never installed.** (Windows Update, that is: Dell Command | Update is the vendor's
  own installer running on the machine.) The WUA API refuses remote sessions. Not a gap.

## Testing

There is no test project in the solution. Portable logic is verified by linking the
platform-independent sources into a plain `net10.0` console harness — see the conversation
history for the pattern. `VersionComparer` and `AppRollup.Build` in particular have edge
cases worth keeping covered (1.10 vs 1.9, blank versions, case-folded product names).
`DellWarrantyService.Parse` too: the latest end date wins across out-of-order entitlements, `invalid: true`
and null entitlements must be handled, and `warranty.csv` has to round-trip commas and quotes.
`Lifecycle.IdentifyCpu` needs real `Win32_Processor.Name` strings: four-digit Intel parts starting with 1
are 10th gen or later (i7-1065G7, i5-1245U), not 1st gen. Also cover "Ryzen 5 PRO 4650U" word order and
Ryzen AI naming. `InventoryStore` must round-trip and must not restore IP, user or status.
`AssetStore` software snapshots must round-trip `RegistryKeyPath`; older files without it load blank.
`ScanParts`: every flag has exactly one `ScanPartsInfo.All` entry. `VendorCatalog`: real DisplayNames
must match (and near-misses must not: WebView2, JDK, Zoom plugins), each feed's parser must read a
canned response in the live format, and a live `VendorVersionService.FetchAsync` should answer for every
product. That check caught a v-prefixed GitHub tag that the canned tests missed. `TargetComparer`: blanks last in both
directions, groups kept together, natural name order, and every `ColumnDef.SortKey` must be a real property.
`TimingSettings`: every int property must have exactly one `Fields` row, and every default must sit inside
its own range. `MessageText.ToPlain` and `UninstallReview.Warning` are pure and worth covering. The remote
scripts are C# string constants. Dump them to `.ps1` and run them through Windows PowerShell 5.1's
`Parser.ParseFile`; a syntax error there otherwise only shows up on a target. The scratch harness folder
gets cleared by temp cleanup, so expect to recreate it.

## Style

Comments explain *why*, especially where the code looks odd because a simpler version was
tried and failed. Do not add comments that restate the code. Keep the honest caveats in the
README — they are there because each one cost someone an afternoon.
