namespace FleetConsole.Models;

/// <summary>
/// What is known about one machine's warranty, keyed by its service tag (Dell) or serial (any
/// other vendor, hand-entered only). Found is false when Dell flagged the tag invalid or left it
/// out of its answer, which is different from never having asked (a null FleetTarget.Warranty).
/// Null dates mean the source did not supply one.
/// </summary>
public sealed record WarrantyInfo(
    string ServiceTag,
    bool Found,
    DateTime? ShipDate,
    DateTime? End,
    string ServiceLevel,
    string Product,
    DateTime LookedUp,
    string Source = WarrantySource.DellApi)
{
    public bool IsManual => Source == WarrantySource.Manual;
}

/// <summary>
/// Where a warranty record came from. Hand-entered records are the fallback while the API is
/// unavailable: a lookup that gets real dates from Dell replaces one, and one is always "due"
/// for a full scan's re-check so it gets replaced as soon as a key works.
/// </summary>
public static class WarrantySource
{
    public const string DellApi = "Dell API";
    public const string Manual = "Entered by hand";
}
