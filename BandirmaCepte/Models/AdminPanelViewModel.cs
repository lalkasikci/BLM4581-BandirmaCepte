namespace BandirmaCepte.Models;

public sealed class AdminPanelViewModel
{
    public IReadOnlyList<News> News { get; init; } = Array.Empty<News>();
    public IReadOnlyList<BusLine> BusLines { get; init; } = Array.Empty<BusLine>();
    public IReadOnlyList<Pharmacy> Pharmacies { get; init; } = Array.Empty<Pharmacy>();
}
