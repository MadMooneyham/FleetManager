# Fleet Console

A WPF desktop application for administering a hand-maintained list of Windows computers.
This is the C# port of the earlier `FleetConsole.ps1` script, restructured around
async/await, change notification and a persistent job history.

It runs on **your admin workstation**. Nothing is installed on the targets.

---

## Building

You need the **.NET 10 SDK** and nothing else. .NET 10 is the current LTS, supported to
November 2028. Do not target .NET 8 or 9 — both reached end of support in November 2026.

```
dotnet build -c Release
dotnet run
```

### Which editor

The SDK, MSBuild and the Roslyn compiler are MIT-licensed and free for anyone, including
enterprises. Only the *Visual Studio IDE* is license-restricted:

| Tool | Free for you? |
|---|---|
| .NET SDK (`dotnet build`) | Always. No restrictions. |
| VS Code + **base C# extension** | Always. MIT. |
| VS Code + **C# Dev Kit** | Only up to 5 commercial developers. |
| Visual Studio 2026 Community | **Not at all** if your org has 250+ PCs *or* >$1M revenue. |
| JetBrains Rider | Free for non-commercial only. |

If your organisation is over either Community threshold, use VS Code with the base C#
extension. You would hand-write this XAML anyway.

### Publishing

```
# Small, needs the .NET 10 Desktop Runtime on the workstation (one install, one machine)
dotnet publish -c Release -r win-x64 --self-contained false -o publish

# No runtime needed, ~180 MB
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish
```

The framework-dependent output is about 46 MB, most of which is the embedded PowerShell
SDK. `PublishSingleFile` still leaves a handful of native `.dll` files beside the exe
unless you add `-p:IncludeNativeLibrariesForSelfExtract=true`.

`EnableWindowsTargeting` is set in the csproj so the project also compiles on a non-Windows
build agent. It has no effect on a Windows build and none at run time.

### Getting a build from GitHub

Every push to `main` is built by GitHub Actions (`.github/workflows/build.yml`) into the
framework-dependent package above. Unzip it and run `FleetConsole.exe`; the PC needs the .NET 10
Desktop Runtime. Two places to get it:

- **The latest release**, one fixed link that needs no GitHub sign-in once the repository is public
  (while it is private you are asked to sign in):
  `https://github.com/MadMooneyham/FleetManager/releases/download/latest/FleetConsole-build.zip`.
  The release is replaced on every build, and its description says which commit it came from.
- **An artifact on the run**: the **Actions** tab, the **Build** run, **Artifacts** at the bottom
  (`FleetConsole-build-<date>-<commit>`, kept 30 days, one per commit). GitHub makes you sign in to
  download these even when the repository is public, which is why the release exists.

Changes that only touch `.md` files do not trigger a build. **Run workflow** on the Actions page
builds on demand.

---

## Architecture

The remoting layer is deliberately split, because the two halves have very different costs.

**Native CIM/WSMan** — `CimInventoryService`, `ReachabilityService`

Used for the hot path: liveness and inventory. One `CimSession` per target carries four WQL
queries and a handful of `StdRegProv` registry reads. Far cheaper than standing up a remote
runspace, which is what makes inventory affordable on demand.

Notably absent: `Get-HotFix`. Walking the COM update history costs 5–30 seconds per machine.
The build/UBR pair plus Windows Update's own `LastSuccessTime` answer the same question from
two registry values.

**Hosted PowerShell** — `PowerShellService`, `PushService`

Used where PowerShell genuinely earns its keep: operator scripts, BitLocker, the Windows
Update agent, `quser`, power actions. Everything here executes *on the target*, through the
target's own Windows PowerShell endpoint, so the BitLocker and WUA modules those scripts
need live on the remote machine. This app embedding PowerShell 7 is irrelevant to them.

### Why the UI behaves better than the script

Models implement `INotifyPropertyChanged`, so a changed value repaints one cell. The script
had to call `Items.Refresh()`, which rebuilt every row and discarded the operator's sort
order and selection on every poll.

Jobs run through `Parallel.ForEachAsync` with bounded concurrency. Results come back via a
`Progress<T>` constructed on the UI thread, which marshals every callback there — so worker
threads never touch a model object, and there is no locking and no polling timer anywhere.

---

## Menus

Grouped by what an item does, and the grid's right-click menu uses the same names in the same
order:

| Menu | What is in it |
|---|---|
| File | Run-as account, Settings, export the list to CSV, exit |
| Machines | Add, import, find on the network, open details, edit group/note, copy names, remove, warranty records |
| Scan | **Scan…** (Ctrl+F5), Quick check (F5), Inventory (Shift+F5) |
| Connect | Remote Desktop, PowerShell/SSH session, C$ share, Computer Management, Services, Event Viewer |
| Manage | Messages, restart/shut down/cancel, Wake on LAN, BitLocker, Run script |
| Deploy | Deploy package, push files and run, packages folder |

**Sorting the list:** click a column header for ascending, again for descending, and a third
time to go back to sorting by name. Machines stay inside their groups. Columns sort on the real
value rather than the text shown: uptime by hours, Age by how old the scan is, dates as dates,
builds and IP addresses as numbers, disk by free space. Machines with no value go to the bottom
either way, and names sort naturally (PC2 before PC10). The order keeps itself up to date as
values change, so a machine that restarts moves straight to its new place.

The bottom tabs are Applications, Jobs, Updates, Run script and Activity. **Escape** offers to
cancel all running jobs but asks first. On its own it used to cancel them, so closing the column
chooser could stop a deployment.

## Scanning

Every scan goes through **Scan…**: the toolbar button, the Scan menu, the right-click menu, or a
machine's details window. Tick the parts you want:

| Part | What it collects | In a full scan |
|---|---|---|
| Quick check | Ping and the WinRM (or SSH) port | yes |
| Inventory | OS, build, hardware, disk, memory, last boot, pending reboot, last update | yes |
| Installed software | Uninstall keys, saved as the machine's snapshot; or a name lookup, not saved | yes |
| Updates available | Windows Update agent search (minutes) | yes |
| BitLocker status | Every volume | yes |
| Recently installed updates | The COM history walk, 5–30 s per machine | no |
| Who is signed in | `quser`: console and Remote Desktop | no |
| Dell warranty | Dell's API (see below) | only machines that are due |

The dialog remembers what was ticked, and has **Quick check** and **Full scan** presets. Under
the parts it says whether the scan will change the Applications tab. **Only a full Installed
software scan does.** Inventory alone does not read software, and a software name filter makes it
a lookup. The filter box starts blank every time: it used to be remembered, which quietly turned
every later software scan into a lookup.

- **Each machine runs the ticked parts as the steps of one job**, in that order. A machine the
  quick check or inventory finds unreachable skips the rest, with the reason. The old full scan
  ran five separate jobs, so an offline machine waited out a timeout in each one, and every
  machine's next part waited for the slowest machine to finish the previous part.
- **The Updates tab is replaced per machine.** It used to be cleared at the start of every update
  scan, so scanning one machine threw away every other machine's results.
- **A software name filter is a lookup.** The matches appear in the job's output, and the
  machine's product list and saved snapshot are left alone. Before, a filtered scan replaced the
  in-memory list with the matches until the next restart.
- The automatic full scan runs as a background job: marked "(automatic)", never takes over the Jobs
  tab, and kept to the last 20, so it cannot push your own jobs off the list. **The heartbeat is not
  listed at all**: it runs every few seconds while anything is offline, and listing it buried
  everything else. It has no row in the Jobs tab, no line in the Activity log, no per-machine history
  entry and no status-bar flicker. What it finds is the Status column itself, and the changes that
  matter (a machine came back online, a machine stopped answering) are still written to that
  machine's history. A quick check you start yourself is still listed.

### Heartbeat, and scanning machines as they come online

The heartbeat (Auto heartbeat in the toolbar) is a ping and a port probe, nothing more. It runs on
**two schedules**: a machine believed to be down (Offline, or pinging with no WinRM) is probed every
**30 seconds** by default, because it is the one you are waiting to hear from; machines that are
Online keep the longer "due after" age from Settings (5 minutes). Both are under Settings: the
offline interval is on the Timing tab, group Heartbeat.

**When a machine comes online, it is scanned.** If a quick check (the heartbeat, or any manual one)
finds a machine answering that was seen down a moment ago, or has never been scanned, a **full scan**
runs on it automatically to collect its state. Details that matter:

- "Seen down" means Offline, or pinging without WinRM (a machine mid-boot answers ping first), so the
  scan starts when WinRM comes up. Unknown to Online on its own does **not** trigger a scan: every
  machine is Unknown each time the app starts, and scanning the whole fleet at every launch is not
  the point. A machine that has never had a full scan is the exception.
- Everything that appears in the same heartbeat pass is scanned together, as one background job.
- It waits **20 seconds** first (Timing > Heartbeat), because WinRM answers before WMI and the
  other services behind it are ready. A machine a job has taken in the meantime is left alone: a
  restart or deployment rescans it itself.
- A machine that flaps is not rescanned within **15 minutes** of its last full scan.
- Linux machines are not fully scanned (they have nothing past the quick check).
- Each change is written to the machine's history: "Came back online" and "Stopped answering".
- Turn it off with **Settings > General > "When a machine comes online ... run a full scan on it"**.

### Pending reboot and uptime

**Pending reboot** is set by any of four flags that only Windows sets and only a restart clears:
Windows servicing (CBS), Windows Update, a pending computer rename, and a pending domain join.
**Reboot why** (an optional column, and in the details window) says which. Pending file
operations do *not* set it, because ordinary installers queue those constantly. The details
window's **Pending Reboot** tab lists them separately, and its **Check now** re-reads the flag as
well. It used to read only the file list, so the flag never changed from there.

**Uptime and the Age column now move on their own**, refreshed once a minute. They used to change
only when a machine was rescanned. With **Fast Startup** on (Windows' default), *Shut down* is
partly a hibernate and does not reset the boot time; only *Restart* does. A machine switched off
every night can therefore show weeks of uptime. Inventory reads the setting, and the details
window says when it is on.

---

## Patch targeting

The **Applications** tab is the reason to scan software across the whole fleet once.

It rolls every saved snapshot up into product → versions → machines, and defaults to showing
only products installed at *more than one version*. A product sitting at the same version
everywhere needs no decision; hiding those turns a catalogue of two thousand entries into a
worklist of the few dozen that are actually inconsistent.

Pick a product, and **Select machines behind** selects — in the main list — exactly the
machines not on the newest version present in your fleet. From there the normal actions
apply: push an installer to that selection, or BitLocker-reboot it.

### Against the vendor's current version

For a fixed list of common products, the app also asks each **vendor's own release feed** for the
current version. The products are Chrome, Edge, Firefox and Firefox ESR, VLC, Notepad++, 7-Zip,
Zoom (64- and 32-bit) and Java 8. For those:

- The Applications tab's **Latest** column shows the vendor's version. Each version row says
  **current** or **behind latest**, and **Select machines behind** selects everything below the
  vendor's version. That includes a product sitting at one old version across the whole fleet,
  which the fleet-only comparison could never flag.
- On the main list, **Apps behind** and **Outdated apps** (Patching preset) show each machine's
  out-of-date products ("Google Chrome 157.0.8103.39 → 158.0.8127.18"). The **apps behind** counter
  filters to them.
- **Matching is by exact name pattern**, so "Java 8 Update 431" is Java 8, but a JDK 21 or Edge
  WebView2 is not mistaken for the product. Language and update variants are grouped: every
  Firefox language is one Firefox, every Java 8 update one Java 8. Zoom and Java record their
  versions differently from their feeds, and both are converted ("7.2.5 (51704)" to 7.2.5.51704;
  Java 8 by the update number in its name). Anything not on the list keeps the fleet-only
  comparison ("newest here").
- Versions are fetched at startup when the last check is older than 12 hours (Settings >
  Timing), or with **Check latest versions**. They are cached in `vendor-latest.json`. A feed that
  fails keeps its last good answer and is reported in the Activity tab. **Nothing is sent to the
  managed machines.** The workstation asks each public feed for its current version, and Settings >
  General turns this off.
- **Per-machine installs only**, as with all software inventory here. A per-user Chrome or Zoom is
  not listed, so it cannot be flagged.
- **Adobe Acrobat / Reader is not on the list yet.** Adobe has no public version feed of the kind
  the others use.

Without a vendor version, "newest" means the highest version *you have*, not the vendor's latest.

Version ordering compares the leading numeric segments, so 1.10 beats 1.9 (a plain string
sort would get that backwards). It treats a missing segment as zero, ranks a release above
its own pre-release tail, and sorts a blank version lowest, since an unknown build is never
the newest.

## Job tracking

Anything that changes a machine is a *tracked* job. The **Jobs** tab comes forward when one
starts and shows three levels: one row per target, that target's steps, and the full text of
the step you pick.

- **Every step is declared before anything runs**, so the whole plan is on screen up front:
  each step's state (Pending, Running, Done, FAILED, Skipped), when it started, how long it
  took, its exit code with a plain-English meaning (`3010` = success, restart required;
  `1603` = fatal error during installation; and so on), and everything it printed.
- **Copy takes files and whole folders.** A folder is copied with everything inside it, under its
  own name, keeping its structure (empty subfolders too). Junctions and symlinks inside it are
  skipped so a link back up the tree cannot recurse forever. The package editor has **Add
  folder...**, and so does Push.
- **Cleanup is a package step** (add it last). It removes, from the working folder, exactly what
  the Copy steps before it copied - files, and folders with their contents - and reports what it
  removed. It also runs after a failed install so the payload is not left behind, but not when
  the machine could not be reached. It never removes the working folder itself, and only accepts
  plain names, so it cannot be pointed outside the working folder. A file that cannot be
  removed (locked) shows as a failed cleanup step without failing the deployment.
- **Copy and run are separate steps.** A failed copy, a command that ran and returned a bad
  exit code, and a command that timed out are three different problems and are reported as
  such. Copies verify the size that landed before the step counts as done.
- **A command step only succeeds on an exit code it lists** (default `0` and `3010`). Package
  steps can list their own, for example `0, 1641, 3010` for an MSI.
- **Restarts are three steps**: the request (with `shutdown.exe`'s exit code and exactly what
  was issued), the machine going down, and the machine coming back. Restart and shutdown ask
  for a countdown, a message for logged-on users, force-close, or **skip the warning**
  (immediate, no countdown, no message). Deployments and the BitLocker reboot take the same
  options.
- **Restart or shut down, letting the people at the machine cancel** ("Let people at the machine cancel
  it" in the Restart / Shut down dialog). Each machine is asked first: everyone signed in, on the
  console or over Remote Desktop, gets a Yes / No prompt ("IT needs to restart this computer. It will
  restart in 5 minutes unless you cancel. YES = restart now, NO = cancel"). The countdown number is how
  long they have to answer, 30 seconds to an hour, and is remembered separately from the normal
  countdown. **Yes, or no answer, goes ahead** immediately. **No from anyone cancels it for that
  machine**: nothing is sent, the line ends as "Declined" naming who cancelled (not counted as a
  problem), and it goes in the machine's history. A machine nobody is signed in to goes ahead at once.
  If the prompt cannot be shown to someone, the machine is **not** restarted and the line says why:
  asking comes first. The machine stays reserved for other jobs while it waits for the answer.
  Details: the default button is No, so a stray Enter cancels rather than restarts; Windows only
  offers Yes and No here, so the text spells out what each does; and **Cancel** on the job stops the
  app waiting, but the prompt on the machine stays up until someone answers it or it times out, and
  nothing happens when they do. It runs on the target through the Windows call `msg.exe` uses, so
  nothing is installed or left behind. It does not combine with "skip the warning" or "at a set time".
- **Restart or shut down at a set time** ("At 22:00"): Windows holds it (`shutdown.exe /t`), so
  the app can be closed. The countdown is worked out on each target from a UTC instant, so a
  workstation clock a few minutes off does not move it. You enter *your* local time; a machine
  in another time zone restarts at that same instant, which is its local time shown in the step
  output. Nothing waits for these machines afterwards, because holding each one for hours would
  block every other job on it. **Cancel pending shutdown** undoes it, and a restart someone
  does themselves in the meantime clears it too. Optionally the message also goes out **now**
  as a popup, because Windows' own warning may only appear close to the time.
- **Rescan on return.** After a restart the machine is rescanned when it answers again, and
  the result says whether its boot time really moved. After a deployment, any machine that was
  touched gets an inventory rescan and a fresh software snapshot, even if the install failed.
  Machines skipped as already current are not rescanned.
- **Cancelling** closes every unfinished target and step out as Cancelled or Skipped rather
  than leaving "Running" on screen. It stops the *waiting*; it cannot recall a command already
  running on a target or a restart already issued.
- Every step start and end is also written to `fleet.log`. **Export this job** writes the same
  detail to a text file.

The working folder on targets is `C:\Temp\FleetConsole` (the *Push destination*). Older
settings pointing at `C:\Windows\Temp\FleetConsole` are moved to it automatically.

## Startup items

The machine window's **Startup** tab lists everything on that machine that starts by itself at
sign-in or boot, and lets you switch items off or on, or remove them. **Scan startup items** reads:

- the **Run** keys: all users (64- and 32-bit) and the Run key of **every local profile**, not just
  whoever is signed in (a profile that is not loaded has its registry file opened temporarily and
  always closed again);
- the **Startup folders**: all users, and each profile's, with shortcuts shown as the program and
  arguments they launch;
- **scheduled tasks** set to run at logon or at startup. Microsoft's own tasks are left out.

Each row shows its status, name, where it lives, the publisher (from the program's file), and the
command. Disabled rows are greyed. Tick items, then:

- **Disable ticked** is the reversible one. It uses the same switch as Task Manager's Startup tab
  (a value under `Explorer\StartupApproved`), so the Run entry or file is left exactly as it was and
  the item can be re-enabled here or in Task Manager. It takes effect at the next sign-in or boot;
  it does not stop anything already running.
- **Enable ticked** turns it back on.
- **Remove ticked...** deletes the Run entry or the file. It cannot be undone from here (the job
  output and `fleet.log` record what it was). It is not offered for scheduled tasks, which can only
  be disabled.

Enabling, disabling and removing run as one job with a step per item, so they are tracked like any
other change and queue behind anything else running on that machine. The machine checks every
request itself: only the four kinds of item above, only the real Run keys and Startup folders (no
RunOnce, no other keys, no paths), and nothing under `\Microsoft\`; anything else is refused and
nothing is changed. A change is read back before it is reported as done. If a profile cannot be read
(its registry is locked, or the account lacks the rights), the summary says so rather than leaving
its items out silently.

## Dell Command | Update

**Manage > Dell Command | Update…** (also on the right-click menu and in a machine's details window)
runs each selected machine's own Dell Command | Update CLI. You choose the update types (BIOS,
firmware, driver, application, others), the severities, and either **scan only** or **scan and
install**. It is one tracked job, with these steps per machine: find it, scan, install, and
optionally restart, wait and rescan.

- **Both install locations are handled**: `Program Files\Dell\CommandUpdate` (Universal) and
  `Program Files (x86)\Dell\CommandUpdate` (Classic). The app checks for the file itself. When both
  are present, the registry's `AppCode` decides, and the step output says which copy was used and
  why. Machines whose inventory shows another manufacturer are skipped without anything being sent,
  and Dells without it installed are reported as **Not installed**.
- **BitLocker:** installs always pass `-autoSuspendBitLocker=enable`. With it off, Dell skips BIOS
  updates on a BitLocker machine. With it on, Dell suspends protection for the BIOS install. Dell's
  guide says **the machine then restarts by itself to finish a BIOS update**, so a connection lost
  during the install is reported as that, not as a failure. If you chose to restart, the job goes
  straight to waiting for the machine to come back.
- **Restarts from this app**, if chosen, happen only for machines that ask for one. They use the
  same suspend-verify-restart as BitLocker: suspend and restart, so a machine whose suspend does not
  take is left running. Dell's own `-reboot` is always `disable`.
- **"Install even during calls"** is Dell's `-forceupdate=enable`. Without it Dell Command | Update
  pauses while a conference call is active.
- **Exit codes** are shown as the number and its meaning, such as 500 (no updates), 1 (restart
  needed), 5 (a restart was already pending: restart first) and 6 (already running). The meanings
  come from Dell's published table, reproduced in a third-party module, because Dell's own
  error-code page could not be reached when this was written. The raw number is always shown, so
  check it against Dell if a meaning looks wrong.
- Dell's log for each run is written on the machine under `C:\ProgramData\Dell\FleetConsole`, and
  its last lines appear in the step output. Timeouts are under Settings > Timing (scan 20 min,
  install 120 min). At the install limit the CLI is stopped, but work already handed to Dell's
  service may still finish.

## Messages to signed-in users

**Manage > Send message…** (also on the right-click menu and in the asset window) shows a popup to
everyone signed in to the selected machines, both console and Remote Desktop sessions. **Message
machines with a reboot due…** does the same for every machine whose last inventory has the
pending-reboot flag. It lists them first, and starts from your first template that mentions
restarting.

- **It runs the target's own `msg.exe`** over the usual WinRM connection. It does not send
  `msg /server:` from your workstation, which needs a registry change (`AllowRemoteRPC`) on every
  target and fails on a default Windows 10/11 install. Windows Home editions have no `msg.exe`,
  and the job line says so.
- **The popup's title names the account that sent it.** It stays up for the time set under
  Settings > Messages unless someone dismisses it. There is no "wait for OK": across many machines,
  each one would hold the job until somebody clicked.
- **Each machine reports who saw it**: "Shown to 2 session(s): jdoe (active), asmith
  (disconnected)", or **No users** when nobody is signed in. That is an answer, not a failure,
  and the row is not red. Every delivered message goes into that machine's history, and the full
  text goes to `fleet.log`.
- **Messages do not queue behind other jobs** on the same machine. A message is harmless
  alongside a deployment, and "restarting in ten minutes" sent while the deployment runs is the
  point.
- **Plain characters only.** The target's Windows PowerShell 5.1 passes text to `msg.exe` as
  ASCII. Curly quotes, dashes and accents are converted to their plain forms (`é` to `e`), and
  anything without one becomes `?`. The dialog shows the converted text before you send.
- Templates live under **Settings > Messages**, one per line, or tick "Save this text as a template"
  when sending.

## Network discovery

The **Discovery** menu opens its own window for finding machines that are not in the list yet. It is
manual: nothing scans a network unless you press Scan.

- **What to scan:** subnets (`192.168.1.0/24`), ranges (`10.0.0.1-10.0.0.50`, or last-octet
  `10.0.0.5-60`) and single addresses, one per line or comma separated. IPv4 only, up to 65,536
  addresses per scan (a /16). **My subnets** fills in the networks this computer is on. A scan over
  1,024 addresses asks for confirmation.
- **How:** each address gets a ping and a TCP connect to a short list of ports (default
  `22,80,135,443,445,3389,5985`, editable), then a reverse-DNS lookup and, for hosts on this
  computer's own network, an ARP request for the MAC. It is connect-only: no credentials, nothing
  sent beyond that, nothing installed or changed on anything it finds. Cancel stops it.
- **What you see:** every address that answered anything, with its IP, DNS name, open ports, ping
  time, TTL and MAC, and a **Looks like** column. That column is a guess from the open ports (and the
  ping TTL as a weak hint) and says why in its tooltip; SSH-only could equally be a Mac or a router.
- **Already in the list** is marked on every row (greyed, "In list: NAME"). A host counts as in the
  list if its IP matches a target's recorded IP or what the target's name resolves to, if its MAC
  matches, or if its DNS name (full, or the part before the first dot) matches the target's name.
  The marks follow the list as you add and remove targets. **Hide hosts already in the list** leaves
  just the new ones.
- **Adding:** select rows (or **Select all new**) and **Add selected as targets**. **Add as** is
  *Detected type* (Windows and Linux/Unix guesses are added; anything it cannot classify is skipped
  and counted) or a type you force. Names are the short DNS name, uppercase, or the IP if there is
  no DNS name (WinRM generally works better by name); **Use full DNS names** keeps the whole name. A
  name already in the list is refused and reported. New Windows targets get a full scan and Linux ones
  a quick check, as with any added target, if that setting is on.
- Results stay until you scan again or **Clear**, even if you close the window. **Export CSV**
  saves them. The subnets and ports are remembered between runs.

## Linux targets

Add a machine with **Type: Linux** (or a `Type` column in an imported CSV; the Type column in
the list shows it). What this tool can do for Linux is deliberately small:

- **Online / Offline** from a ping plus a connect to SSH (port 22). Either one answering counts as
  Online; the job line says which did.
- **Current IP**, from what the name resolves to (IPv4 preferred). It is only replaced by a machine
  that answered; an offline one keeps the last address it had.
- The **session** action opens `ssh <name>` in a console instead of a PowerShell session. Wake-on-LAN
  works if a MAC is stored. The OS column shows "Linux".

Everything else - inventory, software, updates, scripts, push, deploy, restart, BitLocker - needs
Windows and WinRM, so those jobs **skip** a Linux target ("Skipped", with the reason) without
sending anything to it. Nothing is installed on a Linux machine and no credentials are used.

## Dell warranty

**Scan…** with **Dell warranty** ticked asks Dell's TechDirect warranty API (v5 asset-entitlements)
about the service tags of the selected Dell machines, or every shown row if none are selected. It fills
**Shipped**, **HW age**, **Warranty**, **Warranty ends** and **Coverage**. The **Lifecycle**
column preset shows them together, and the **out of warranty** counter filters to the machines
whose coverage has ended. To plan replacements, sort by HW age.

- **You need a TechDirect API key** (client ID + secret) from tdm.dell.com. Approval is a manual
  step on Dell's side and can take days. Enter the key under **Settings**. The secret is stored
  DPAPI-encrypted for your Windows account, so a `settings.json` copied to another account or
  machine needs the secret entered again.
- **The service tag comes from inventory** (the BIOS serial), and only machines whose manufacturer
  is Dell or Alienware are sent. VMs and other vendors are skipped, never guessed.
- **Results are kept** in `warranty.csv` and survive restarts. A full scan asks Dell only about
  machines with no answer for their current tag, or an answer older than 90 days (set in
  Settings), so an extension bought later shows up on its own. Without a key it does nothing at
  all. If inventory reports a different serial under the same name, the old record is dropped and
  the change goes into that machine's history.
- The asset window's **Overview** has a Lifecycle section.
- **Dell can take a while to answer**, and the lookup is not a job, so it has no Jobs-tab entry.
  Instead the status bar shows "Dell warranty: N of M tag(s) answered, 12s…" with a moving bar,
  and each machine being looked up shows "Looking up…" in its Warranty column until its answer
  arrives. Results land one request (up to 100 tags) at a time. When an explicit lookup finishes,
  a summary lists what was covered, expired or unknown to Dell, and which machines were not sent
  and why.
- **"Warranty ends" is the latest end date across all entitlements**, so a purchased extension
  counts. "Ends soon" means within 90 days.
- **Ship date is the hardware's real age.** It is Dell's date, not when you bought the machine:
  stock that sat on a shelf will look older than it is. A reimage does not reset it.

### Entering warranty dates by hand

This is for when the API is not available yet, or is failing, and for other vendors. It works for
**any brand**, because nothing is sent anywhere.

- **Many machines:** **Machines > Warranty > Export worksheet** writes a CSV of the selected (or all
  shown) machines' serials, with any dates already known filled in. Look each one up on the
  vendor's support site, fill in `ShipDate`, `WarrantyEnd` and optionally `Coverage`, save, and
  use **Import**. Rows are matched by serial, and by name only if the serial does not match. Excel
  turns some Dell tag shapes into numbers (`1234E56` becomes `1.23E+59`). Blank rows are skipped.
  Dates in the wrong order, implausible years and anything unreadable are listed instead of
  imported. Dates may be ISO, this PC's own date format (what Excel saves) or spelled out
  ("March 15, 2027"). The import shows the first few dates it took so you can check day and month
  came out the right way round.
- **One machine:** **Enter warranty by hand…** on the right-click menu or in the asset window.

Hand-entered records show "Entered by hand" in **Warranty from**, **Age from** and the asset
window, and they count in the age and replacement score like any other. **Dell's answer takes
precedence**:

- An import never overwrites a Dell answer.
- A Dell lookup that returns real dates replaces a hand entry.
- A Dell "no record" does not replace a hand entry, because the API can miss a tag that the
  support site shows.
- With a key configured, a full scan always re-checks hand-entered Dell records, so they are
  replaced as soon as the API works.
- A hand-entered serial from another vendor is never sent to Dell.

## Hardware age and replacement score

**HW age** uses Dell's ship date when there is one. Otherwise it is an **estimate from the CPU
generation** (shown in italics, and "Age from" says which): the years since that generation first
shipped. Machines are often built a year or two after their CPU launched, so the estimate errs
towards older. CPUs it does not recognise get no estimate, not a guess. That includes Xeon,
Celeron/Pentium, first-gen Core, ARM, and anything newer than Core Ultra 200 or Ryzen 9000.

Not the BIOS release date, though it looks like the obvious choice. Windows reports the date of
the firmware *currently installed*, so any machine that gets BIOS updates looks nearly new, and
the old machines you are looking for would hide. Not the OS install date either, which resets
with every reimage.

**Replace** is a score: higher means replace sooner. **Why** lists exactly what it is made of:

| Points | When |
|---|---|
| 4 / 3 / 1 | 6+ / 5+ / 4+ years old (estimated ages count, marked `~`) |
| 4 | CPU below the Windows 11 minimum (Intel before 8th gen, Ryzen 1000) |
| 2 / 1 | Out of warranty / warranty ends within 90 days |
| 2 | Under 8 GB RAM |
| 1 | System disk under 200 GB |

Things a part cannot fix (age, CPU, warranty) count for more than things one can (memory, disk).
A machine with nothing known has no score rather than a reassuring zero. The weights live in one
place, `Lifecycle.Replacement`. Change them there and update this table.

## Timing

Every timeout, retry count and polling interval is under **Settings > Timing**. That covers the
online check, inventory and its retries after a restart, connecting to a machine, single
asset-window actions, uninstall, restart tracking, package detection, network discovery and the
Dell API. Each row shows its unit, default and allowed range, and **Reset all to defaults** puts
them back. Changes apply to the next operation; anything already running keeps the values it
started with. Values outside the range are refused when you press OK. In a hand-edited
`settings.json` they are pulled back into range on load, so a `0` cannot make every probe fail
instantly.

The countdown, the wait for a restarted machine and the push command timeout are on the General
tab. They are the same values the restart and push dialogs remember. A package's own step
timeouts stay in the package, because they belong to that installer.

The asset window's disk, profile and pending-file scans used to have **no time limit at all**: a
machine that stopped answering mid-scan left the button waiting forever. They now stop after the
single-action timeout (10 minutes by default) and say so.

## Saved inventory

The last inventory of each machine is kept in `inventory.csv`, so the grid is not blank after a
restart. Every value is "as of" its **Checked** time, which is kept too: the Age column and the
stale counter say how old it is. **Status is never restored.** It shows Unknown until a check
runs. The automatic full scan also keeps its schedule across a restart instead of rescanning
everything on its first tick.

Two things are deliberately not kept:

- **The IP**, because discovery decides whether a found host is "already added" partly by IP. An
  address that DHCP has since given to a different machine would make that machine look already
  added. The first quick check fills it back in.
- **The console user**, which changes by the hour.

The file is written whenever the target list is saved, after inventory and full scans, and on
exit. A crash loses only changes since the last save.
- This call goes from your workstation to Dell, not to the targets, so it sits outside the job
  engine, like discovery, and never waits for a busy machine. Progress and results go to the
  activity log and to each machine's history.

## Columns

The list is deliberately capable of showing far more than fits. **Columns** in the toolbar
picks what is visible, with five presets:

| Preset | For |
|---|---|
| Default | Everyday triage |
| Compact | Just the list and whether it is up |
| Patching | Build, reboot, BitLocker, update and app state |
| Hardware | Model, serial, CPU, memory — an asset report |
| Lifecycle | Ship date, hardware age, warranty, replacement score — replacement planning |

The choice is saved. Columns are generated from `ColumnCatalog` at run time rather than
declared in XAML, because a `DataGridColumn` is not in the visual tree and binding its
`Visibility` to a view model silently does nothing.

## Layout

```
Models/      FleetTarget (the observable row), JobRecord / JobLine / StepRecord (history
             and step tracking), PackageManifest, ExitCodes
Services/    Storage (CSV + settings), ReachabilityService (ping/TCP/WoL),
             CimInventoryService (native), PowerShellService (hosted PS),
             RemoteScripts (everything that runs on a target), PushService (copy and run,
             as separate steps), PackageRunner / PackageStore (multi-step packages),
             RebootTracker (restart request, wait down, wait up), StepReporter,
             LaunchService (RDP, PSSession, MMC), ScriptLibrary
ViewModels/  MainViewModel (job engine) + .Commands + .Actions + .Tracking (step plans:
             restart, BitLocker reboot, deployment), Commands.cs (ICommand)
Views/       MainWindow + four dialogs
```

## Data

```
%APPDATA%\FleetConsole\targets.csv        target list (Name, Group, Note, MAC)
%APPDATA%\FleetConsole\settings.json      preferences, including the column layout
%APPDATA%\FleetConsole\Scripts\*.ps1      saved script library
%APPDATA%\FleetConsole\Software\<NAME>.csv installed-software snapshot per machine
%APPDATA%\FleetConsole\History\<NAME>.log  event history per machine
%APPDATA%\FleetConsole\warranty.csv       warranty per machine, with its tag and source (Dell API / by hand)
%APPDATA%\FleetConsole\inventory.csv      last inventory per machine (not IP, console user or status)
%APPDATA%\FleetConsole\fleet.log          activity log, including every script and push
```

Set the `FLEETCONSOLE_DATA` environment variable to keep all of this somewhere else (a portable
copy, or a test run). Setting `APPDATA` is not enough: Windows, not the environment, decides where
the roaming profile is.

The per-machine files are plain text on purpose: a software snapshot or an asset history
should be greppable and hand-off-able without this application.

A `computers.csv` or `computers.txt` left by the PowerShell version is picked up
automatically on first run.

---

## Requirements on the targets

- **WinRM** for inventory, scripts, software, updates, BitLocker and power actions.
  `Enable-PSRemoting`, or the "Allow remote server management through WinRM" policy plus the
  firewall rule.
- **Local administrator rights** for the account you run as.
- **Linux targets** need only to answer ping or SSH on port 22.
- **SMB (445)** for the fast file-push path. It falls back to WinRM automatically.

Quick check, Remote Desktop, Wake-on-LAN and the MMC actions need none of this.

---

## Things worth knowing

- **Updates are reported, never installed.** The Windows Update agent API refuses to
  download or install from a remote session. That is a Windows limitation, not a gap here.
  Installing needs a scheduled task on the target, WSUS, or Intune.
- **BitLocker suspend verifies before it reboots.** If protection was on and did not
  actually go off, that machine is reported and left running. Rebooting a still-protected
  machine after a firmware change is how you strand it at a recovery prompt.
- **There is no supported way to read how many reboots of BitLocker suspension remain.**
  The status column shows `Suspended`, not a countdown.
- **Wake-on-LAN is a subnet broadcast.** It will not cross a router unless directed
  broadcasts are enabled there.
- **A PSCredential cannot be handed to a new process**, so opening a PowerShell session
  window with an alternate credential re-prompts, with the username filled in.
- **The machine window's Software tab shows each product's recorded uninstall string and quiet
  uninstall string** exactly as the registry has them. For many MSI products the recorded string is
  the *modify* command (`MsiExec.exe /I{GUID}`). Snapshots saved before these columns existed show
  them blank until the machine is rescanned.
- **Uninstalling several products from one machine: tick them, then uninstall.** In the machine
  window's Software tab every product has a **Remove** box. Tick as many as you like, then press
  **Uninstall checked (N)...** (the count is on the button, and the names are listed under the
  filter row). The ticks belong to the products, not to the grid selection, so they **survive
  changing the filter**: search for one product, tick it, search for the next, tick that. They
  are never saved. Ctrl- and Shift-selecting rows still works too: right-click gives **Check selected
  for uninstall** (ticks the highlighted rows) and **Uninstall selected...** (uninstalls just those,
  without ticking). **Clear checks** empties the list. Everything ticked goes through one review
  dialog and runs as **one job, one product after another** on that machine; a product that fails
  does not stop the ones after it. The machine's commands are read four at a time, so a long list
  does not leave you waiting on an empty screen. After the job the machine's software is rescanned,
  which also clears the ticks.
- **Uninstall shows you the exact command first, and you can edit it.** The machine is asked
  what it would run for each product. It reads the registry fresh and applies its fixes (`/I` to
  `/X`, adds `/qn /norestart`), and the review dialog shows the result with a note on what changed
  and why. Edit any line, or clear one to skip that product. **What you approve is what runs**,
  with no further rewriting, even if the registry changed in between. Edited commands are marked in
  the job's step title and output, and `fleet.log` records both the proposed and the approved
  command. The dialog warns, without blocking, about the two edits that reliably go wrong
  unattended: an `msiexec` with no silent switch (it waits for a click until the uninstall
  timeout) and `/I` (it opens the installer's maintenance screen instead of removing anything).
- **Software inventory reads the uninstall registry keys, not `Win32_Product`.** That class
  triggers an MSI consistency check on every product it touches. The trade-off is that
  per-user and Store apps are not listed.
- **Software snapshots now record each product's uninstall registry key.** Snapshots saved by
  an older version lack it, and Uninstall asks for one software scan of that machine first. Until
  this was fixed, every product loaded after a restart could not be uninstalled ("Registry key not
  found").
- **The console-user column is the console session only.** Use Scan with "Who is signed in" (`quser`)
  to see RDP sessions.
- **Jobs run concurrently, one job per machine at a time.** Start a fleet scan while a deployment
  is running and both proceed; where they want the same machine, the later one waits for it (its
  line says "waiting for <job> to finish on this machine") while its other machines carry on.
  A restart that waits for a machine to return holds that machine until it is back or has timed
  out (15 minutes by default). The quick check and messages ignore the queue: one is only a ping
  and a port probe, the other only a popup. Each job can be cancelled on its own (**Cancel this job** in the Jobs tab) or all at
  once (**Cancel all** in the status bar). The automatic full scan leaves machines that a job is
  working on for its next pass instead of waiting behind them.
- **GUI installers used to lose their exit code.** PowerShell does not wait for a
  GUI-subsystem program (`msiexec`, most `setup.exe`) when it is run inside a script block
  with its output captured, so the command "finished" instantly with no exit code while the
  installer was still going. Remote commands now run through a small shim that detects a GUI
  executable and runs it with `Start-Process -Wait -PassThru`, so the step waits and reports
  the real exit code.
- **Disk-space mapping is not part of this tool.** It was removed on purpose; use a dedicated
  tool for it.
