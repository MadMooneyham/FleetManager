using System.Text.RegularExpressions;

namespace FleetConsole.Models;

/// <summary>
/// Hardware age and replacement scoring. Pure functions over what inventory and the warranty
/// lookup already collected, so they are testable without a machine and cost nothing to run.
/// </summary>
public static partial class Lifecycle
{
    // ---- age estimate from the CPU ------------------------------------------------------------
    // For machines with no Dell ship date. Not the BIOS release date: Win32_BIOS.ReleaseDate is the
    // date of the firmware currently installed, so any machine that takes BIOS updates looks
    // nearly new - exactly the old machines this is meant to surface would hide. Nor the OS
    // install date, which resets with every reimage. A CPU's generation survives both.
    //
    // The year is when that generation first shipped. A machine can be built a year or two after
    // its CPU launched, so the estimate errs towards "older", and unknown CPUs get no estimate at
    // all rather than a guess.

    [GeneratedRegex(@"\bi[3579]-(\d{4,5})(?:[A-Z]\w*)?\b", RegexOptions.IgnoreCase)]
    private static partial Regex IntelCore();

    [GeneratedRegex(@"\bCore(?:\(TM\))?\s+Ultra\s+[3579]\s+(\d)\d\d[A-Z]*\b", RegexOptions.IgnoreCase)]
    private static partial Regex IntelUltra();

    [GeneratedRegex(@"\bRyzen\s+(?:Threadripper\s+)?(?:PRO\s+)?(?:\d\s+)?(?:PRO\s+)?(\d)\d{3}[A-Z]*\b", RegexOptions.IgnoreCase)]
    private static partial Regex Ryzen();

    [GeneratedRegex(@"\bRyzen\s+AI\s+(?:MAX\+?\s+)?(?:\d\s+)?(?:PRO\s+)?(?:HX\s+)?(\d)\d\d\b", RegexOptions.IgnoreCase)]
    private static partial Regex RyzenAi();

    /// <summary>Intel Core i-series generation (2nd..14th) to first-ship year.</summary>
    private static readonly Dictionary<int, int> IntelGenYear = new()
    {
        [2] = 2011, [3] = 2012, [4] = 2013, [5] = 2015, [6] = 2015, [7] = 2016, [8] = 2017,
        [9] = 2018, [10] = 2019, [11] = 2020, [12] = 2021, [13] = 2022, [14] = 2023
    };

    /// <summary>Ryzen series digit to first-ship year (desktop or mobile, whichever came first).</summary>
    private static readonly Dictionary<int, int> RyzenYear = new()
    {
        [1] = 2017, [2] = 2018, [3] = 2019, [4] = 2020, [5] = 2020, [6] = 2022, [7] = 2022, [8] = 2024, [9] = 2024
    };

    public sealed record CpuInfo(int Year, string Family, int Generation);

    /// <summary>Null for anything not recognised: Xeon, Celeron, Pentium, Atom, ARM, a blank string.</summary>
    public static CpuInfo? IdentifyCpu(string? cpu)
    {
        if (string.IsNullOrWhiteSpace(cpu)) return null;

        if (RyzenAi().Match(cpu) is { Success: true } ai && ai.Groups[1].Value == "3")
            return new CpuInfo(2024, "Ryzen AI", 3);

        if (IntelUltra().Match(cpu) is { Success: true } u)
            return int.Parse(u.Groups[1].Value) switch
            {
                1 => new CpuInfo(2023, "Core Ultra", 1),
                2 => new CpuInfo(2024, "Core Ultra", 2),
                _ => null
            };

        if (IntelCore().Match(cpu) is { Success: true } m)
        {
            var digits = m.Groups[1].Value;
            // 2nd-9th gen: one leading digit (i5-8350U). 10th gen on: two (i5-10310U), and so are
            // the four-digit mobile parts that start with 1 (i7-1065G7, i5-1135G7, i5-1245U,
            // i7-1365U) - no first-generation Core part ever had a four-digit number.
            int gen = digits.Length == 5 || digits[0] == '1' ? int.Parse(digits[..2]) : digits[0] - '0';
            return IntelGenYear.TryGetValue(gen, out var y) ? new CpuInfo(y, "Intel Core", gen) : null;
        }

        if (Ryzen().Match(cpu) is { Success: true } r)
        {
            int series = int.Parse(r.Groups[1].Value);
            return RyzenYear.TryGetValue(series, out var y) ? new CpuInfo(y, "Ryzen", series) : null;
        }
        return null;
    }

    /// <summary>Years since mid-year of the CPU's first-ship year.</summary>
    public static double? EstimatedAgeYears(string? cpu, DateTime today) =>
        IdentifyCpu(cpu) is { } c ? Math.Round(Math.Max(0, (today - new DateTime(c.Year, 7, 1)).TotalDays / 365.25), 1) : null;

    /// <summary>
    /// Windows 11's processor floor: Intel 8th gen, Ryzen 2000. A machine below it cannot be moved
    /// to a supported Windows at all, so it has to be replaced whatever else is true of it.
    /// Null means the CPU was not recognised, which is not the same as "fine".
    /// </summary>
    public static bool? BelowWindows11Floor(string? cpu) => IdentifyCpu(cpu) switch
    {
        null => null,
        { Family: "Intel Core" } c => c.Generation < 8,
        { Family: "Ryzen" } c => c.Generation < 2,
        _ => false
    };

    // ---- hand-entered warranty dates -----------------------------------------------------------

    /// <summary>
    /// A serial worth keying a hand-entered warranty on: any vendor (nothing is sent anywhere),
    /// but not a VM's, and not the placeholder strings OEMs leave in unset SMBIOS fields - those
    /// all contain spaces ("To be filled by O.E.M.", "System Serial Number", "VMware-56 4d ...").
    /// </summary>
    public static bool IsPhysicalSerial(string? model, string? serial)
    {
        if (string.IsNullOrWhiteSpace(serial) || serial.Length is < 4 or > 30 || serial.Any(char.IsWhiteSpace)) return false;
        if (serial.Trim('0', '-').Length == 0) return false;
        var m = model ?? "";
        return !(m.Contains("Virtual", StringComparison.OrdinalIgnoreCase) || m.Contains("VMware", StringComparison.OrdinalIgnoreCase)
                 || m.Contains("QEMU", StringComparison.OrdinalIgnoreCase) || m.Contains("KVM", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Typo guard for dates a person typed. Null means acceptable. Not a plausibility model, just
    /// enough to stop "2207" for "2027" or swapped columns from scoring a machine wrongly.
    /// </summary>
    public static string? CheckManualDates(DateTime? ship, DateTime? end, DateTime today)
    {
        if (ship is null && end is null) return "no dates given";
        if (ship is { } s && (s.Year < 1995 || s > today)) return $"ship date {s:yyyy-MM-dd} is not plausible";
        if (end is { } e && (e.Year < 1995 || e > today.AddYears(12))) return $"warranty end {e:yyyy-MM-dd} is not plausible";
        if (ship is { } s2 && end is { } e2 && e2 < s2) return "warranty ends before the ship date (columns swapped?)";
        return null;
    }

    private static readonly string[] IsoFormats = { "yyyy-MM-dd", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH:mm:ss", "yyyy/MM/dd" };

    /// <summary>
    /// Dates from a worksheet a person filled in, probably via Excel. ISO first (what the export
    /// writes), then this PC's own format (what Excel saves after it reformats a date), then
    /// spelled-out months as Dell's site shows them ("March 15, 2027"). A day-first/month-first
    /// mismatch is not detectable here; the import reports the dates it took for that reason.
    /// </summary>
    public static bool TryParseManualDate(string? text, out DateTime? date)
    {
        date = null;
        var s = (text ?? "").Trim();
        if (s.Length == 0) return true;   // blank is a valid "not known"
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (DateTime.TryParseExact(s, IsoFormats, inv, System.Globalization.DateTimeStyles.None, out var d)
            || DateTime.TryParse(s, System.Globalization.CultureInfo.CurrentCulture, System.Globalization.DateTimeStyles.None, out d)
            || DateTime.TryParse(s, inv, System.Globalization.DateTimeStyles.None, out d))
        {
            date = d.Date;
            return true;
        }
        return false;
    }

    // ---- replacement score -----------------------------------------------------------------------
    // Additive points, each with the reason shown beside it, so the number is never a mystery.
    // Weights favour things that cannot be fixed with a part (age, CPU floor, warranty) over things
    // that can (memory, disk). Change them here; the README table mirrors this list.

    public sealed record Score(int Points, string Why);

    public static Score? Replacement(double? ageYears, bool ageEstimated, bool? belowWin11,
                                     WarrantyInfo? warranty, DateTime today, double? ramGb, double? diskGb)
    {
        // Nothing known at all (never inventoried, no warranty answer): no score rather than a
        // reassuring zero.
        if (ageYears is null && belowWin11 is null && warranty is null && ramGb is null && diskGb is null) return null;

        int pts = 0;
        var why = new List<string>();
        void Add(int p, string reason) { pts += p; why.Add(reason); }

        string est = ageEstimated ? "~" : "";
        if (ageYears is >= 6) Add(4, $"{est}{ageYears:0.#} yr old");
        else if (ageYears is >= 5) Add(3, $"{est}{ageYears:0.#} yr old");
        else if (ageYears is >= 4) Add(1, $"{est}{ageYears:0.#} yr old");

        if (belowWin11 == true) Add(4, "CPU below Windows 11 minimum");

        if (warranty is { Found: true, End: { } end })
        {
            if (end < today) Add(2, "out of warranty");
            else if (end < today.AddDays(90)) Add(1, "warranty ends soon");
        }

        if (ramGb is < 7.5) Add(2, $"{ramGb:0.#} GB RAM");   // 8 GB reports as ~7.7-7.9 after reserved memory
        if (diskGb is < 200) Add(1, $"{diskGb:0} GB system disk");

        return new Score(pts, why.Count == 0 ? "nothing flagged" : string.Join(", ", why));
    }
}
