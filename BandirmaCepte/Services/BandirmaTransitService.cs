using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;

namespace BandirmaCepte.Services;

public sealed record TransitDepartureGroup(string DayType, string Direction, IReadOnlyList<string> Times);
public sealed record TransitRoute(string LineNumber, string Name, string SourceUrl, IReadOnlyList<TransitDepartureGroup> Schedules);

public sealed class BandirmaTransitService(HttpClient http, IMemoryCache cache, ILogger<BandirmaTransitService> logger)
{
    private const string IndexUrl = "https://www.bandirmaulasim.com/yolculuk/kalkis-saatleri.html";
    private const string CacheKey = "bandirma-transit-routes-v4";

    private static readonly Regex CategoryTableRegex = new(
        "(?is)<table\\b[^>]*\\bcategory\\b[^>]*>.*?</table>",
        RegexOptions.Compiled);

    private static readonly Regex TimeTokenRegex = new(
        @"\b(?<time>\d{1,2}:\d{2})\b",
        RegexOptions.Compiled);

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
                var groups = ParseSchedule(html);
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

        var sorted = results
            .OrderBy(r => int.TryParse(r.LineNumber, out var n) ? n : int.MaxValue)
            .ThenBy(r => r.LineNumber, StringComparer.Ordinal)
            .ToArray();
        cache.Set(CacheKey, sorted, TimeSpan.FromMinutes(15));
        return sorted;
    }

    private static List<(string LineNumber, string Name, string Url)> ParseRouteLinks(string html)
    {
        var categoryMatch = CategoryTableRegex.Match(html);
        var sourceHtml = categoryMatch.Success ? categoryMatch.Value : html;

        var byUrl = new Dictionary<string, (string LineNumber, string Name, string Url)>(StringComparer.OrdinalIgnoreCase);
        foreach (Match link in Regex.Matches(sourceHtml, "(?is)<a\\b([^>]*)>(.*?)</a>"))
        {
            var href = Regex.Match(link.Groups[1].Value, "(?i)href\\s*=\\s*[\\\"']([^\\\"']+)[\\\"']");
            if (!href.Success || !href.Groups[1].Value.Contains("/yolculuk/kalkis-saatleri/", StringComparison.OrdinalIgnoreCase)) continue;
            var url = new Uri(new Uri(IndexUrl), WebUtility.HtmlDecode(href.Groups[1].Value)).ToString();
            var name = CleanText(link.Groups[2].Value);
            var numberMatch = Regex.Match(name, "^(\\d+)\\s*[-–]");
            if (!numberMatch.Success || string.IsNullOrWhiteSpace(name)) continue;
            var routeName = name[numberMatch.Length..].Trim();
            if (string.IsNullOrWhiteSpace(routeName)) continue;
            if (routeName.Contains("AKSAKAL", StringComparison.OrdinalIgnoreCase) ||
                routeName.Contains("KÜLEFLİ", StringComparison.OrdinalIgnoreCase)) continue;
            byUrl[url] = (numberMatch.Groups[1].Value, routeName, url);
        }
        return byUrl.Values.ToList();
    }

    private static List<TransitDepartureGroup> ParseSchedule(string html)
    {
        foreach (Match table in Regex.Matches(html, "(?is)<table\\b.*?</table>"))
        {
            if (!TimeTokenRegex.IsMatch(table.Value)) continue;

            var grid = BuildTableGrid(table.Value);
            if (grid.Count < 2) continue;

            var dayRowIndex = grid.FindIndex(row => row.Any(IsDayType));
            if (dayRowIndex >= 0)
            {
                var groups = ParseWithDayRow(grid, dayRowIndex);
                if (groups.Count > 0) return groups;
            }
            else
            {
                var groups = ParseWithoutDayRow(grid);
                if (groups.Count > 0) return groups;
            }
        }
        return [];
    }

    private static List<TransitDepartureGroup> ParseWithDayRow(List<List<string>> grid, int dayRowIndex)
    {
        var dayColumns = new List<string>();
        foreach (var cell in grid[dayRowIndex])
        {
            if (!IsDayType(cell))
            {
                if (dayColumns.Count > 0) break;
                continue;
            }
            dayColumns.Add(NormalizeDayType(cell));
        }

        if (dayColumns.Count == 0) return [];

        var colCount = dayColumns.Count;
        var directionColumns = Enumerable.Repeat("Kalkış", colCount).ToArray();
        var dataStartIndex = dayRowIndex + 1;

        if (dataStartIndex < grid.Count)
        {
            var nextRow = grid[dataStartIndex];
            var nextSlice = nextRow.Take(colCount).ToArray();
            if (nextSlice.Length == colCount &&
                nextSlice.Any(c => !string.IsNullOrWhiteSpace(c)) &&
                nextSlice.All(c => !HasTime(c)))
            {
                for (var i = 0; i < colCount; i++)
                {
                    if (!string.IsNullOrWhiteSpace(nextSlice[i]))
                        directionColumns[i] = nextSlice[i];
                }
                dataStartIndex++;
            }
        }

        return CollectTimes(grid, dataStartIndex, dayColumns, directionColumns);
    }

    private static List<TransitDepartureGroup> ParseWithoutDayRow(List<List<string>> grid)
    {
        var firstTimeRowIndex = grid.FindIndex(row => row.Any(HasTime));
        if (firstTimeRowIndex < 0) return [];

        var colCount = grid[firstTimeRowIndex].Count(c => HasTime(c));
        if (colCount == 0) colCount = grid[firstTimeRowIndex].Count;
        if (colCount == 0) return [];

        var directionColumns = Enumerable.Repeat("Kalkış", colCount).ToArray();
        var headerIndex = firstTimeRowIndex - 1;
        if (headerIndex >= 0)
        {
            var headerSlice = grid[headerIndex].Take(colCount).ToArray();
            if (headerSlice.Length == colCount &&
                headerSlice.Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1 &&
                headerSlice.All(c => !HasTime(c)))
            {
                for (var i = 0; i < colCount; i++)
                {
                    if (!string.IsNullOrWhiteSpace(headerSlice[i]))
                        directionColumns[i] = headerSlice[i];
                }
            }
        }

        var dayColumns = Enumerable.Repeat("Tüm Günler", colCount).ToList();
        return CollectTimes(grid, firstTimeRowIndex, dayColumns, directionColumns);
    }

    private static List<TransitDepartureGroup> CollectTimes(
        List<List<string>> grid,
        int startRowIndex,
        IReadOnlyList<string> dayColumns,
        IReadOnlyList<string> directionColumns)
    {
        var colCount = dayColumns.Count;
        var timesByColumn = Enumerable.Range(0, colCount).Select(_ => new List<string>()).ToArray();

        for (var rowIndex = startRowIndex; rowIndex < grid.Count; rowIndex++)
        {
            var row = grid[rowIndex];
            for (var col = 0; col < colCount && col < row.Count; col++)
            {
                var cell = row[col];
                if (string.IsNullOrWhiteSpace(cell) || cell.Length > 24) continue;
                var match = TimeTokenRegex.Match(cell);
                if (match.Success)
                    timesByColumn[col].Add(match.Groups["time"].Value);
            }
        }

        var groups = new List<TransitDepartureGroup>();
        for (var i = 0; i < colCount; i++)
        {
            if (timesByColumn[i].Count > 0)
                groups.Add(new TransitDepartureGroup(dayColumns[i], directionColumns[i], timesByColumn[i]));
        }
        return groups;
    }

    private static List<List<string>> BuildTableGrid(string tableHtml)
    {
        var rowMatches = Regex.Matches(tableHtml, "(?is)<tr\\b.*?</tr>");
        var grid = new List<List<string>>(rowMatches.Count);
        var occupied = new Dictionary<(int Row, int Col), string>();

        for (var r = 0; r < rowMatches.Count; r++)
        {
            var row = new List<string>();
            var c = 0;

            void FillOccupied()
            {
                while (occupied.TryGetValue((r, c), out var val))
                {
                    row.Add(val);
                    c++;
                }
            }

            foreach (Match cell in Regex.Matches(rowMatches[r].Value, "(?is)<(?:td|th)\\b([^>]*)>(.*?)</(?:td|th)>"))
            {
                FillOccupied();

                var attrs = cell.Groups[1].Value;
                var text = CleanText(cell.Groups[2].Value);
                var colspan = ParseSpan(attrs, "colspan", 24);
                var rowspan = ParseSpan(attrs, "rowspan", 100);

                for (var dc = 0; dc < colspan; dc++)
                {
                    row.Add(text);
                    for (var dr = 1; dr < rowspan; dr++)
                    {
                        occupied[(r + dr, c + dc)] = dr == 0 ? text : string.Empty;
                    }
                }
                c += colspan;
            }

            FillOccupied();
            grid.Add(row);
        }

        return grid;
    }

    private static int ParseSpan(string attrs, string attrName, int max)
    {
        var match = Regex.Match(attrs, $"(?i){attrName}\\s*=\\s*[\\\"']?(\\d+)");
        return match.Success && int.TryParse(match.Groups[1].Value, out var count)
            ? Math.Clamp(count, 1, max)
            : 1;
    }

    private static string CleanText(string value) =>
        Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(value, "(?is)<[^>]+>", " ")), "\\s+", " ").Trim();

    private static bool HasTime(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 24 && TimeTokenRegex.IsMatch(value);

    private static bool IsDayType(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        return Regex.IsMatch(value, @"(?i)\b(HAFTA|CUMARTESİ|PAZAR|PAZARTESİ|SALI|ÇARŞAMBA|PERŞEMBE|CUMA)\b");
    }

    private static string NormalizeDayType(string value)
    {
        var labels = new List<string>();
        if (Regex.IsMatch(value, @"(?i)HAFTA\s*SONU"))
        {
            labels.Add("Hafta sonu");
        }
        else if (Regex.IsMatch(value, @"(?i)HAFTA\s*İÇİ|(?<!\p{L})HAFTA(?!\s*SONU)"))
        {
            labels.Add("Hafta içi");
        }

        if (Regex.IsMatch(value, @"(?i)PAZARTESİ")) labels.Add("Pazartesi");
        if (Regex.IsMatch(value, @"(?i)\bSALI\b")) labels.Add("Salı");
        if (Regex.IsMatch(value, @"(?i)ÇARŞAMBA")) labels.Add("Çarşamba");
        if (Regex.IsMatch(value, @"(?i)PERŞEMBE")) labels.Add("Perşembe");
        if (Regex.IsMatch(value, @"(?i)\bCUMA\b")) labels.Add("Cuma");
        if (Regex.IsMatch(value, @"(?i)CUMARTESİ")) labels.Add("Cumartesi");
        if (Regex.IsMatch(value, @"(?i)\bPAZAR\b")) labels.Add("Pazar");

        return labels.Count > 0 ? string.Join(" / ", labels) : value;
    }
}
