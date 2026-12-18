using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;
using System.Management.Automation.Runspaces;
using FleetConsole.Models;

namespace FleetConsole.Services;

public sealed class PushRequest
{
    public required IReadOnlyList<string> LocalFiles { get; init; }
    public required string Destination { get; init; }      // local path on the TARGET, e.g. C:\Temp\FleetConsole
    public string? Command { get; init; }
    public int TimeoutSeconds { get; init; } = 600;
    public bool DeleteAfter { get; init; }

    /// <summary>Exit codes that count as success. Null means the default (0 and 3010).</summary>
    public IReadOnlyList<int>? SuccessCodes { get; init; }

    private long? _totalBytes;
    /// <summary>Walks every chosen folder, so worked out once rather than on every read.</summary>
    public long TotalBytes => _totalBytes ??= CopySources.SizeOf(LocalFiles);
}

/// <summary>
/// Copies files to targets and runs commands there — as separate, separately-tracked
/// operations. Copy, run and cleanup are three different things that fail in three different
/// ways, and an operator staring at "Failed" needs to know which one it was, so each is its own
/// step with its own timing, output and (for the run) exit code.
///
/// SMB to the admin share first, because Copy-Item -ToSession chunks everything through
/// WSMan and crawls for anything installer-sized. The SMB route also sidesteps the
/// double-hop problem outright: the bytes go from this workstation straight to the target,
/// never from inside a remote session, so no credential delegation is involved.
/// If 445 is shut and 5985 is open, it falls back to the WinRM copy and says so.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class PushService
{
    private readonly PowerShellService _ps;
    private readonly CredentialStore _creds;

    public PushService(PowerShellService ps, CredentialStore creds) { _ps = ps; _creds = creds; }

    // ---- composed push, for the Push dialog ---------------------------------------------------

    public IReadOnlyList<string> PlanTitles(PushRequest req)
    {
        var titles = new List<string> { $"Copy {CopySources.Describe(req.LocalFiles)} to {req.Destination}" };
        if (!string.IsNullOrWhiteSpace(req.Command)) titles.Add("Run: " + Shorten(req.Command));
        if (req.DeleteAfter) titles.Add("Delete the pushed files and folders");
        return titles;
    }

    public static string Shorten(string s, int max = 70)
    {
        var one = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return one.Length > max ? one[..max] + "…" : one;
    }

    public async Task<RemoteOutcome> PushAsync(string computer, PushRequest req, IStepReporter rep, CancellationToken ct)
    {
        rep.Plan(PlanTitles(req));
        int step = 0;

        var copy = await rep.TrackAsync(step, () => CopyAsync(computer, req.LocalFiles, req.Destination, rep, 0, ct));
        if (!copy.IsOk)
        {
            rep.SkipRemaining("Not run: the copy failed.");
            return new RemoteOutcome(computer, copy.Result == "Not reached" ? "Not reached" : "Failed",
                                     "Copy failed.\n" + copy.Text);
        }
        step++;

        RemoteOutcome? run = null;
        if (!string.IsNullOrWhiteSpace(req.Command))
        {
            var runStep = step++;
            run = await rep.TrackAsync(runStep,
                () => RunCommandAsync(computer, req.Destination, req.Command!, req.TimeoutSeconds, req.SuccessCodes, ct));
        }

        if (req.DeleteAfter)
        {
            // Cleanup runs whether or not the command succeeded: leaving a failed installer's
            // payload lying around helps nobody, and the operator asked for the files gone.
            await rep.TrackAsync(step++, () => DeleteAsync(computer, req.Destination, CopySources.TopLevelNames(req.LocalFiles), ct));
        }

        var sb = new List<string> { $"Copied {CopySources.Describe(req.LocalFiles)} via {copy.Summary}." };
        if (run is not null)
            sb.Add(run.IsOk
                ? $"Command finished{(run.ExitCode is { } c ? $" with exit code {c}" : "")}."
                : $"Command did not succeed ({run.Result}){(run.ExitCode is { } c2 ? $", exit code {c2}" : "")}.");
        return new RemoteOutcome(computer, run?.Result ?? "OK", string.Join(Environment.NewLine, sb), run?.Summary, run?.ExitCode);
    }

    // ---- copy ------------------------------------------------------------------------------------

    /// <summary>Copies files and whole folders into the destination folder on the target. A folder
    /// keeps its own name and structure underneath it. Summary is "SMB" or "WinRM" — which route
    /// it took, since the slow fallback is worth knowing about.</summary>
    public async Task<RemoteOutcome> CopyAsync(string computer, IReadOnlyList<string> sources, string destination,
                                               IStepReporter rep, int step, CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            var log = new List<string>();
            Runspace? rs = null;
            try
            {
                ct.ThrowIfCancellationRequested();
                // Listed up front, before either route: a missing source is the operator's problem
                // and must not be mistaken for an SMB failure and retried over WinRM.
                var plan = CopySources.Expand(sources);
                log.Add($"To copy: {plan.Summary}.");

                bool viaSmb = TryCopyOverSmb(computer, plan, destination, log, rep, step, ct);
                if (!viaSmb)
                {
                    rs = _ps.OpenRunspace(computer);
                    CopyOverWinRm(rs, computer, plan, destination, log, rep, step, ct);
                }
                return new RemoteOutcome(computer, "OK", string.Join(Environment.NewLine, log), viaSmb ? "SMB" : "WinRM");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                log.Add("ERROR: " + CimInventoryService.Clean(ex));
                return new RemoteOutcome(computer, "Failed", string.Join(Environment.NewLine, log));
            }
            finally { rs?.Dispose(); }
        }, ct).ConfigureAwait(false);
    }

    private bool TryCopyOverSmb(string computer, CopyPlan plan, string destination,
                                List<string> log, IStepReporter rep, int step, CancellationToken ct)
    {
        // C:\Temp\Foo  ->  share \\host\C$ , relative Temp\Foo
        var drive = destination[0];
        var relative = destination.Length > 3 ? destination[3..].TrimEnd('\\') : "";
        var share = $@"\\{computer}\{drive}$";
        var uncDir = string.IsNullOrEmpty(relative) ? share : Path.Combine(share, relative);

        NetConnection? conn = null;
        var stepLog = new List<string>();
        try
        {
            conn = NetConnection.Open(share, _creds);
            Directory.CreateDirectory(uncDir);
            stepLog.Add($"Route: SMB to {uncDir}");
            int n = 0;
            foreach (var src in plan.Sources)
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                foreach (var d in src.Dirs) Directory.CreateDirectory(Path.Combine(uncDir, d));

                foreach (var item in src.Items)
                {
                    ct.ThrowIfCancellationRequested();
                    n++;
                    rep.Detail(step, $"SMB: file {n} of {plan.FileCount}: {item.Rel} ({Mb(item.Size)})");
                    var dest = Path.Combine(uncDir, item.Rel);
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    File.Copy(item.Local, dest, overwrite: true);

                    // A short copy discovered after the installer has run is far worse than one
                    // discovered here, so the landed size is checked before the step counts as done.
                    var landed = new FileInfo(dest).Length;
                    if (landed != item.Size) throw new IOException($"{item.Rel} copied short: {landed:n0} of {item.Size:n0} bytes arrived.");
                }
                stepLog.Add(src.IsDir
                    ? $"Copied folder {src.Top}: {src.Items.Count} file(s) in {src.Dirs.Count} folder(s), {Mb(src.Items.Sum(i => i.Size))} in {sw.Elapsed.TotalSeconds:0.0}s, sizes verified."
                    : $"Copied {src.Top}: {Mb(src.Items[0].Size)} in {sw.Elapsed.TotalSeconds:0.0}s, size verified.");
            }
            stepLog.Add($"{plan.Summary} now in {destination} on {computer}.");
            log.AddRange(stepLog);
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            log.Add($"SMB copy failed ({CimInventoryService.Clean(ex)}); falling back to WinRM.");
            return false;
        }
        finally { conn?.Dispose(); }
    }

    /// <summary>
    /// 192 KB of raw bytes becomes ~256 KB of base64, which sits comfortably inside WSMan's
    /// default 500 KB MaxEnvelopeSize. Sending a whole installer in one message would simply
    /// be rejected by the listener.
    /// </summary>
    private const int ChunkBytes = 192 * 1024;

    private static void CopyOverWinRm(Runspace rs, string computer, CopyPlan plan, string destination,
                                      List<string> log, IStepReporter rep, int step, CancellationToken ct)
    {
        log.Add($"Route: WinRM chunks to {destination} (slow fallback)");
        var mk = PowerShellService.RunInRunspace(rs, computer, RemoteScripts.EnsureDir,
                                                 new object?[] { destination }, ct);
        if (!mk.IsOk) throw new IOException($"Could not create {destination}: {mk.Text}");

        int n = 0;
        foreach (var src in plan.Sources)
        {
            var srcWatch = System.Diagnostics.Stopwatch.StartNew();
            foreach (var d in src.Dirs)
            {
                ct.ThrowIfCancellationRequested();
                var made = PowerShellService.RunInRunspace(rs, computer, RemoteScripts.EnsureDir,
                                                           new object?[] { destination.TrimEnd('\\') + "\\" + d }, ct);
                if (!made.IsOk) throw new IOException($"Could not create folder {d}: {made.Text}");
            }

            foreach (var item in src.Items)
            {
                ct.ThrowIfCancellationRequested();
                n++;
                var remotePath = destination.TrimEnd('\\') + "\\" + item.Rel;
                var expected = item.Size;

                using var stream = File.OpenRead(item.Local);
                var buffer = new byte[ChunkBytes];
                bool first = true;
                long sent = 0;
                int lastPct = -1;
                string lastText = "0";

                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int read = stream.Read(buffer, 0, buffer.Length);
                    if (read == 0) break;
                    var b64 = Convert.ToBase64String(buffer, 0, read);
                    var r = PowerShellService.RunInRunspace(rs, computer, RemoteScripts.WriteChunk,
                                                            new object?[] { remotePath, b64, first }, ct);
                    if (!r.IsOk) throw new IOException($"Could not write {item.Rel}: {r.Text}");
                    lastText = r.Text;
                    first = false;
                    sent += read;

                    int pct = expected == 0 ? 100 : (int)(100 * sent / expected);
                    if (pct != lastPct)
                    {
                        lastPct = pct;
                        rep.Detail(step, $"WinRM: file {n} of {plan.FileCount}: {item.Rel} {pct}% ({Mb(sent)} of {Mb(expected)})");
                    }
                }

                // An empty source file never enters the loop, so it needs one explicit create.
                if (first)
                {
                    var r = PowerShellService.RunInRunspace(rs, computer, RemoteScripts.WriteChunk,
                                                            new object?[] { remotePath, "", true }, ct);
                    if (!r.IsOk) throw new IOException($"Could not write {item.Rel}: {r.Text}");
                    lastText = r.Text;
                }

                // The target reports the file length it ended up with; a mismatch means a
                // truncated copy, which is far worse to discover after the installer runs.
                if (long.TryParse(lastText, out var landed) && landed != expected)
                    throw new IOException($"{item.Rel} copied short: {landed:n0} of {expected:n0} bytes arrived.");
            }
            log.Add(src.IsDir
                ? $"Copied folder {src.Top}: {src.Items.Count} file(s) in {src.Dirs.Count} folder(s), {Mb(src.Items.Sum(i => i.Size))} in {srcWatch.Elapsed.TotalSeconds:0.0}s over WinRM, sizes verified."
                : $"Copied {src.Top}: {Mb(src.Items[0].Size)} in {srcWatch.Elapsed.TotalSeconds:0.0}s over WinRM ({ChunkBytes / 1024} KB chunks), size verified.");
        }
        log.Add($"{plan.Summary} now in {destination} on {computer}.");
    }

    private static string Mb(long bytes) => $"{bytes / 1024d / 1024d:0.##} MB";

    // ---- run ---------------------------------------------------------------------------------------

    /// <summary>
    /// Runs a command on the target with the copy destination as its working directory.
    /// The result says which command ran, what it printed and what it exited with; the outcome
    /// is only OK when the exit code is one the caller accepts (0 and 3010 unless told otherwise).
    /// Summary is "restart required" when the code was one that asks for a restart.
    /// </summary>
    public async Task<RemoteOutcome> RunCommandAsync(string computer, string destination, string command,
                                                     int timeoutSeconds, IReadOnlyList<int>? successCodes,
                                                     CancellationToken ct)
    {
        return await Task.Run(() =>
        {
            Runspace? rs = null;
            try
            {
                ct.ThrowIfCancellationRequested();
                rs = _ps.OpenRunspace(computer);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(30, timeoutSeconds)));
                try
                {
                    var run = PowerShellService.RunInRunspace(rs, computer, RemoteScripts.RunPushed,
                                                              new object?[] { destination, command }, timeout.Token);
                    return Judge(run, command, successCodes);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return new RemoteOutcome(computer, "Timed out",
                        $"Command: {command}{Environment.NewLine}Still running after {timeoutSeconds}s; stopped waiting. " +
                        "The process on the target may well still be going.");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { return RemoteOutcome.NotReached(computer, CimInventoryService.Clean(ex)); }
            finally { rs?.Dispose(); }
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Turns the script's raw answer into the outcome the operator sees: adds the
    /// command and a plain-English exit code, and downgrades an OK whose exit code is not one
    /// the caller accepts.</summary>
    private static RemoteOutcome Judge(RemoteOutcome run, string command, IReadOnlyList<int>? successCodes)
    {
        var lines = new List<string> { $"Command: {command}" };
        if (!string.IsNullOrWhiteSpace(run.Text)) lines.Add(run.Text);

        var result = run.Result;
        string? summary = null;
        if (run.ExitCode is { } code)
        {
            var meaning = ExitCodes.Describe(code);
            lines.Add($"Exit code: {code}{(meaning.Length > 0 ? " — " + meaning : "")}");
            if (ExitCodes.NeedsRestart(code)) summary = "restart required";
            if (result == "OK" && !ExitCodes.IsSuccess(code, successCodes))
            {
                result = "Failed";
                lines.Add($"Exit code {code} is not one this step accepts ({string.Join(", ", successCodes ?? ExitCodes.DefaultSuccess)}).");
            }
        }
        else if (run.IsOk)
        {
            lines.Add("Exit code: none reported (the command did not run a program that sets one).");
        }
        return run with { Result = result, Text = string.Join(Environment.NewLine, lines), Summary = summary };
    }

    // ---- cleanup -----------------------------------------------------------------------------------

    public Task<RemoteOutcome> DeleteAsync(string computer, string destination, string[] names, CancellationToken ct) =>
        _ps.RunAsync(computer, RemoteScripts.RemovePushed, new object?[] { destination, names }, ct);
}

public sealed record CopyItem(string Local, string Rel, long Size);

/// <summary>One thing the operator picked: a file, or a folder taken whole. Top is its name in the
/// destination; Rel paths in Items and Dirs are relative to the destination folder.</summary>
public sealed record CopySource(string Top, bool IsDir, List<string> Dirs, List<CopyItem> Items);

public sealed record CopyPlan(List<CopySource> Sources)
{
    public int FileCount => Sources.Sum(s => s.Items.Count);
    public long TotalBytes => Sources.Sum(s => s.Items.Sum(i => i.Size));
    public string Summary => CopySources.Describe(Sources);
}

/// <summary>
/// Turns a list of local files and folders into what actually gets copied. A folder is copied
/// whole under its own name, keeping its structure (empty subfolders included). Junctions and
/// symlinks inside a folder are skipped, so a link back up the tree cannot recurse forever.
/// </summary>
public static class CopySources
{
    private static readonly EnumerationOptions Walk = new()
    {
        RecurseSubdirectories = true,
        AttributesToSkip = FileAttributes.ReparsePoint,   // hidden and system files ARE copied
        IgnoreInaccessible = false
    };

    public static string TopLevelName(string path) => Path.GetFileName(path.TrimEnd('\\', '/'));

    public static string[] TopLevelNames(IEnumerable<string> sources) =>
        sources.Select(TopLevelName).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public static CopyPlan Expand(IEnumerable<string> sources)
    {
        var result = new List<CopySource>();
        foreach (var raw in sources)
        {
            var src = raw.TrimEnd('\\', '/');
            var top = TopLevelName(src);
            if (Directory.Exists(src))
            {
                var dirs = new List<string> { top };
                foreach (var d in Directory.EnumerateDirectories(src, "*", Walk))
                    dirs.Add(Path.Combine(top, Path.GetRelativePath(src, d)));
                var items = new List<CopyItem>();
                foreach (var f in Directory.EnumerateFiles(src, "*", Walk))
                    items.Add(new CopyItem(f, Path.Combine(top, Path.GetRelativePath(src, f)), new FileInfo(f).Length));
                result.Add(new CopySource(top, true, dirs, items));
            }
            else if (File.Exists(src))
                result.Add(new CopySource(top, false, new List<string>(), new List<CopyItem> { new(src, top, new FileInfo(src).Length) }));
            else
                throw new FileNotFoundException($"'{src}' does not exist, so it cannot be copied.");
        }
        return new CopyPlan(result);
    }

    /// <summary>Total size without materialising the plan's paths twice; a missing source counts as 0.</summary>
    public static long SizeOf(IEnumerable<string> sources)
    {
        try { return Expand(sources).TotalBytes; } catch { return 0; }
    }

    public static string Describe(IEnumerable<string> sources)
    {
        int files = 0, folders = 0;
        foreach (var s in sources)
            if (Directory.Exists(s.TrimEnd('\\', '/'))) folders++; else files++;
        return DescribeCounts(files, folders);
    }

    public static string Describe(IReadOnlyList<CopySource> sources) =>
        DescribeCounts(sources.Count(s => !s.IsDir), sources.Count(s => s.IsDir));

    private static string DescribeCounts(int files, int folders) =>
        (files, folders) switch
        {
            (_, 0) => $"{files} file(s)",
            (0, _) => $"{folders} folder(s)",
            _ => $"{files} file(s) and {folders} folder(s)"
        };
}

/// <summary>
/// An authenticated SMB session to one share, for the life of the copy.
///
/// .NET has no managed way to attach alternate credentials to a UNC path, so this is
/// WNetAddConnection2 - the same thing 'net use' does. Without it, File.Copy to an admin
/// share would silently use the logged-on identity and ignore the operator's "Run as".
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class NetConnection : IDisposable
{
    private readonly string? _remote;
    private NetConnection(string? remote) => _remote = remote;

    public static NetConnection? Open(string share, CredentialStore creds)
    {
        if (!creds.HasCredential) return null;   // logged-on identity is what we want

        var user = string.IsNullOrEmpty(creds.Domain) ? creds.UserName! : $@"{creds.Domain}\{creds.UserName}";
        var ps = creds.ToPSCredential();
        if (ps is null) return null;

        IntPtr bstr = IntPtr.Zero;
        try
        {
            bstr = Marshal.SecureStringToGlobalAllocUnicode(ps.Password);
            var password = Marshal.PtrToStringUni(bstr) ?? "";

            var nr = new NETRESOURCE { dwType = RESOURCETYPE_DISK, lpRemoteName = share };
            int rc = WNetAddConnection2(ref nr, password, user, 0);

            // Already connected with these or other credentials: Windows refuses a second
            // session to the same server. Treat it as usable rather than failing the push.
            if (rc == ERROR_SESSION_CREDENTIAL_CONFLICT || rc == ERROR_ALREADY_ASSIGNED) return new NetConnection(null);
            if (rc != 0) throw new IOException($"Could not connect to {share} (WNetAddConnection2 error {rc}).");

            return new NetConnection(share);
        }
        finally
        {
            // The password spent a few microseconds as a managed string; zero the native
            // copy immediately rather than leaving it for the GC.
            if (bstr != IntPtr.Zero) Marshal.ZeroFreeGlobalAllocUnicode(bstr);
        }
    }

    public void Dispose()
    {
        if (_remote is null) return;
        try { WNetCancelConnection2(_remote, 0, true); } catch { }
    }

    private const int RESOURCETYPE_DISK = 1;
    private const int ERROR_SESSION_CREDENTIAL_CONFLICT = 1219;
    private const int ERROR_ALREADY_ASSIGNED = 85;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NETRESOURCE
    {
        public int dwScope, dwType, dwDisplayType, dwUsage;
        public string? lpLocalName, lpRemoteName, lpComment, lpProvider;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int WNetAddConnection2(ref NETRESOURCE netResource, string? password,
                                                 string? username, int flags);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int WNetCancelConnection2(string name, int flags, bool force);
}
