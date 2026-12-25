using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;

namespace BandirmaCepte.Services;

/// <summary>
/// Scrapes and caches daily on-call pharmacy information from Bandırma Municipality.
/// </summary>
public sealed class BandirmaPharmacyService
{
    public const string SourceUrl = "https://bandirma.bel.tr/nobetci-eczane";
    private const string CacheKey = "bandirma-oncall-pharmacies";
    private const string RefreshGateKey = "bandirma-oncall-pharmacies-refresh";

    private readonly HttpClient _httpClient;
    private readonly IMemoryCache _cache;

    private static readonly Regex DutyHeadingRegex = new(
        "<h3\\b[^>]*id=[\"']duty-pharmacy-heading[\"'][^>]*>(?<heading>.*?)</h3>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex TableBodyRegex = new(
        "<table\\b[^>]*\\bpharmacy-table\\b[^>]*>.*?<tbody\\b[^>]*>(?<tbody>.*?)</tbody>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex RowRegex = new(
        "<tr\\b[^>]*>(?<row>.*?)</tr>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex NameCellRegex = new(
        "<th\\b[^>]*>(?<name>.*?)</th>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex DataCellRegex = new(
        "<td\\b[^>]*>(?<cell>.*?)</td>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex HrefRegex = new(
        "href=[\"'](?<href>[^\"']+)[\"']",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

    private static readonly Regex TagsRegex = new("<[^>]+>", RegexOptions.Compiled);

    public BandirmaPharmacyService(HttpClient httpClient, IMemoryCache cache)
    {
        _httpClient = httpClient;
        _cache = cache;
    }

    public async Task<OnCallPharmaciesResult> GetOnCallAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue(CacheKey, out OnCallPharmaciesResult? cached) && cached is not null)
            return cached;

        var result = await _cache.GetOrCreateAsync(RefreshGateKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1);
            return await LoadOnCallAsync(cancellationToken);
        });

        if (result is not null)
        {
            _cache.Set(CacheKey, result, TimeSpan.FromMinutes(15));
            return result;
        }

        throw new InvalidDataException("Nöbetçi eczane verisi alınamadı.");
    }

    private async Task<OnCallPharmaciesResult> LoadOnCallAsync(CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(SourceUrl, cancellationToken);
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync(cancellationToken);

        var headingMatch = DutyHeadingRegex.Match(html);
        var dutyPeriod = headingMatch.Success ? CleanText(headingMatch.Groups["heading"].Value) : null;
        if (string.IsNullOrWhiteSpace(dutyPeriod)) dutyPeriod = null;

        var tbodyMatch = TableBodyRegex.Match(html);
        if (!tbodyMatch.Success)
            throw new InvalidDataException("Bandırma Belediyesi nöbetçi eczane tablosu bulunamadı.");

        var tbody = tbodyMatch.Groups["tbody"].Value;
        var pharmacies = new List<OnCallPharmacyItem>();

        foreach (Match rowMatch in RowRegex.Matches(tbody))
        {
            var rowHtml = rowMatch.Groups["row"].Value;
            var nameMatch = NameCellRegex.Match(rowHtml);
            var cells = DataCellRegex.Matches(rowHtml);

            if (!nameMatch.Success || cells.Count < 2)
                continue;

            var name = CleanText(nameMatch.Groups["name"].Value);
            var address = CleanText(cells[0].Groups["cell"].Value);
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(address))
                continue;

            var phoneHtml = cells[1].Groups["cell"].Value;
            var phone = CleanText(phoneHtml);
            if (string.IsNullOrWhiteSpace(phone))
            {
                var telMatch = HrefRegex.Match(phoneHtml);
                if (telMatch.Success && telMatch.Groups["href"].Value.StartsWith("tel:", StringComparison.OrdinalIgnoreCase))
                    phone = telMatch.Groups["href"].Value[4..].Trim();
            }

            string? mapUrl = null;
            if (cells.Count >= 3)
            {
                var mapMatch = HrefRegex.Match(cells[2].Groups["cell"].Value);
                if (mapMatch.Success)
                {
                    var candidate = WebUtility.HtmlDecode(mapMatch.Groups["href"].Value).Trim();
                    if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
                        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
                    {
                        mapUrl = uri.ToString();
                    }
                }
            }

            pharmacies.Add(new OnCallPharmacyItem(
                name,
                address,
                string.IsNullOrWhiteSpace(phone) ? null : phone,
                true,
                mapUrl));
        }

        if (pharmacies.Count == 0)
            throw new InvalidDataException("Bandırma Belediyesi nöbetçi eczane listesi boş döndü.");

        return new OnCallPharmaciesResult(dutyPeriod, SourceUrl, pharmacies);
    }

    private static string CleanText(string value)
    {
        var decoded = WebUtility.HtmlDecode(TagsRegex.Replace(value, " "));
        return Regex.Replace(decoded, @"\s+", " ").Trim();
    }
}

public sealed record OnCallPharmacyItem(
    string Name,
    string Address,
    string? Phone,
    bool IsOnCall,
    string? MapUrl);

public sealed record OnCallPharmaciesResult(
    string? DutyPeriod,
    string Source,
    IReadOnlyList<OnCallPharmacyItem> Pharmacies);
