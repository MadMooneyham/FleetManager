using System.Runtime.Versioning;
using FleetConsole.Services;

namespace FleetConsole.ViewModels;

/// <summary>One checkbox in the column chooser.</summary>
public sealed class ColumnChoice : Models.ObservableObject
{
    public ColumnChoice(ColumnDef def, bool visible, Action<ColumnChoice> onChanged)
    {
        Def = def;
        _visible = visible;
        _onChanged = onChanged;
    }

    private readonly Action<ColumnChoice> _onChanged;
    public ColumnDef Def { get; }

    public string Key => Def.Key;
    public string Header => Def.Header;
    public string? ToolTip => Def.ToolTip;

    private bool _visible;
    public bool IsVisible
    {
        get => _visible;
        set { if (Set(ref _visible, value)) _onChanged(this); }
    }

    /// <summary>
    /// Updates the checkbox without running the toggle handler. Applying a preset sets the
    /// whole list at once; routing each box through the handler would rewrite the list
    /// item by item and fight the preset it is meant to be applying.
    /// </summary>
    public void SetVisibleQuietly(bool value)
    {
        if (_visible == value) return;
        _visible = value;
        Raise(nameof(IsVisible));
    }
}

[SupportedOSPlatform("windows")]
public sealed partial class MainViewModel
{
    /// <summary>Raised when the visible column set changes; the view rebuilds its columns.</summary>
    public event Action? ColumnsChanged;

    private List<string> _visibleColumns = new();
    public List<string> VisibleColumns
    {
        get => _visibleColumns;
        private set => _visibleColumns = value;
    }

    public IReadOnlyList<string> ColumnPresets { get; } =
        ColumnCatalog.Presets.Select(p => p.Name).ToList();

    private ObservableCollection<ColumnChoice>? _columnChoices;

    /// <summary>Built lazily so the catalogue and the chooser can never disagree.</summary>
    public ObservableCollection<ColumnChoice> ColumnChoices
    {
        get
        {
            if (_columnChoices is not null) return _columnChoices;
            _columnChoices = new ObservableCollection<ColumnChoice>(
                ColumnCatalog.All.Select(d => new ColumnChoice(d, _visibleColumns.Contains(d.Key, StringComparer.OrdinalIgnoreCase), OnColumnToggled)));
            return _columnChoices;
        }
    }

    private void OnColumnToggled(ColumnChoice c)
    {
        if (c.IsVisible)
        {
            if (!_visibleColumns.Contains(c.Key, StringComparer.OrdinalIgnoreCase))
            {
                // Insert at the catalogue's own position so toggling a column back on does
                // not park it at the far right, away from where the operator expects it.
                int wanted = Array.FindIndex(ColumnCatalog.All, d => d.Key == c.Key);
                int at = _visibleColumns.Count;
                for (int i = 0; i < _visibleColumns.Count; i++)
                {
                    int pos = Array.FindIndex(ColumnCatalog.All, d => d.Key.Equals(_visibleColumns[i], StringComparison.OrdinalIgnoreCase));
                    if (pos > wanted) { at = i; break; }
                }
                _visibleColumns.Insert(at, c.Key);
            }
        }
        else
        {
            // Never let the grid become a blank rectangle.
            if (_visibleColumns.Count <= 1)
            {
                c.IsVisible = true;
                Info("At least one column has to stay visible.");
                return;
            }
            _visibleColumns.RemoveAll(k => k.Equals(c.Key, StringComparison.OrdinalIgnoreCase));
        }

        PersistColumns();
    }

    public void ApplyColumnPreset(string? presetName)
    {
        var preset = ColumnCatalog.Presets.FirstOrDefault(p => p.Name == presetName);
        if (preset.Keys is null) return;

        _visibleColumns = preset.Keys.ToList();
        if (_columnChoices is not null)
            foreach (var c in _columnChoices)
                c.SetVisibleQuietly(_visibleColumns.Contains(c.Key, StringComparer.OrdinalIgnoreCase));

        PersistColumns();
        Log.Write($"Column layout set to '{presetName}'.");
    }

    private void PersistColumns()
    {
        Settings.Columns = _visibleColumns.ToList();
        SaveSettings();
        ColumnsChanged?.Invoke();
    }
}
