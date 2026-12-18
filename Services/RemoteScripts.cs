namespace FleetConsole.Services;

/// <summary>
/// Scripts that run ON THE TARGET, through the target's own Windows PowerShell endpoint.
/// That matters: the modules these need (BitLocker, the Windows Update COM API, quser) live
/// on the remote machine, so this app hosting PowerShell 7 makes no difference to them.
///
/// Each returns a single object with Result / Text, and optionally Summary for a grid column,
/// so one result-handling path covers every action.
/// </summary>
public static class RemoteScripts
{
    /// <summary>
    /// Makes GUI-subsystem executables (msiexec, most setup.exe bootstrappers) actually block
    /// until they finish, and puts their real exit code in $LASTEXITCODE. Without this,
    /// PowerShell launches them and carries straight on: a command like
    /// "msiexec /i app.msi /qn" returns in a fraction of a second with no exit code while the
    /// install is still running, so an install step reports success before it has done anything
    /// and the Verify step that follows races the installer. Piping the operator's command
    /// does not fix it — only piping inside the command's own pipeline waits — and the command
    /// text cannot be rewritten safely, so this hooks command lookup instead: any command that
    /// resolves to an application whose PE header says "Windows GUI" is run through
    /// Start-Process -Wait -PassThru. Console tools are left completely alone, so their output
    /// still streams into the result. Applied only inside the runspaces that run operator
    /// commands.
    /// </summary>
    private const string RunPrelude = """
    $global:__gw_busy = $false
    $global:__gw_cache = @{}
    function global:__gw_IsGui([string]$path) {
        try {
            $fs = [IO.File]::OpenRead($path)
            try {
                $br = New-Object IO.BinaryReader($fs)
                if ($br.ReadUInt16() -ne 0x5A4D) { return $false }
                $fs.Position = 0x3C; $pe = $br.ReadInt32()
                $fs.Position = $pe; if ($br.ReadUInt32() -ne 0x4550) { return $false }
                $fs.Position = $pe + 24 + 68
                return ($br.ReadUInt16() -eq 2)
            } finally { $fs.Dispose() }
        } catch { return $false }
    }
    $ExecutionContext.InvokeCommand.PreCommandLookupAction = {
        param($name, $eventArgs)
        if ($global:__gw_busy) { return }
        # Verb-Noun is a cmdlet; skipping it keeps ordinary script loops fast.
        if ($name -match '^[A-Za-z]+-[A-Za-z]+$') { return }
        $global:__gw_busy = $true
        try {
            $key = "$name|$((Get-Location).Path)"
            if (-not $global:__gw_cache.ContainsKey($key)) {
                $app = Get-Command $name -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
                $global:__gw_cache[$key] = if ($app -and (__gw_IsGui $app.Source)) { $app.Source } else { $null }
            }
            $exe = $global:__gw_cache[$key]
            if (-not $exe) { return }
            $eventArgs.CommandScriptBlock = {
                $global:__gw_busy = $true
                try {
                    $line = ($args | ForEach-Object { if ("$_" -match '[\s"]') { '"' + ("$_" -replace '"','\"') + '"' } else { "$_" } }) -join ' '
                    if ($line) { $p = Start-Process -FilePath $exe -ArgumentList $line -Wait -PassThru }
                    else       { $p = Start-Process -FilePath $exe -Wait -PassThru }
                    $global:LASTEXITCODE = $p.ExitCode
                } finally { $global:__gw_busy = $false }
            }.GetNewClosure()
            $eventArgs.StopSearch = $true
        } finally { $global:__gw_busy = $false }
    }
    """;

    /// <summary>
    /// Runs operator-supplied code, folding every stream into text. Reports the exit code of
    /// the last native command and counts real PowerShell errors separately from the stderr
    /// lines native tools write on success. A non-zero exit code is an 'Errors' outcome.
    /// </summary>
    public const string RunUserScript = @"
param([string]$Code)
" + RunPrelude + @"
try {
    $global:LASTEXITCODE = $null
    $items = @(& ([scriptblock]::Create($Code)) *>&1)
    $code  = $global:LASTEXITCODE
    $real  = @($items | Where-Object { $_ -is [System.Management.Automation.ErrorRecord] -and $_.FullyQualifiedErrorId -notlike 'NativeCommandError*' }).Count
    $bad   = ($real -gt 0) -or (($null -ne $code) -and ($code -ne 0))
    [pscustomobject]@{
        Result     = $(if ($bad) { 'Errors' } else { 'OK' })
        Text       = ($items | Out-String -Width 250).TrimEnd()
        ExitCode   = $code
        ErrorCount = $real
    }
} catch {
    [pscustomobject]@{ Result = 'Failed'; Text = $_.Exception.Message }
}";

    /// <summary>
    /// Uninstall registry keys, deliberately not Win32_Product: that class triggers an MSI
    /// consistency check on every product it touches and has been known to start repairs.
    /// </summary>
    public const string Software = @"
param([string]$Filter)
$paths = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*',
         'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*'
$rows = Get-ItemProperty -Path $paths -ErrorAction SilentlyContinue |
    Where-Object { $_.DisplayName -and -not $_.SystemComponent -and
                   (-not $Filter -or $_.DisplayName -like ""*$Filter*"") } |
    Sort-Object DisplayName -Unique |
    ForEach-Object {
        # Uninstall strings are free text from installers; a stray tab or newline would shear the row.
        $us = ""$($_.UninstallString)"" -replace '[\t\r\n]+', ' '
        $qs = ""$($_.QuietUninstallString)"" -replace '[\t\r\n]+', ' '
        ($_.DisplayName, $_.DisplayVersion, $_.Publisher, $_.InstallDate, $_.PSPath, $us, $qs) -join [char]9
    }
[pscustomobject]@{ Result = 'OK'; Text = ($rows -join [Environment]::NewLine); Summary = ""$($rows.Count) installed"" }";

    /// <summary>
    /// Two calls per product. First with $PreviewOnly: re-reads the uninstall key fresh (not the
    /// command line captured at scan time), applies the MSI fixes below, and returns the command
    /// it WOULD run plus a note of what it changed - nothing is executed. The operator reviews and
    /// may edit that, and the second call runs exactly the approved $Command, with no rewriting:
    /// what was shown is what runs, even if the registry changed in between. The rewrite logic
    /// therefore lives only here, never duplicated on the workstation.
    ///
    /// An MsiExec uninstall defaults to an interactive UI, which has nothing to click on a remote
    /// session and just hangs - the preview forces it silent. An edited command is not
    /// second-guessed; the review dialog warns instead.
    /// </summary>
    public const string Uninstall = @"
param([string]$KeyPath, [bool]$Quiet, [bool]$PreviewOnly, [string]$Command, [int]$TimeoutMinutes, [string]$Note)
if ($TimeoutMinutes -lt 1) { $TimeoutMinutes = 10 }

if (-not $PreviewOnly) {
    if (-not $Command) { return [pscustomobject]@{ Result = 'Failed'; Text = 'No command was approved for this product; nothing was run.' } }
    $cmd = $Command
    $p = Start-Process -FilePath 'cmd.exe' -ArgumentList @('/c', $cmd) -PassThru -WindowStyle Hidden
    $ran = (@($Note | Where-Object { $_ }) + ""Command: $cmd"") -join ""`n""
    if (-not $p.WaitForExit($TimeoutMinutes * 60000)) {
        try { $p.Kill() } catch {}
        return [pscustomobject]@{ Result = 'Failed'; Text = ""$ran`nUninstall did not finish within $TimeoutMinutes minute(s) and was stopped - it may have been waiting on a prompt."" }
    }
    $code = $p.ExitCode
    if ($code -eq 0) { return [pscustomobject]@{ Result = 'OK'; Text = ""$ran`nUninstalled.""; ExitCode = $code } }
    elseif ($code -eq 3010 -or $code -eq 1641) { return [pscustomobject]@{ Result = 'OK'; Text = ""$ran`nUninstalled. Restart required.""; ExitCode = $code } }
    else { return [pscustomobject]@{ Result = 'Failed'; Text = ""$ran`nUninstaller exited with code $code.""; ExitCode = $code } }
}

try { $k = Get-ItemProperty -LiteralPath $KeyPath -ErrorAction Stop }
catch { return [pscustomobject]@{ Result = 'Failed'; Text = ""Registry key not found - this product may already be gone. $($_.Exception.Message)"" } }

$cmd = $k.UninstallString
if ($Quiet -and $k.QuietUninstallString) { $cmd = $k.QuietUninstallString }
if (-not $cmd) { return [pscustomobject]@{ Result = 'Failed'; Text = 'No UninstallString recorded for this product.' } }
$notes = @()
if ($cmd -match 'msiexec') {
    # Many Windows Installer products record the MODIFY command (MsiExec.exe /I{GUID}, or /package)
    # as their UninstallString - Add/Remove Programs swaps the switch itself. Run as recorded it
    # opens the installer instead of removing the product, so it is rewritten to /X here.
    $fixed = [regex]::Replace($cmd, '(?i)(?<=\s)/(?:i|package)(?=\s*[{""])', '/x')
    if ($fixed -ne $cmd) { $notes += ""Recorded command used the install switch (/I); changed it to /X to remove the product.""; $cmd = $fixed }
    # No remove switch at all: fall back to the product code, which is the key name for MSI products.
    if ($cmd -notmatch '(?i)\s/(?:x|uninstall)\b' -and $k.PSChildName -match '^\{[0-9A-Fa-f\-]{36}\}$') {
        $notes += ""Recorded command had no remove switch; using the product code $($k.PSChildName) with /X.""
        $cmd = ""msiexec.exe /x $($k.PSChildName)""
    }
    if ($cmd -notmatch '(?i)\s/(?:qn|quiet|q\b)') { $notes += 'Added /qn so it runs silently.'; $cmd = ""$cmd /qn"" }
    if ($cmd -notmatch '(?i)/norestart|/forcerestart|/promptrestart') { $notes += 'Added /norestart so the machine is not restarted under its user.'; $cmd = ""$cmd /norestart"" }
}
# Text is the command alone, Summary the notes, so the caller can put each in its own place.
[pscustomobject]@{ Result = 'OK'; Text = $cmd; Summary = ($notes -join ' ') }";

    /// <summary>
    /// Measures common, safe-to-clear locations plus a synthetic entry for the DISM component
    /// cleanup, which has no size to report in advance. Deliberately does not touch WinSxS
    /// directly - deleting files under it by hand can break servicing; DISM's own component
    /// cleanup is the sanctioned way to shrink it.
    /// </summary>
    public const string DiskUsageScan = @"
function FolderSize($path) {
    if (-not (Test-Path -LiteralPath $path)) { return $null }
    $sum = (Get-ChildItem -LiteralPath $path -Recurse -Force -ErrorAction SilentlyContinue |
            Measure-Object -Property Length -Sum).Sum
    if ($null -eq $sum) { $sum = 0 }
    return $sum
}
$rows = New-Object System.Collections.Generic.List[string]
function AddRow($label, $kind, $path, $size) {
    $rows.Add(($label, $kind, $path, $size) -join [char]9)
}

AddRow 'Windows Temp' 'WindowsTemp' ""$env:SystemRoot\Temp"" (FolderSize ""$env:SystemRoot\Temp"")

$userTemp = 0
Get-ChildItem 'C:\Users' -Directory -ErrorAction SilentlyContinue | ForEach-Object {
    $p = Join-Path $_.FullName 'AppData\Local\Temp'
    $s = FolderSize $p
    if ($s) { $userTemp += $s }
}
AddRow 'User temp files (all profiles)' 'UserTemp' 'per-user AppData\Local\Temp' $userTemp

AddRow 'Windows Update download cache' 'WuCache' ""$env:SystemRoot\SoftwareDistribution\Download"" (FolderSize ""$env:SystemRoot\SoftwareDistribution\Download"")
AddRow 'Recycle Bin' 'RecycleBin' ""$env:SystemDrive\`$Recycle.Bin"" (FolderSize ""$env:SystemDrive\`$Recycle.Bin"")
AddRow 'Windows.old (previous Windows install)' 'WindowsOld' ""$env:SystemDrive\Windows.old"" (FolderSize ""$env:SystemDrive\Windows.old"")
AddRow 'Delivery Optimization cache' 'DeliveryOptimization' ""$env:SystemRoot\SoftwareDistribution\DeliveryOptimization"" (FolderSize ""$env:SystemRoot\SoftwareDistribution\DeliveryOptimization"")
AddRow 'Component store cleanup (DISM, size unknown until run)' 'ComponentCleanup' '(WinSxS, via the servicing stack - never deleted by hand)' $null

$disk = Get-CimInstance Win32_LogicalDisk -Filter ""DeviceID='$env:SystemDrive'""
[pscustomobject]@{
    Result = 'OK'
    Text = ($rows -join [Environment]::NewLine)
    Summary = ""$([math]::Round($disk.FreeSpace/1GB,1)) GB free of $([math]::Round($disk.Size/1GB,1)) GB on $env:SystemDrive""
}";

    /// <summary>Cleans whichever Kinds the operator selected from the DiskUsageScan list.</summary>
    public const string DiskClean = @"
param([string[]]$Kinds)
$log = New-Object System.Collections.Generic.List[string]
foreach ($k in $Kinds) {
    try {
        switch ($k) {
            'WindowsTemp' {
                Get-ChildItem ""$env:SystemRoot\Temp"" -Force -ErrorAction SilentlyContinue |
                    Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
                $log.Add('Windows Temp cleared.')
            }
            'UserTemp' {
                Get-ChildItem 'C:\Users' -Directory -ErrorAction SilentlyContinue | ForEach-Object {
                    $p = Join-Path $_.FullName 'AppData\Local\Temp'
                    if (Test-Path -LiteralPath $p) {
                        Get-ChildItem -LiteralPath $p -Force -ErrorAction SilentlyContinue |
                            Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
                    }
                }
                $log.Add('User temp files cleared.')
            }
            'WuCache' {
                Stop-Service wuauserv -Force -ErrorAction SilentlyContinue
                Get-ChildItem ""$env:SystemRoot\SoftwareDistribution\Download"" -Force -ErrorAction SilentlyContinue |
                    Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
                Start-Service wuauserv -ErrorAction SilentlyContinue
                $log.Add('Windows Update download cache cleared.')
            }
            'RecycleBin' {
                Clear-RecycleBin -Force -ErrorAction SilentlyContinue
                $log.Add('Recycle Bin emptied.')
            }
            'WindowsOld' {
                $p = ""$env:SystemDrive\Windows.old""
                if (Test-Path -LiteralPath $p) {
                    & takeown.exe /F $p /R /D Y | Out-Null
                    & icacls.exe $p /grant *S-1-5-32-544:F /T /C | Out-Null
                    Remove-Item -LiteralPath $p -Recurse -Force -ErrorAction SilentlyContinue
                    if (Test-Path -LiteralPath $p) { $log.Add('Windows.old: some files could not be removed.') }
                    else { $log.Add('Windows.old removed.') }
                } else { $log.Add('Windows.old not present.') }
            }
            'DeliveryOptimization' {
                Get-ChildItem ""$env:SystemRoot\SoftwareDistribution\DeliveryOptimization"" -Force -ErrorAction SilentlyContinue |
                    Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
                $log.Add('Delivery Optimization cache cleared.')
            }
            'ComponentCleanup' {
                $o = (& Dism.exe /Online /Cleanup-Image /StartComponentCleanup 2>&1 | Out-String).Trim()
                $log.Add(""Component store cleanup: $o"")
            }
            default { $log.Add(""Unknown item: $k"") }
        }
    } catch { $log.Add(""$k failed: $($_.Exception.Message)"") }
}
[pscustomobject]@{ Result = 'OK'; Text = ($log -join [Environment]::NewLine) }";

    /// <summary>
    /// The exact list of file moves, renames and deletes Windows has queued because the file
    /// was in use and could not be changed immediately - it finishes the job during the next
    /// boot instead. This is what actually makes some reboots take much longer than others,
    /// and it is a real answer to "what will this reboot touch", not just a yes/no flag.
    /// PendingFileRenameOperations2 is a second, less common list some updates use instead.
    /// </summary>
    public const string PendingFileOps = @"
$rows = New-Object System.Collections.Generic.List[string]
$keyPath = 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager'
foreach ($valueName in 'PendingFileRenameOperations','PendingFileRenameOperations2') {
    $raw = $null
    try { $raw = (Get-ItemProperty -LiteralPath $keyPath -Name $valueName -ErrorAction Stop).$valueName } catch {}
    if (-not $raw -or $raw.Count -eq 0) { continue }
    for ($i = 0; $i -lt $raw.Count; $i += 2) {
        $src = $raw[$i]
        $dst = if ($i + 1 -lt $raw.Count) { $raw[$i + 1] } else { '' }
        $action = if ([string]::IsNullOrEmpty($dst)) { 'Delete' } else { 'Rename/Move' }
        $cleanSrc = $src -replace '^\\\?\?\\', ''
        $cleanDst = $dst -replace '^\\\?\?\\', ''
        $size = ''
        try {
            if (Test-Path -LiteralPath $cleanSrc) {
                $it = Get-Item -LiteralPath $cleanSrc -Force -ErrorAction Stop
                if (-not $it.PSIsContainer) { $size = $it.Length }
            }
        } catch {}
        $rows.Add(($action, $cleanSrc, $cleanDst, $size) -join [char]9)
    }
}
$totalBytes = ($rows | ForEach-Object {
    $f = $_.Split([char]9); if ($f[3]) { [long]$f[3] } else { 0 }
} | Measure-Object -Sum).Sum
[pscustomobject]@{
    Result = 'OK'
    Text = ($rows -join [Environment]::NewLine)
    Summary = if ($rows.Count -eq 0) { 'No pending file operations - a reboot should be quick.' }
              else { ""$($rows.Count) operation(s), $([math]::Round($totalBytes/1MB,1)) MB known size"" }
}";

    /// <summary>Excludes special/system profiles (no LocalPath, or SIDs like Local Service)
    /// so the list is exactly the accounts an operator could plausibly mean to remove.</summary>
    public const string ListUserProfiles = @"
$rows = Get-CimInstance Win32_UserProfile -ErrorAction SilentlyContinue |
    Where-Object { -not $_.Special -and $_.LocalPath } |
    ForEach-Object {
        $size = $null
        try {
            if (Test-Path -LiteralPath $_.LocalPath) {
                $size = (Get-ChildItem -LiteralPath $_.LocalPath -Recurse -Force -ErrorAction SilentlyContinue |
                         Measure-Object -Property Length -Sum).Sum
            }
        } catch {}
        if ($null -eq $size) { $size = 0 }
        $name = Split-Path $_.LocalPath -Leaf
        $last = if ($_.LastUseTime) { $_.LastUseTime.ToString('yyyy-MM-dd') } else { '' }
        ($name, $_.SID, $_.LocalPath, $size, $last, [bool]$_.Loaded) -join [char]9
    }
[pscustomobject]@{ Result = 'OK'; Text = ($rows -join [Environment]::NewLine); Summary = ""$($rows.Count) profile(s)"" }";

    /// <summary>
    /// Remove-CimInstance on a Win32_UserProfile is the OS-sanctioned way to delete a profile -
    /// the same thing System Properties' own 'Delete' button does, cleaning up the registry
    /// registration along with the files. Special and currently-loaded profiles are refused
    /// here too, not just by the caller, since the SID this runs against was resolved in an
    /// earlier, separate call and could be stale by the time this one lands.
    /// </summary>
    public const string RemoveUserProfile = @"
param([string]$Sid)
$p = Get-CimInstance Win32_UserProfile -Filter ""SID='$Sid'"" -ErrorAction SilentlyContinue
if (-not $p) { return [pscustomobject]@{ Result = 'Failed'; Text = 'Profile not found - it may already be gone.' } }
if ($p.Special) { return [pscustomobject]@{ Result = 'Failed'; Text = 'Refusing to remove a special/system profile.' } }
if ($p.Loaded) { return [pscustomobject]@{ Result = 'Failed'; Text = 'This profile is currently logged on. Sign the user out first.' } }
try {
    Remove-CimInstance -InputObject $p -ErrorAction Stop
    [pscustomobject]@{ Result = 'OK'; Text = ""Profile removed: $($p.LocalPath)"" }
} catch { [pscustomobject]@{ Result = 'Failed'; Text = $_.Exception.Message } }";

    /// <summary>
    /// Searches whatever source the machine is pointed at (WSUS or Microsoft Update).
    /// Search works remotely; download and install do not - the WUA API refuses a remote
    /// session outright - which is why this app reports updates but never applies them.
    /// </summary>
    public const string UpdateScan = @"
try {
    $s = New-Object -ComObject Microsoft.Update.Session
    $r = $s.CreateUpdateSearcher().Search(""IsInstalled=0 and IsHidden=0 and Type='Software'"")
} catch {
    return [pscustomobject]@{ Result = 'Failed'; Text = ""Windows Update search failed: $($_.Exception.Message)""; Summary = 'scan failed' }
}
if ($r.Updates.Count -eq 0) {
    return [pscustomobject]@{ Result = 'OK'; Text = 'Up to date.'; Summary = '0' }
}
$rows = foreach ($u in $r.Updates) {
    $kb = (@($u.KBArticleIDs) | ForEach-Object { ""KB$_"" }) -join ', '
    $d  = if ($u.LastDeploymentChangeTime) { $u.LastDeploymentChangeTime.ToString('yyyy-MM-dd') } else { '' }
    ($kb, $u.Title, [string]$u.MsrcSeverity, $d) -join [char]9
}
[pscustomobject]@{ Result = 'OK'; Text = ($rows -join [Environment]::NewLine); Summary = ""$($r.Updates.Count)"" }";

    /// <summary>This one really is the slow COM history walk, so it only runs on request.</summary>
    public const string InstalledUpdates = @"
$rows = Get-HotFix -ErrorAction SilentlyContinue | Sort-Object InstalledOn -Descending |
    Select-Object -First 25 | ForEach-Object {
        $d = if ($_.InstalledOn) { $_.InstalledOn.ToString('yyyy-MM-dd') } else { '' }
        ($_.HotFixID, $_.Description, '', $d) -join [char]9
    }
[pscustomobject]@{ Result = 'OK'; Text = ($rows -join [Environment]::NewLine); Summary = ""$($rows.Count) hotfixes"" }";

    /// <summary>Includes RDP sessions, which Win32_ComputerSystem.UserName never shows.</summary>
    public const string Quser = @"
$t = (& quser.exe 2>&1 | Out-String).Trim()
if (-not $t) { $t = 'No sessions.' }
[pscustomobject]@{ Result = 'OK'; Text = $t }";

    /// <summary>
    /// Dell Command | Update's CLI. There are two install locations: the "Universal" build in
    /// Program Files and the "Classic" one in Program Files (x86). Both are checked for the file
    /// itself, rather than trusting the registry's AppCode alone the way some wrappers do, so a
    /// half-removed install cannot point at an exe that is not there. When both exist, AppCode picks.
    ///
    /// $Action is Locate, scan or applyUpdates. $Options come from DellCommandUpdate.ScanOptions /
    /// ApplyOptions and are re-checked here against the one shape they can have. The exit code is
    /// returned raw; what it means is decided on the workstation (DellCommandUpdate.Read*). The log goes
    /// under ProgramData\Dell, a folder Dell's guide allows: it refuses log paths under Program Files
    /// and Windows.
    /// </summary>
    public const string DellCommandUpdate = @"
param([string]$Action, [string[]]$Options, [int]$TimeoutMinutes)
if ($TimeoutMinutes -lt 1) { $TimeoutMinutes = 30 }
$candidates = @(Join-Path $env:ProgramFiles 'Dell\CommandUpdate\dcu-cli.exe')
if (${env:ProgramFiles(x86)}) { $candidates += (Join-Path ${env:ProgramFiles(x86)} 'Dell\CommandUpdate\dcu-cli.exe') }
$found = @($candidates | Where-Object { Test-Path -LiteralPath $_ })
if ($found.Count -eq 0) {
    return [pscustomobject]@{ Result = 'Not installed'; Text = ""Dell Command | Update is not installed: no dcu-cli.exe in`n  "" + ($candidates -join ""`n  "") }
}
$exe = $found[0]; $how = 'the only copy found'
if ($found.Count -gt 1) {
    $app = (Get-ItemProperty -LiteralPath 'HKLM:\SOFTWARE\Dell\UpdateService\Clients\CommandUpdate\Preferences\Settings' -Name AppCode -ErrorAction SilentlyContinue).AppCode
    if ($app -eq 'Classic') { $exe = $found[1]; $how = 'both present; the registry says Classic' }
    elseif ($app -eq 'Universal') { $how = 'both present; the registry says Universal' }
    else { $how = 'both present and the registry does not say which; using the 64-bit location' }
}
$ver = (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion
$where = ""Dell Command | Update $ver at $exe ($how)""
if ($Action -eq 'Locate') { return [pscustomobject]@{ Result = 'OK'; Text = $where; Summary = $ver } }
if ($Action -notin 'scan', 'applyUpdates') { return [pscustomobject]@{ Result = 'Failed'; Text = ""Unknown action '$Action'."" } }
foreach ($o in $Options) {
    if ($o -notmatch '^-(silent|[A-Za-z]+=[A-Za-z,]+)$') { return [pscustomobject]@{ Result = 'Failed'; Text = ""Refused option '$o'; nothing was run."" } }
}
$dir = Join-Path $env:ProgramData 'Dell\FleetConsole'
New-Item -ItemType Directory -Force -Path $dir | Out-Null
$log = Join-Path $dir (""dcu-$Action-"" + (Get-Date -Format 'yyyyMMdd-HHmmss-fff') + '.log')
$cli = @(""/$Action"") + @($Options) + @(""-outputLog=$log"")
$p = Start-Process -FilePath $exe -ArgumentList $cli -PassThru -WindowStyle Hidden
$null = $p.Handle   # without touching Handle, ExitCode comes back empty after WaitForExit
$ran = ""$where`nCommand: dcu-cli.exe "" + ($cli -join ' ')
if (-not $p.WaitForExit($TimeoutMinutes * 60000)) {
    try { $p.Kill() } catch {}
    return [pscustomobject]@{ Result = 'Timed out'; Text = ""$ran`nStill running after $TimeoutMinutes minute(s); stopped waiting. Work already handed to Dell's service may carry on. Log: $log"" }
}
$code = $p.ExitCode
$tail = if (Test-Path -LiteralPath $log) { (Get-Content -LiteralPath $log -Tail 80 -ErrorAction SilentlyContinue) -join ""`n"" } else { '(Dell Command | Update wrote no log)' }
[pscustomobject]@{ Result = 'OK'; Text = ""$ran`nExit code $code`n`nDell's log ($log), last lines:`n$tail""; ExitCode = $code }";

    /// <summary>
    /// A popup to every session on the machine, console and RDP, via the machine's own msg.exe.
    /// Run on the target rather than "msg /server:" from here, which needs AllowRemoteRPC set on
    /// every target and fails on a default Windows 10/11 install.
    ///
    /// The text is piped in on stdin, not passed as an argument: Windows PowerShell 5.1 mangles
    /// embedded double quotes in native arguments, and stdin also keeps line breaks. The caller
    /// has already reduced it to plain ASCII (MessageText.ToPlain), because 5.1 pipes to native
    /// programs as ASCII and anything else would arrive as '?'.
    ///
    /// Sessions are listed first so "nobody is signed in" is reported as that, not as an error.
    /// </summary>
    public const string SendMessage = @"
param([string]$Text, [int]$Seconds)
$msg = Join-Path $env:SystemRoot 'System32\msg.exe'
if (-not (Test-Path -LiteralPath $msg)) {
    return [pscustomobject]@{ Result = 'Failed'; Text = 'msg.exe is not on this machine (Windows Home editions do not include it). Nothing was shown.' }
}
$q = (& quser.exe 2>&1 | Out-String)
$sessions = @($q -split ""`r?`n"" | Select-Object -Skip 1 | Where-Object { $_.Trim() -and $_ -notmatch 'No User exists' } | ForEach-Object {
    $f = $_.Trim().TrimStart('>') -split '\s+'
    $state = if ($_ -match '\bActive\b') { 'active' } elseif ($_ -match '\bDisc\b') { 'disconnected' } else { 'other' }
    ""$($f[0]) ($state)""
})
if ($sessions.Count -eq 0) {
    return [pscustomobject]@{ Result = 'No users'; Text = 'Nobody is signed in, so nothing was shown.'; Summary = '0 sessions' }
}
$o = ($Text | & $msg * ""/time:$Seconds"" 2>&1 | Out-String).Trim()
$code = $LASTEXITCODE
$who = $sessions -join ', '
if ($code -eq 0) {
    [pscustomobject]@{ Result = 'OK'; Text = ""Shown to $($sessions.Count) session(s): $who"" + $(if ($o) { ""`n$o"" } else { '' }); Summary = ""$($sessions.Count) session(s)""; ExitCode = $code }
} else {
    [pscustomobject]@{ Result = 'Failed'; Text = ""msg.exe exit code $code. Sessions: $who`n$o""; ExitCode = $code }
}";

    /// <summary>
    /// Asks every signed-in user, before a restart or shutdown, and waits for the answer. Yes/No
    /// prompts through the same Windows call msg.exe uses (WTSSendMessage), but with the answer kept:
    /// msg.exe is one-way. It runs on the target, as the remoting account, so nothing is installed and
    /// no scheduled task or helper file is needed. Every active session with a user is asked at once
    /// (a thread each); an RDP session and the console are both asked. $Seconds is how long they have;
    /// no answer in that time counts as "go ahead".
    ///
    /// The helper is C# compiled by Add-Type, which on Windows PowerShell 5.1 means C# 5: no string
    /// interpolation, no ?. and so on. The buttons are Yes and No only (Windows offers no custom
    /// labels here) and No is the default button, so a stray Enter cancels rather than restarts.
    ///
    /// Results: OK/proceed (everyone said Yes or timed out, or nobody is signed in), Declined (somebody
    /// said No; Summary names them), Failed (the prompt could not be shown to someone, so asking is
    /// incomplete and nothing should be sent).
    /// </summary>
    public const string AskUsers = """
    param([string]$Title, [string]$Text, [int]$Seconds)
    if ($Seconds -lt 10) { $Seconds = 10 }
    if (-not ('FleetAsk' -as [type])) {
    Add-Type -TypeDefinition @'
    using System;
    using System.Collections.Generic;
    using System.Runtime.InteropServices;
    using System.Threading;

    public static class FleetAsk
    {
        [StructLayout(LayoutKind.Sequential)]
        struct SessionInfo { public int SessionId; public IntPtr WinStationName; public int State; }

        [DllImport("wtsapi32.dll", EntryPoint = "WTSEnumerateSessionsW", SetLastError = true)]
        static extern bool EnumSessions(IntPtr server, int reserved, int version, out IntPtr info, out int count);
        [DllImport("wtsapi32.dll")]
        static extern void WTSFreeMemory(IntPtr p);
        [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", SetLastError = true)]
        static extern bool QueryInfo(IntPtr server, int session, int infoClass, out IntPtr buffer, out int bytes);
        [DllImport("wtsapi32.dll", EntryPoint = "WTSSendMessageW", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool SendMessage(IntPtr server, int session, string title, int titleBytes, string message, int messageBytes,
                                       int style, int timeout, out int response, bool wait);

        public class Answer { public int Session; public string User; public string Result; }

        static string Query(int session, int infoClass)
        {
            IntPtr buf; int n;
            if (!QueryInfo(IntPtr.Zero, session, infoClass, out buf, out n)) return "";
            try { return Marshal.PtrToStringUni(buf) ?? ""; } finally { WTSFreeMemory(buf); }
        }

        public static List<Answer> Ask(string title, string text, int seconds)
        {
            var answers = new List<Answer>();
            IntPtr info; int count;
            if (!EnumSessions(IntPtr.Zero, 0, 1, out info, out count))
                throw new InvalidOperationException("WTSEnumerateSessions failed, error " + Marshal.GetLastWin32Error());
            var sessions = new List<int>();
            try
            {
                int size = Marshal.SizeOf(typeof(SessionInfo));
                for (int i = 0; i < count; i++)
                {
                    var si = (SessionInfo)Marshal.PtrToStructure(new IntPtr(info.ToInt64() + (long)i * size), typeof(SessionInfo));
                    if (si.State == 0) sessions.Add(si.SessionId);      // WTSActive
                }
            }
            finally { WTSFreeMemory(info); }

            var threads = new List<Thread>();
            foreach (int s in sessions)
            {
                string user = Query(s, 5);                              // WTSUserName
                if (user.Length == 0) continue;                         // listener and service sessions have no user
                string domain = Query(s, 7);                            // WTSDomainName
                var a = new Answer { Session = s, User = domain.Length > 0 ? domain + "\\" + user : user, Result = "" };
                answers.Add(a);
                int session = s;
                var t = new Thread(delegate ()
                {
                    int response;
                    // MB_YESNO | MB_ICONQUESTION | MB_DEFBUTTON2 | MB_SETFOREGROUND | MB_TOPMOST
                    bool ok = SendMessage(IntPtr.Zero, session, title, title.Length * 2, text, text.Length * 2,
                                          0x4 | 0x20 | 0x100 | 0x10000 | 0x40000, seconds, out response, true);
                    if (!ok) a.Result = "Error " + Marshal.GetLastWin32Error();
                    else if (response == 6) a.Result = "Yes";
                    else if (response == 7) a.Result = "No";
                    else if (response == 32000) a.Result = "Timeout";
                    else a.Result = "Other " + response;
                });
                t.IsBackground = true;
                t.Start();
                threads.Add(t);
            }
            foreach (var t in threads) t.Join();
            return answers;
        }
    }
    '@
    }
    try { $answers = @([FleetAsk]::Ask($Title, $Text, $Seconds)) }
    catch { return [pscustomobject]@{ Result = 'Failed'; Text = "Could not list the signed-in sessions: $($_.Exception.Message). Nothing was asked." } }
    if ($answers.Count -eq 0) {
        return [pscustomobject]@{ Result = 'OK'; Text = 'Nobody is signed in, so there was nobody to ask.'; Summary = 'nobody signed in' }
    }
    $lines = ($answers | ForEach-Object { "$($_.User) (session $($_.Session)): $($_.Result)" }) -join "`n"
    $no  = @($answers | Where-Object { $_.Result -eq 'No' })
    $bad = @($answers | Where-Object { $_.Result -notin 'Yes', 'No', 'Timeout' })
    if ($no.Count -gt 0) {
        $who = ($no | ForEach-Object { $_.User }) -join ', '
        return [pscustomobject]@{ Result = 'Declined'; Text = "Cancelled by $who.`n$lines"; Summary = $who }
    }
    if ($bad.Count -gt 0) {
        return [pscustomobject]@{ Result = 'Failed'; Text = "The prompt could not be shown to everyone, so nothing was sent.`n$lines" }
    }
    [pscustomobject]@{ Result = 'OK'; Text = "Nobody cancelled.`n$lines"; Summary = 'proceed' }
    """;

    /// <summary>
    /// Restart / shut down / cancel. shutdown.exe writes to the console on failure, so the
    /// output is captured rather than left to leak into the pipeline as a phantom result.
    ///
    /// $Message is what logged-on users see in the countdown dialog (shutdown.exe /c, Windows
    /// allows up to 512 characters); blank uses a default naming who scheduled it. A $Delay of
    /// 0 means "skip the warning": restart immediately, no countdown dialog, so no message is
    /// sent either. The text returned spells out exactly what was issued, because "it said OK"
    /// is not enough when the question is why a machine restarted under someone.
    ///
    /// $AtUtc, when given, is a set time (round-trip UTC) and replaces $Delay: the countdown is
    /// worked out here, against the target's own clock, so a workstation clock that is a few
    /// minutes off does not move the restart. shutdown.exe accepts up to ten years.
    /// </summary>
    public const string Power = @"
param([string]$Action, [string]$By, [int]$Delay, [bool]$Force, [string]$Message, [string]$AtUtc)
$at = $null
if ($AtUtc) {
    $at = [datetime]::Parse($AtUtc, [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::RoundtripKind)
    $Delay = [int][math]::Ceiling(($at - [datetime]::UtcNow).TotalSeconds)
    if ($Delay -lt 60) { return [pscustomobject]@{ Result = 'Failed'; Text = ""The requested time $($at.ToLocalTime().ToString('yyyy-MM-dd HH:mm')) is less than a minute away on this machine's clock (or already past). Nothing was scheduled."" } }
    if ($Delay -gt 315360000) { return [pscustomobject]@{ Result = 'Failed'; Text = 'The requested time is more than ten years away; shutdown.exe cannot schedule that.' } }
}
$msg = if ([string]::IsNullOrWhiteSpace($Message)) { ""$Action scheduled by $By via Mad Mooney's Magic Management Console TM. Save your work."" } else { $Message }
switch ($Action) {
    'Restart'  { $a = @('/r','/t',""$Delay"") }
    'Shutdown' { $a = @('/s','/t',""$Delay"") }
    'Abort'    { $a = @('/a') }
    default    { throw ""Unknown power action '$Action'."" }
}
if ($Action -ne 'Abort') {
    if ($Delay -gt 0) { $a += @('/c', $msg) }
    if ($Force) { $a += '/f' }
}
$o = (& shutdown.exe @a 2>&1 | Out-String).Trim()
$code = $LASTEXITCODE
$issued = 'shutdown.exe ' + (($a | ForEach-Object { if ($_ -match '\s') { '""' + $_ + '""' } else { $_ } }) -join ' ')
if ($code -ne 0) {
    [pscustomobject]@{ Result = 'Failed'; Text = ""$issued`nshutdown.exe exit code $code. $o""; ExitCode = $code }
} else {
    $what = if ($Action -eq 'Abort') { 'Pending shutdown cancelled.' }
            elseif ($at) { ""$Action scheduled for $($at.ToLocalTime().ToString('yyyy-MM-dd HH:mm')) (this machine's local time), in $Delay second(s); users see: $msg"" }
            elseif ($Delay -gt 0) { ""$Action scheduled in $Delay second(s); users see: $msg"" }
            else { ""$Action issued immediately, no warning shown."" }
    [pscustomobject]@{ Result = 'OK'; Text = ""$issued`n$what""; ExitCode = $code }
}";

    // ---- startup items -------------------------------------------------------------------------------

    /// <summary>
    /// Shared by the startup list and the startup action. Registry Run entries and Startup-folder files
    /// are switched on and off the way Task Manager's Startup tab does it: a 12-byte value under
    /// Explorer\StartupApproved (first byte odd = disabled). That leaves the Run entry or the file
    /// itself untouched, so disabling is fully reversible from here or from Task Manager.
    ///
    /// Another user's HKCU is their NTUSER.DAT: read from HKEY_USERS when that user is signed in,
    /// otherwise loaded under a temporary name and ALWAYS unloaded again (a hive left loaded locks
    /// the profile for the next sign-in).
    /// </summary>
    private const string StartupHelpers = """
    if (-not (Test-Path 'HKU:\')) { New-PSDrive -Name HKU -PSProvider Registry -Root HKEY_USERS | Out-Null }
    $approvedBase = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved'

    function Clean([string]$s) { if ($null -eq $s) { return '' }; return ($s -replace '[\t\r\n]+', ' ').Trim() }

    # Enabled unless a StartupApproved entry says otherwise (an even first byte is enabled, an odd one disabled).
    function Test-Approved($root, [string]$sub, [string]$name) {
        if (-not $root) { return $true }
        try {
            $k = Get-Item -LiteralPath "$root\$approvedBase\$sub" -ErrorAction Stop
            $v = $k.GetValue($name)
            if ($v -is [byte[]] -and $v.Length -gt 0) { return (($v[0] -band 1) -eq 0) }
        } catch { }
        return $true
    }

    # A signed-in user's hive is already under HKU\SID. Otherwise load their NTUSER.DAT under a temporary name.
    function Mount-Hive([string]$sid, [string]$profilePath) {
        if (Test-Path -LiteralPath "HKU:\$sid") { return @{ Root = "HKU:\$sid"; Temp = $null } }
        $dat = Join-Path $profilePath 'NTUSER.DAT'
        # Another user's profile can refuse even the existence check (access denied); that means "cannot read it".
        if (-not (Test-Path -LiteralPath $dat -ErrorAction SilentlyContinue)) { return $null }
        $tmp = 'FleetConsole_' + ($sid -replace '[^A-Za-z0-9]', '_')
        $null = & reg.exe load "HKU\$tmp" $dat 2>&1
        if ($LASTEXITCODE -ne 0) { return $null }
        return @{ Root = "HKU:\$tmp"; Temp = $tmp }
    }

    function Dismount-Hive($h) {
        if (-not $h -or -not $h.Temp) { return }
        for ($i = 0; $i -lt 6; $i++) {
            [gc]::Collect(); [gc]::WaitForPendingFinalizers()
            $null = & reg.exe unload "HKU\$($h.Temp)" 2>&1
            if ($LASTEXITCODE -eq 0) { return }
            Start-Sleep -Milliseconds 500
        }
    }
    """;

    /// <summary>
    /// Everything that starts by itself at sign-in or boot and that Task Manager's Startup tab would
    /// show, plus scheduled tasks set to run at logon or startup (Microsoft's own are left out). One
    /// tab-separated row per item: Kind, Location, Name, Scope, Command, Publisher, Enabled, Sid,
    /// Detail. Kind and Location are what StartupAct needs to act on the item and are validated
    /// there, never trusted. Machine-wide Run keys (64 and 32-bit), the all-users Startup folder, and
    /// for every local profile its Run key and Startup folder. RunOnce is left out on purpose: it is
    /// a one-shot, not something that starts every time.
    /// </summary>
    public const string StartupList = StartupHelpers + "\n" + """
    $rows  = New-Object System.Collections.Generic.List[string]
    $notes = New-Object System.Collections.Generic.List[string]

    function Get-Publisher([string]$cmd) {
        try {
            $c = [Environment]::ExpandEnvironmentVariables($cmd.Trim())
            if ($c -match '^"([^"]+)"') { $exe = $Matches[1] }
            elseif ($c -match '^(?<p>[A-Za-z]:\\.*?\.(exe|com|bat|cmd))(\s|$)') { $exe = $Matches['p'] }
            else { $exe = ($c -split '\s+')[0] }
            if ($exe -and (Test-Path -LiteralPath $exe -PathType Leaf -ErrorAction SilentlyContinue)) {
                return (Clean ([string](Get-Item -LiteralPath $exe -ErrorAction Stop).VersionInfo.CompanyName))
            }
        } catch { }
        return ''
    }

    function Add-Row($kind, $loc, $name, $scope, $cmd, $enabled, $sid, $detail) {
        $f = @($kind, $loc, $name, $scope, $cmd, (Get-Publisher ([string]$cmd)), $enabled, $sid, $detail) | ForEach-Object { Clean ([string]$_) }
        $rows.Add(($f -join [char]9))
    }

    # $root: where StartupApproved lives for this item. $loc: the key path reported (the SID form, even
    # when the hive is mounted under a temporary name).
    function Read-Run($root, [string]$keyPath, [string]$loc, [string]$kind, [string]$scope, [string]$sid) {
        try { $k = Get-Item -LiteralPath $keyPath -ErrorAction Stop } catch { return }
        $sub = if ($kind -eq 'Run32') { 'Run32' } else { 'Run' }
        foreach ($n in $k.GetValueNames()) {
            if ($n -eq '') { continue }
            Add-Row $kind $loc $n $scope ([string]$k.GetValue($n)) (Test-Approved $root $sub $n) $sid ''
        }
    }

    function Read-Folder([string]$folder, $root, [string]$scope, [string]$sid) {
        if (-not (Test-Path -LiteralPath $folder -ErrorAction SilentlyContinue)) { return }
        $sh = $null
        foreach ($f in Get-ChildItem -LiteralPath $folder -File -Force -ErrorAction SilentlyContinue) {
            if ($f.Name -ieq 'desktop.ini') { continue }
            $cmd = $f.FullName
            if ($f.Extension -ieq '.lnk') {
                try {
                    if (-not $sh) { $sh = New-Object -ComObject WScript.Shell }
                    $l = $sh.CreateShortcut($f.FullName)
                    $cmd = ($l.TargetPath + ' ' + $l.Arguments).Trim()
                } catch { }
            }
            Add-Row 'Folder' $folder $f.Name $scope $cmd (Test-Approved $root 'StartupFolder' $f.Name) $sid ''
        }
    }

    $runKey = 'SOFTWARE\Microsoft\Windows\CurrentVersion\Run'
    Read-Run 'HKLM:' "HKLM:\$runKey" "HKLM:\$runKey" 'Run' 'All users' ''
    Read-Run 'HKLM:' "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run" "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run" 'Run32' 'All users' ''
    Read-Folder (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\StartUp') 'HKLM:' 'All users' ''

    $profiles = @(Get-CimInstance Win32_UserProfile -ErrorAction SilentlyContinue |
        Where-Object { -not $_.Special -and $_.LocalPath -and (Test-Path -LiteralPath $_.LocalPath -ErrorAction SilentlyContinue) })
    foreach ($p in $profiles) {
        $sid = [string]$p.SID
        $who = try { (New-Object System.Security.Principal.SecurityIdentifier $sid).Translate([System.Security.Principal.NTAccount]).Value } catch { Split-Path $p.LocalPath -Leaf }
        $h = $null
        try {
            $h = Mount-Hive $sid $p.LocalPath
            if ($h) { Read-Run $h.Root "$($h.Root)\$runKey" "HKU:\$sid\$runKey" 'Run' $who $sid }
            else { $notes.Add("the registry of $who could not be read (their profile is in use or locked), so their Run entries are not listed") }
            Read-Folder (Join-Path $p.LocalPath 'AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup') $(if ($h) { $h.Root } else { $null }) $who $sid
        } finally { Dismount-Hive $h }
    }

    try {
        foreach ($t in @(Get-ScheduledTask -ErrorAction Stop | Where-Object { $_.TaskPath -notlike '\Microsoft\*' })) {
            $kinds = @($t.Triggers | ForEach-Object { $_.CimClass.CimClassName })
            $boot  = $kinds -contains 'MSFT_TaskBootTrigger'
            $logon = $kinds -contains 'MSFT_TaskLogonTrigger'
            if (-not ($boot -or $logon)) { continue }
            $when = if ($boot -and $logon) { 'at startup and logon' } elseif ($boot) { 'at startup' } else { 'at logon' }
            $cmd  = (@($t.Actions | ForEach-Object { ($_.Execute + ' ' + $_.Arguments).Trim() }) -join ' ; ')
            $who  = if ($t.Principal.UserId) { [string]$t.Principal.UserId } else { 'Machine' }
            Add-Row 'Task' $t.TaskPath $t.TaskName $who $cmd ([bool]$t.Settings.Enabled) '' $when
        }
    } catch { $notes.Add("scheduled tasks could not be read: $($_.Exception.Message)") }

    [pscustomobject]@{
        Result  = 'OK'
        Text    = ($rows -join [Environment]::NewLine)
        Summary = "$($rows.Count) item(s)" + $(if ($notes.Count -gt 0) { '; ' + ($notes -join '; ') } else { '' })
    }
    """;

    /// <summary>
    /// Enable, disable or remove ONE startup item. Nothing the workstation sends is trusted: the kind
    /// must be one of four, a registry location must be exactly one of the Run keys (machine, 32-bit
    /// machine, or a profile's), a folder must be exactly the all-users or a profile's Startup folder
    /// with a bare file name, and a task must be outside \Microsoft\. Anything else is refused and
    /// nothing is changed. Remove never applies to a scheduled task (disable it instead), and deletes
    /// only the one Run value or file; its text records what was removed so it can be put back by hand.
    /// Disable and Enable are verified by reading the state back.
    /// </summary>
    public const string StartupAct = """
    param([string]$Action, [string]$Kind, [string]$Location, [string]$Name, [string]$Sid)
    """ + "\n" + StartupHelpers + "\n" + """
    function Fail([string]$why) { [pscustomobject]@{ Result = 'Failed'; Text = $why } }

    if ($Action -notin 'Enable', 'Disable', 'Remove') { return (Fail "Unknown action '$Action'; nothing was changed.") }
    if ($Kind -notin 'Run', 'Run32', 'Folder', 'Task') { return (Fail "Unknown item kind '$Kind'; nothing was changed.") }
    if ([string]::IsNullOrWhiteSpace($Name) -or $Name -eq '.' -or $Name -eq '..') { return (Fail 'No item name was given; nothing was changed.') }

    function Set-Approved([string]$ak, [string]$name, [bool]$on) {
        if (-not (Test-Path -LiteralPath $ak)) { New-Item -Path $ak -Force | Out-Null }
        $b = New-Object byte[] 12
        if ($on) { $b[0] = 2 } else { $b[0] = 3; [BitConverter]::GetBytes([DateTime]::UtcNow.ToFileTimeUtc()).CopyTo($b, 4) }
        Set-ItemProperty -LiteralPath $ak -Name $name -Value $b -Type Binary -ErrorAction Stop
    }

    # ---- scheduled task: enable or disable only
    if ($Kind -eq 'Task') {
        if ($Location -notmatch '^\\([^\\*?\[\]]+\\)*$' -or $Location -like '\Microsoft\*') { return (Fail "Refused task location '$Location'; nothing was changed.") }
        if ($Name -match '[\\/*?\[\]]') { return (Fail "Refused task name '$Name'; nothing was changed.") }
        if ($Action -eq 'Remove') { return (Fail 'Scheduled tasks are not removed from here. Disable it instead; that is reversible.') }
        try {
            $null = Get-ScheduledTask -TaskPath $Location -TaskName $Name -ErrorAction Stop
            if ($Action -eq 'Disable') { $null = Disable-ScheduledTask -TaskPath $Location -TaskName $Name -ErrorAction Stop }
            else { $null = Enable-ScheduledTask -TaskPath $Location -TaskName $Name -ErrorAction Stop }
            $on = [bool](Get-ScheduledTask -TaskPath $Location -TaskName $Name -ErrorAction Stop).Settings.Enabled
        } catch { return (Fail "Scheduled task $Location$Name : $($_.Exception.Message)") }
        if ($on -ne ($Action -eq 'Enable')) { return (Fail "Asked to $($Action.ToLower()) the task $Location$Name but it reads back as $(if ($on) { 'enabled' } else { 'disabled' }).") }
        return [pscustomobject]@{ Result = 'OK'; Text = "$Action done: scheduled task $Location$Name is now $(if ($on) { 'enabled' } else { 'disabled' })."; Summary = $(if ($on) { 'Enabled' } else { 'Disabled' }) }
    }

    # ---- registry Run entry or Startup-folder file: work out whose hive, and that the location is one we allow
    $userSid = $null; $profilePath = $null; $sub = 'Run'
    if ($Kind -eq 'Folder') {
        $sub = 'StartupFolder'
        if ($Name -match '[\\/:]') { return (Fail "Refused file name '$Name'; nothing was changed.") }
        $common = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\StartUp'
        if ($Location.TrimEnd('\') -ieq $common.TrimEnd('\')) { $root = 'HKLM:' }
        else {
            $prof = @(Get-CimInstance Win32_UserProfile -ErrorAction SilentlyContinue | Where-Object {
                -not $_.Special -and $_.LocalPath -and $_.SID -eq $Sid -and
                $Location.TrimEnd('\') -ieq (Join-Path $_.LocalPath 'AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup').TrimEnd('\') })
            if ($prof.Count -ne 1) { return (Fail "Refused folder '$Location': not a Startup folder of this machine. Nothing was changed.") }
            $userSid = [string]$prof[0].SID; $profilePath = $prof[0].LocalPath
        }
        $file = Join-Path $Location $Name
        if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { return (Fail "$file is no longer there; nothing was changed.") }
    } else {
        $m = [regex]::Match($Location, '(?i)^(?:HKLM:\\SOFTWARE\\(?<w>WOW6432Node\\)?Microsoft\\Windows\\CurrentVersion\\Run|HKU:\\(?<sid>S-1-[0-9-]+)\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Run)$')
        if (-not $m.Success) { return (Fail "Refused registry location '$Location'; nothing was changed.") }
        if ($Kind -eq 'Run32') { $sub = 'Run32'; if (-not $m.Groups['w'].Success) { return (Fail "Refused: '$Location' is not a 32-bit Run key. Nothing was changed.") } }
        elseif ($m.Groups['w'].Success) { return (Fail "Refused: '$Location' is a 32-bit Run key but the item says it is not. Nothing was changed.") }
        if ($m.Groups['sid'].Success) {
            $userSid = $m.Groups['sid'].Value
            $prof = @(Get-CimInstance Win32_UserProfile -ErrorAction SilentlyContinue | Where-Object { -not $_.Special -and $_.SID -eq $userSid })
            if ($prof.Count -ne 1) { return (Fail "No local profile has the SID $userSid; nothing was changed.") }
            $profilePath = $prof[0].LocalPath
        } else { $root = 'HKLM:' }
    }

    $h = $null
    try {
        if ($userSid) {
            $h = Mount-Hive $userSid $profilePath
            if (-not $h) { return (Fail "Could not open that user's registry (their profile may be in use or locked). Nothing was changed.") }
            $root = $h.Root
        }
        $runPath = $null
        if ($Kind -ne 'Folder') { $runPath = ($Location -replace '^(?i)HKU:\\S-1-[0-9-]+', $root) }
        $ak = "$root\$approvedBase\$sub"

        if ($Kind -ne 'Folder') {
            try { $k = Get-Item -LiteralPath $runPath -ErrorAction Stop; $was = $k.GetValue($Name) } catch { $was = $null }
            if ($null -eq $was) { return (Fail "$Location\$Name is no longer there; nothing was changed.") }
        }

        if ($Action -eq 'Remove') {
            if ($Kind -eq 'Folder') { Remove-Item -LiteralPath $file -Force -ErrorAction Stop; $what = "the file $file" }
            else { Remove-ItemProperty -LiteralPath $runPath -Name $Name -ErrorAction Stop; $what = "$Location\$Name (it was: $was)" }
            try { Remove-ItemProperty -LiteralPath $ak -Name $Name -ErrorAction SilentlyContinue } catch { }
            $gone = if ($Kind -eq 'Folder') { -not (Test-Path -LiteralPath $file) } else { $null -eq (Get-Item -LiteralPath $runPath).GetValue($Name) }
            if (-not $gone) { return (Fail "Tried to remove $what but it is still there.") }
            return [pscustomobject]@{ Result = 'OK'; Text = "Removed $what. To put it back, recreate it by hand."; Summary = 'Removed' }
        }

        $want = ($Action -eq 'Enable')
        Set-Approved $ak $Name $want
        $now = Test-Approved $root $sub $Name
        if ($now -ne $want) { return (Fail "Asked to $($Action.ToLower()) $Name but it reads back as $(if ($now) { 'enabled' } else { 'disabled' }).") }
        [pscustomobject]@{
            Result  = 'OK'
            Text    = "$Name is now $(if ($now) { 'enabled' } else { 'disabled' }) (the same switch Task Manager's Startup tab uses). It takes effect at the next sign-in or boot; anything already running keeps running."
            Summary = $(if ($now) { 'Enabled' } else { 'Disabled' })
        }
    }
    catch { Fail "$Action failed: $($_.Exception.Message)" }
    finally { Dismount-Hive $h }
    """;

    public const string BitLockerStatus = @"
$sys = $env:SystemDrive
try { $vols = @(Get-BitLockerVolume -ErrorAction Stop) }
catch { return [pscustomobject]@{ Result='Failed'; Summary='unavailable'; Text=""Get-BitLockerVolume failed: $($_.Exception.Message)"" } }
# ProtectionStatus Off on a still-encrypted volume means suspended. There is no supported
# way to read how many reboots of suspension remain.
function State($v) {
    if ($v.ProtectionStatus -eq 'On') { 'On' }
    elseif ($v.VolumeStatus -match 'Encrypted') { 'Suspended' }
    else { 'Off' }
}
$lines = foreach ($v in $vols) {
    '{0,-5} {1,-10} {2,-24} {3,3}%  {4}' -f $v.MountPoint, (State $v), $v.VolumeStatus, $v.EncryptionPercentage, $v.EncryptionMethod
}
$sv = @($vols | Where-Object { $_.MountPoint -eq $sys })[0]
$sum = if ($sv) { $s = State $sv; if ($s -eq 'On') { ""On $($sv.EncryptionPercentage)%"" } else { $s } } else { 'no OS volume' }
[pscustomobject]@{ Result='OK'; Summary=$sum; Text=($lines -join [Environment]::NewLine) }";

    /// <summary>
    /// Suspend, VERIFY, then reboot. If protection was on and did not actually go off, the
    /// machine is reported and left running. Rebooting a still-protected machine after a
    /// firmware or boot change is how you strand it at a recovery prompt with nobody there.
    /// </summary>
    public const string BitLockerSuspendReboot = @"
param([int]$RebootCount, [int]$Delay, [string]$By, [bool]$Force, [string]$Message)
$sys = $env:SystemDrive
$log = New-Object System.Collections.Generic.List[string]
$blocked = $false
$summary = 'n/a'

$vol = $null
try { $vol = Get-BitLockerVolume -MountPoint $sys -ErrorAction Stop }
catch { $log.Add(""BitLocker is not available here ($($_.Exception.Message)). Continuing without suspending."") }

if ($vol) {
    if ($vol.ProtectionStatus -eq 'On') {
        try {
            Suspend-BitLocker -MountPoint $sys -RebootCount $RebootCount -ErrorAction Stop | Out-Null
            $after = Get-BitLockerVolume -MountPoint $sys -ErrorAction Stop
            if ($after.ProtectionStatus -eq 'On') {
                $blocked = $true
                $log.Add(""Suspend-BitLocker returned success but protection on $sys is still On. Reboot cancelled."")
            } else {
                $summary = 'Suspended'
                $log.Add(""BitLocker suspended on $sys for $RebootCount reboot(s)."")
            }
        } catch {
            $blocked = $true
            $log.Add(""Suspend-BitLocker failed: $($_.Exception.Message). Reboot cancelled."")
        }
    } elseif ($vol.VolumeStatus -match 'Encrypted') {
        $summary = 'Suspended'
        $log.Add(""$sys is encrypted but protection is already off - suspended previously. Proceeding."")
    } else {
        $summary = 'Off'
        $log.Add(""$sys is not BitLocker protected ($($vol.VolumeStatus)). Nothing to suspend."")
    }
}

if ($blocked) {
    return [pscustomobject]@{ Result='Failed'; Summary='suspend failed'; Text=($log -join [Environment]::NewLine) }
}

# shutdown.exe implies /f whenever /t is above zero, so passing it only changes an
# immediate reboot.
$msg = if ([string]::IsNullOrWhiteSpace($Message)) { ""Restart scheduled by $By via Mad Mooney's Magic Management Console TM. Save your work."" } else { $Message }
$a = @('/r','/t',""$Delay"")
if ($Delay -gt 0) { $a += @('/c', $msg) }   # no countdown dialog at 0, so there is nowhere to show a message
if ($Force) { $a += '/f' }
$o = (& shutdown.exe @a 2>&1 | Out-String).Trim()
$code = $LASTEXITCODE
if ($code -ne 0) {
    $log.Add(""shutdown.exe exit code $code. $o"")
    return [pscustomobject]@{ Result='Failed'; Summary=$summary; Text=($log -join [Environment]::NewLine); ExitCode=$code }
}
$log.Add('shutdown.exe ' + (($a | ForEach-Object { if ($_ -match '\s') { '""' + $_ + '""' } else { $_ } }) -join ' '))
$log.Add($(if ($Delay -gt 0) { ""Reboot scheduled in $Delay second(s); users see: $msg"" } else { 'Reboot issued immediately, no warning shown.' }))
[pscustomobject]@{ Result='OK'; Summary=$summary; Text=($log -join [Environment]::NewLine); ExitCode=$code }";

    public const string BitLockerResume = @"
$sys = $env:SystemDrive
try {
    $v = Get-BitLockerVolume -MountPoint $sys -ErrorAction Stop
    if ($v.ProtectionStatus -eq 'On') {
        return [pscustomobject]@{ Result='OK'; Summary=""On $($v.EncryptionPercentage)%""; Text=""Protection on $sys is already On."" }
    }
    if ($v.VolumeStatus -notmatch 'Encrypted') {
        return [pscustomobject]@{ Result='OK'; Summary='Off'; Text=""$sys is not encrypted ($($v.VolumeStatus)). Nothing to resume."" }
    }
    Resume-BitLocker -MountPoint $sys -ErrorAction Stop | Out-Null
    $a = Get-BitLockerVolume -MountPoint $sys -ErrorAction Stop
    [pscustomobject]@{
        Result  = $(if ($a.ProtectionStatus -eq 'On') { 'OK' } else { 'Failed' })
        Summary = $(if ($a.ProtectionStatus -eq 'On') { ""On $($a.EncryptionPercentage)%"" } else { 'Suspended' })
        Text    = ""Protection on $sys is now $($a.ProtectionStatus).""
    }
} catch { [pscustomobject]@{ Result='Failed'; Summary='error'; Text=$_.Exception.Message } }";

    /// <summary>Runs the pushed payload, with the working directory set to the drop folder.</summary>
    public const string RunPushed = @"
param([string]$Dir, [string]$Cmd)
" + RunPrelude + @"
Set-Location -LiteralPath $Dir
$global:LASTEXITCODE = $null
$items = @(& ([scriptblock]::Create($Cmd)) *>&1)
$code  = $global:LASTEXITCODE
$real  = @($items | Where-Object { $_ -is [System.Management.Automation.ErrorRecord] -and $_.FullyQualifiedErrorId -notlike 'NativeCommandError*' }).Count
$text  = ($items | Out-String -Width 250).TrimEnd()
# The exit code is returned raw. Whether it counts as success (0 and 3010 by default, more if
# the step says so) is the caller's decision, not this script's - a script that guessed would
# have to guess the same for every installer in the world.
[pscustomobject]@{
    Result     = $(if ($real -gt 0) { 'Errors' } else { 'OK' })
    Text       = $text
    ExitCode   = $code
    ErrorCount = $real
}";

    /// <summary>
    /// One chunk of the WinRM copy fallback. WSMan's default MaxEnvelopeSize is 500 KB, so a
    /// whole installer cannot travel in a single message however tempting that would be.
    /// </summary>
    public const string WriteChunk = @"
param([string]$Path, [string]$B64, [bool]$First)
$bytes = [Convert]::FromBase64String($B64)
$mode  = if ($First) { [System.IO.FileMode]::Create } else { [System.IO.FileMode]::Append }
$fs = New-Object System.IO.FileStream($Path, $mode, [System.IO.FileAccess]::Write)
try { $fs.Write($bytes, 0, $bytes.Length) } finally { $fs.Dispose() }
[pscustomobject]@{ Result = 'OK'; Text = ""$((Get-Item -LiteralPath $Path).Length)"" }";

    public const string EnsureDir = @"
param([string]$Dir)
if (-not (Test-Path -LiteralPath $Dir)) { New-Item -ItemType Directory -Path $Dir -Force | Out-Null }
[pscustomobject]@{ Result = 'OK'; Text = ""Ready: $Dir"" }";

    /// <summary>
    /// Removes the named files and folders (folders with everything inside) from the drop folder.
    /// Names are bare names only: anything with a path separator or a drive colon, or "." / "..",
    /// is refused rather than followed out of the drop folder. A name that is already gone is
    /// fine. Anything that could not be removed (a locked file) makes the step fail, and says which.
    /// </summary>
    public const string RemovePushed = @"
param([string]$Dir, [string[]]$Names)
$log = New-Object System.Collections.Generic.List[string]
$bad = 0
foreach ($n in $Names) {
    if ([string]::IsNullOrWhiteSpace($n) -or $n -eq '.' -or $n -eq '..' -or $n -match '[\\/:]') {
        $bad++; $log.Add(""Refused '$n': not a plain file or folder name.""); continue
    }
    $p = Join-Path $Dir $n
    if (-not (Test-Path -LiteralPath $p)) { $log.Add(""$n : already gone.""); continue }
    $isDir = (Get-Item -LiteralPath $p -Force).PSIsContainer
    try {
        Remove-Item -LiteralPath $p -Recurse -Force -ErrorAction Stop
        $log.Add($(if ($isDir) { ""Removed folder $n and everything in it."" } else { ""Removed $n."" }))
    } catch {
        $bad++; $log.Add(""Could not remove $n : $($_.Exception.Message)"")
    }
}
[pscustomobject]@{ Result = $(if ($bad -gt 0) { 'Failed' } else { 'OK' }); Text = ($log -join [Environment]::NewLine) }";

    /// <summary>Sample library written on first run so the script tab is not an empty box.</summary>
    public static readonly (string Name, string Body)[] Samples =
    {
        ("Disk space (all drives)", @"Get-CimInstance Win32_LogicalDisk -Filter ""DriveType=3"" |
    Select-Object DeviceID,
        @{n='FreeGB';e={[math]::Round($_.FreeSpace/1GB,1)}},
        @{n='SizeGB';e={[math]::Round($_.Size/1GB,1)}},
        @{n='FreePct';e={[math]::Round(100*$_.FreeSpace/$_.Size)}} |
    Format-Table -AutoSize"),

        ("Top CPU processes", @"Get-Process | Sort-Object CPU -Descending | Select-Object -First 5 Name, Id,
    @{n='CPUsec';e={[math]::Round($_.CPU)}},
    @{n='MemMB';e={[math]::Round($_.WorkingSet64/1MB)}} | Format-Table -AutoSize"),

        ("Stopped automatic services", @"Get-CimInstance Win32_Service -Filter ""StartMode='Auto' AND State<>'Running'"" |
    Select-Object Name, DisplayName, State | Format-Table -AutoSize"),

        ("Local administrators", @"Get-LocalGroupMember -Group Administrators |
    Select-Object Name, ObjectClass, PrincipalSource | Format-Table -AutoSize"),

        ("Group Policy update", @"gpupdate /target:computer /force"),

        ("Recent unexpected shutdowns", @"Get-WinEvent -FilterHashtable @{LogName='System'; Id=6008,41,1001} -MaxEvents 5 -ErrorAction SilentlyContinue |
    Select-Object TimeCreated, Id, @{n='Message';e={($_.Message -split ""`r?`n"")[0]}} |
    Format-Table -AutoSize -Wrap"),

        ("Pending reboot detail", @"$cbs = Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending'
$wu  = Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired'
""Component Based Servicing : $cbs""
""Windows Update            : $wu"""),
    };
}
