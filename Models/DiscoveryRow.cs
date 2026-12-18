using FleetConsole.Services;

namespace FleetConsole.Models;

/// <summary>One host found by a discovery scan, as the results grid shows it. AddedAs is the only
/// part that changes after the scan: it names the list entry this host matches, if any.</summary>
public sealed class DiscoveryRow : ObservableObject
{
    public DiscoveryRow(DiscoveredHost h)
    {
        Ip = h.Ip;
        IpValue = System.Net.IPAddress.TryParse(h.Ip, out var ip) ? DiscoveryService.ToUInt(ip) : 0;
        Name = h.Name;
        Pinged = h.Pinged;
        Ms = h.Ms;
        Ttl = h.Ttl;
        Mac = h.Mac;
        OpenPorts = h.OpenPorts;
        (Guess, GuessWhy) = DiscoveryService.Classify(h.OpenPorts, h.Ttl);
    }

    public string Ip { get; }
    /// <summary>For sorting: a string sort puts 10.0.0.100 before 10.0.0.20.</summary>
    public uint IpValue { get; }
    /// <summary>Reverse-DNS name as returned, blank if there is none.</summary>
    public string Name { get; }
    public bool Pinged { get; }
    public int? Ms { get; }
    public int? Ttl { get; }
    public string Mac { get; }
    public List<int> OpenPorts { get; }
    public string Guess { get; }
    public string GuessWhy { get; }

    /// <summary>The first label of the DNS name, uppercase: what the list normally calls a machine.</summary>
    public string ShortName
    {
        get
        {
            if (Name.Length == 0) return "";
            var dot = Name.IndexOf('.');
            return (dot > 0 ? Name[..dot] : Name).ToUpperInvariant();
        }
    }

    public string PortsText => OpenPorts.Count == 0 ? "" : string.Join(", ", OpenPorts.Select(DiscoveryService.PortLabel));
    public string PingText => Pinged ? (Ms is { } m ? $"{m}" : "yes") : "no reply";

    private string _addedAs = "";
    public string AddedAs
    {
        get => _addedAs;
        set { if (Set(ref _addedAs, value)) { Raise(nameof(IsAdded)); Raise(nameof(AddedText)); } }
    }

    public bool IsAdded => _addedAs.Length > 0;
    public string AddedText => IsAdded ? "In list: " + _addedAs : "New";
}
