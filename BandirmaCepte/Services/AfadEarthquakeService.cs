using System.Globalization;
using System.Text.Json;
using BandirmaCepte.Models;
using Microsoft.Extensions.Caching.Memory;

namespace BandirmaCepte.Services;

public sealed class AfadEarthquakeService
{
    private const string Endpoint = "https://servisnet.afad.gov.tr/apigateway/deprem/apiv2/event/filter";
    private static readonly TimeSpan CacheDuration = TimeSpan.FromSeconds(30);
    private readonly HttpClient _httpClient;
    private readonly IMemoryCache _cache;

    public AfadEarthquakeService(HttpClient httpClient, IMemoryCache cache)
    {
        _httpClient = httpClient;
        _cache = cache;
    }

    public async Task<IReadOnlyList<Earthquake>> GetRecentAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue<IReadOnlyList<Earthquake>>("afad-bandirma-earthquakes", out var cached) && cached is not null)
            return cached;

        var startTime = DateTime.UtcNow.AddDays(-7).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
        var url = $"{Endpoint}?lat=40.35&lon=27.97&maxrad=150000&start={Uri.EscapeDataString(startTime)}&minmag=1.5&limit=20&orderby=timedesc&format=json";
        using var response = await _httpClient.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var earthquakes = new List<Earthquake>();

        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("AFAD yanıtı deprem listesi biçiminde değil.");

        foreach (var item in document.RootElement.EnumerateArray())
        {
            if (!TryReadDouble(item, "magnitude", out var magnitude) ||
                !TryReadDouble(item, "depth", out var depth) ||
                !TryReadString(item, "location", out var location) ||
                !TryReadString(item, "date", out var date) ||
                !DateTime.TryParse(date, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var occurrenceTime))
                continue;

            earthquakes.Add(new Earthquake
            {
                Magnitude = magnitude,
                Location = System.Text.RegularExpressions.Regex.Replace(
                    location, @"\s*-\s*\[\d+(?:[.,]\d+)?\s*km\]\s*", " - ",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim(),
                Depth = depth,
                OccurrenceTime = DateTime.SpecifyKind(occurrenceTime, DateTimeKind.Utc),
                Source = "AFAD"
            });
        }

        IReadOnlyList<Earthquake> result = earthquakes;
        _cache.Set("afad-bandirma-earthquakes", result, CacheDuration);
        return result;
    }

    private static bool TryReadDouble(JsonElement item, string property, out double value)
    {
        value = default;
        if (!item.TryGetProperty(property, out var element)) return false;
        if (element.ValueKind == JsonValueKind.Number) return element.TryGetDouble(out value);
        return element.ValueKind == JsonValueKind.String &&
               double.TryParse(element.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private static bool TryReadString(JsonElement item, string property, out string value)
    {
        value = string.Empty;
        if (!item.TryGetProperty(property, out var element) || element.ValueKind != JsonValueKind.String) return false;
        value = element.GetString() ?? string.Empty;
        return !string.IsNullOrWhiteSpace(value);
    }
}
