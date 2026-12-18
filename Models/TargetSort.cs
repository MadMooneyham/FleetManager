using System.Collections;
using System.ComponentModel;
using System.Reflection;

namespace FleetConsole.Models;

/// <summary>
/// The main list's ordering: by group first (so a sort never scatters the group headers), then by
/// the chosen column's real value, then by name as a tie-break.
///
/// The DataGrid's own sorting was not good enough for this list: it sorted on the displayed text
/// (so "10d" came before "2d", build 26100.946 after 26100.4061, IP .10 before .9), replaced the
/// group ordering with its own, and put machines with no value at the top of an ascending sort.
/// Columns now name a sortable property (ColumnDef.SortPath); blanks always go last, whichever
/// way the column is sorted; and text compares naturally, so PC2 comes before PC10.
/// </summary>
public sealed class TargetComparer : IComparer
{
    private readonly PropertyInfo? _key;
    private readonly bool _descending;

    public TargetComparer(string? keyProperty, ListSortDirection direction)
    {
        _key = keyProperty is null ? null : typeof(FleetTarget).GetProperty(keyProperty);
        _descending = direction == ListSortDirection.Descending;
    }

    public string? KeyProperty => _key?.Name;

    public int Compare(object? x, object? y)
    {
        if (x is not FleetTarget a || y is not FleetTarget b) return 0;

        int g = Natural(a.GroupOrUngrouped, b.GroupOrUngrouped);
        if (g != 0) return g;

        if (_key is not null && _key.Name != nameof(FleetTarget.Name))
        {
            var va = Blank(_key.GetValue(a));
            var vb = Blank(_key.GetValue(b));
            // Blanks last in both directions: "no value" is never the largest or the smallest uptime.
            if (va is null && vb is not null) return 1;
            if (vb is null && va is not null) return -1;
            if (va is not null && vb is not null)
            {
                int c = va is string sa && vb is string sb ? Natural(sa, sb)
                      : va is IComparable ca && va.GetType() == vb.GetType() ? ca.CompareTo(vb)
                      : Natural(va.ToString() ?? "", vb.ToString() ?? "");
                if (c != 0) return _descending ? -c : c;
            }
        }

        int n = Natural(a.Name, b.Name);
        return _key?.Name == nameof(FleetTarget.Name) && _descending ? -n : n;
    }

    private static object? Blank(object? v) => v is string { Length: 0 } ? null : v;

    /// <summary>Case-insensitive, with runs of digits compared as numbers: PC2 &lt; PC10.</summary>
    public static int Natural(string? x, string? y)
    {
        x ??= ""; y ??= "";
        int i = 0, j = 0;
        while (i < x.Length && j < y.Length)
        {
            if (char.IsDigit(x[i]) && char.IsDigit(y[j]))
            {
                int si = i, sj = j;
                while (i < x.Length && char.IsDigit(x[i])) i++;
                while (j < y.Length && char.IsDigit(y[j])) j++;
                var dx = x[si..i].TrimStart('0');
                var dy = y[sj..j].TrimStart('0');
                if (dx.Length != dy.Length) return dx.Length.CompareTo(dy.Length);
                int d = string.CompareOrdinal(dx, dy);
                if (d != 0) return d;
                continue;
            }
            int c = char.ToUpperInvariant(x[i]).CompareTo(char.ToUpperInvariant(y[j]));
            if (c != 0) return c;
            i++; j++;
        }
        return (x.Length - i).CompareTo(y.Length - j);
    }
}
