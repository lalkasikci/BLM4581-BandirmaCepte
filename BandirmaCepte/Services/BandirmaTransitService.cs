using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;

namespace BandirmaCepte.Services;

public sealed record TransitDepartureGroup(string DayType, string Direction, IReadOnlyList<string> Times);
public sealed record TransitRoute(string LineNumber, string Name, string SourceUrl, IReadOnlyList<TransitDepartureGroup> Schedules);

public sealed class BandirmaTransitService(HttpClient http, IMemoryCache cache, ILogger<BandirmaTransitService> logger)
{
    private const string IndexUrl = "https://www.bandirmaulasim.com/yolculuk/kalkis-saatleri.html";
    private const string CacheKey = "bandirma-transit-routes-v2";

    public async Task<IReadOnlyList<TransitRoute>> GetRoutesAsync(CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(CacheKey, out IReadOnlyList<TransitRoute>? cached) && cached is not null)
            return cached;

        var indexHtml = await http.GetStringAsync(IndexUrl, cancellationToken);
        var routes = ParseRouteLinks(indexHtml);
        if (routes.Count == 0)
            throw new InvalidOperationException("Bandırma Ulaşım sitesinde kalkış saati hat bağlantısı bulunamadı.");

        var results = new List<TransitRoute>();
        using var gate = new SemaphoreSlim(4);
        var tasks = routes.Select(async route =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var html = await http.GetStringAsync(route.Url, cancellationToken);
                var groups = ParseSchedule(html)
                    .Where(group => !group.Direction.Contains("AKSAKAL", StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (groups.Count == 0)
                    throw new InvalidOperationException("Sefer tablosu bulunamadı.");
                lock (results) results.Add(new TransitRoute(route.LineNumber, route.Name, route.Url, groups));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
            {
                logger.LogWarning(ex, "Bandırma Ulaşım hattı okunamadı: {RouteUrl}", route.Url);
            }
            finally { gate.Release(); }
        });

        await Task.WhenAll(tasks);
        if (results.Count == 0)
            throw new HttpRequestException("Bandırma Ulaşım sitesinden hiçbir hat tarifesi okunamadı.");

        var sorted = results.OrderBy(r => int.TryParse(r.LineNumber, out var n) ? n : int.MaxValue).ThenBy(r => r.LineNumber).ToArray();
        cache.Set(CacheKey, sorted, TimeSpan.FromMinutes(15));
        return sorted;
    }

    private static List<(string LineNumber, string Name, string Url)> ParseRouteLinks(string html)
    {
        var byUrl = new Dictionary<string, (string LineNumber, string Name, string Url)>(StringComparer.OrdinalIgnoreCase);
        foreach (Match link in Regex.Matches(html, "(?is)<a\\b([^>]*)>(.*?)</a>"))
        {
            var href = Regex.Match(link.Groups[1].Value, "(?i)href\\s*=\\s*[\\\"']([^\\\"']+)[\\\"']");
            if (!href.Success || !href.Groups[1].Value.Contains("/yolculuk/kalkis-saatleri/", StringComparison.OrdinalIgnoreCase)) continue;
            var url = new Uri(new Uri(IndexUrl), WebUtility.HtmlDecode(href.Groups[1].Value)).ToString();
            var name = CleanText(link.Groups[2].Value);
            var numberMatch = Regex.Match(name, "^(\\d+)\\s*[-–]");
            if (!numberMatch.Success || string.IsNullOrWhiteSpace(name)) continue;
            var routeName = name[(numberMatch.Length)..].Trim();
            if (routeName.Contains("AKSAKAL", StringComparison.OrdinalIgnoreCase)) continue;
            byUrl[url] = (numberMatch.Groups[1].Value, routeName, url);
        }
        return byUrl.Values.ToList();
    }

    private static List<TransitDepartureGroup> ParseSchedule(string html)
    {
        foreach (Match table in Regex.Matches(html, "(?is)<table\\b.*?</table>"))
        {
            if (!Regex.IsMatch(table.Value, "(?i)HAFTA|CUMARTESİ|PAZAR") || !Regex.IsMatch(table.Value, "\\b\\d{1,2}:\\d{2}\\b")) continue;
            var rows = Regex.Matches(table.Value, "(?is)<tr\\b.*?</tr>").Select(m => ParseCells(m.Value)).ToList();
            var dayRowIndex = rows.FindIndex(row => row.Any(c => IsDayType(c.Text)));
            if (dayRowIndex < 0) continue;

            var dayColumns = new List<string>();
            foreach (var cell in rows[dayRowIndex])
                if (IsDayType(cell.Text))
                    for (var i = 0; i < cell.Colspan; i++) dayColumns.Add(NormalizeDayType(cell.Text));
            if (dayColumns.Count == 0) continue;

            var directionColumns = Enumerable.Range(0, dayColumns.Count).Select(i => $"Yön {i + 1}").ToArray();
            var directionRowIndex = dayRowIndex + 1;
            if (directionRowIndex < rows.Count && rows[directionRowIndex].Count == dayColumns.Count && rows[directionRowIndex].All(c => !IsTime(c.Text)))
                directionColumns = rows[directionRowIndex].Select(c => c.Text).ToArray();

            var timesByColumn = Enumerable.Range(0, dayColumns.Count).Select(_ => new List<string>()).ToArray();
            for (var rowIndex = directionRowIndex + (directionColumns[0].StartsWith("Yön ", StringComparison.Ordinal) ? 0 : 1); rowIndex < rows.Count; rowIndex++)
            {
                var cells = rows[rowIndex];
                if (cells.Count != dayColumns.Count) continue;
                for (var i = 0; i < cells.Count; i++)
                    if (IsTime(cells[i].Text)) timesByColumn[i].Add(cells[i].Text);
            }

            var groups = new List<TransitDepartureGroup>();
            for (var i = 0; i < dayColumns.Count; i++)
                if (timesByColumn[i].Count > 0) groups.Add(new TransitDepartureGroup(dayColumns[i], directionColumns[i], timesByColumn[i]));
            if (groups.Count > 0) return groups;
        }
        return [];
    }

    private static List<(string Text, int Colspan)> ParseCells(string row)
    {
        return Regex.Matches(row, "(?is)<(?:td|th)\\b([^>]*)>(.*?)</(?:td|th)>")
            .Select(match =>
            {
                var colspan = Regex.Match(match.Groups[1].Value, "(?i)colspan\\s*=\\s*[\\\"']?(\\d+)");
                return (CleanText(match.Groups[2].Value), colspan.Success && int.TryParse(colspan.Groups[1].Value, out var count) ? Math.Clamp(count, 1, 24) : 1);
            }).ToList();
    }

    private static string CleanText(string value) => Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(value, "(?is)<[^>]+>", " ")), "\\s+", " ").Trim();
    private static bool IsTime(string value) => Regex.IsMatch(value, "^\\d{1,2}:\\d{2}$");
    private static bool IsDayType(string value) => value.Contains("HAFTA", StringComparison.OrdinalIgnoreCase) || value.Contains("CUMARTESİ", StringComparison.OrdinalIgnoreCase) || value.Contains("PAZAR", StringComparison.OrdinalIgnoreCase);
    private static string NormalizeDayType(string value) => value.Contains("HAFTA", StringComparison.OrdinalIgnoreCase) ? "Hafta içi" : value.Contains("CUMARTESİ", StringComparison.OrdinalIgnoreCase) ? "Cumartesi" : "Pazar";
}
