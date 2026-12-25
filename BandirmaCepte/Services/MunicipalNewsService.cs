using System.Net;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;

namespace BandirmaCepte.Services;

public sealed class MunicipalNewsService
{
    private const string NewsPage = "https://www.bandirma.bel.tr/haberler?page=1";
    private readonly HttpClient _httpClient;
    private readonly IMemoryCache _cache;
    private static readonly Regex ArticleLink = new(
        "<a\\b[^>]*href=[\\\"'](?<url>(?:https://www\\.bandirma\\.bel\\.tr)?/haber/[^\\\"']+)[\\\"'][^>]*>(?<body>.*?)</a>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex Tags = new("<[^>]+>", RegexOptions.Compiled);

    public MunicipalNewsService(HttpClient httpClient, IMemoryCache cache)
    {
        _httpClient = httpClient;
        _cache = cache;
    }

    public async Task<IReadOnlyList<MunicipalNewsItem>> GetLatestAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue("municipal-news", out IReadOnlyList<MunicipalNewsItem>? cached) && cached is not null)
            return cached;

        var gate = await _cache.GetOrCreateAsync("municipal-news-refresh", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1);
            return await LoadLatestAsync(cancellationToken);
        });
        if (gate is not null)
        {
            _cache.Set("municipal-news", gate, TimeSpan.FromMinutes(10));
            return gate;
        }

        return Array.Empty<MunicipalNewsItem>();
    }

    public async Task<MunicipalNewsArticle> GetArticleAsync(string url, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var articleUri) ||
            articleUri.Scheme != Uri.UriSchemeHttps ||
            !articleUri.Host.Equals("www.bandirma.bel.tr", StringComparison.OrdinalIgnoreCase) ||
            !articleUri.AbsolutePath.StartsWith("/haber/", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Geçerli bir Bandırma Belediyesi haber bağlantısı gerekli.", nameof(url));

        var cacheKey = $"municipal-news-article:{articleUri.AbsolutePath}";
        if (_cache.TryGetValue(cacheKey, out MunicipalNewsArticle? cachedArticle) && cachedArticle is not null)
            return cachedArticle;

        var html = await _httpClient.GetStringAsync(articleUri, cancellationToken);
        var titleHtml = FindClassContent(html, "news-title", "h[1-6]");
        var title = CleanNewsTitle(CleanText(titleHtml));
        if (string.IsNullOrWhiteSpace(title)) title = "Bandırma Belediyesi Haberi";

        var descriptionHtml = FindClassContent(html, "news-description", "div");
        var content = ExtractParagraphs(descriptionHtml);
        if (content.Length == 0)
        {
            var meta = Regex.Match(html, "<meta\\b[^>]*(?:name|property)=[\\\"'](?:description|og:description)[\\\"'][^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            var contentMatch = Regex.Match(meta.Value, "content=[\\\"'](?<text>[^\\\"']+)[\\\"']", RegexOptions.IgnoreCase);
            if (contentMatch.Success) content = CleanText(contentMatch.Groups["text"].Value);
        }
        if (content.Length > 20000) content = content[..20000];
        if (string.IsNullOrWhiteSpace(content))
            throw new InvalidDataException("Belediye haber sayfasında haber metni bulunamadı.");
        var article = new MunicipalNewsArticle(title, content, articleUri.ToString());
        _cache.Set(cacheKey, article, TimeSpan.FromMinutes(10));
        return article;
    }

    private async Task<IReadOnlyList<MunicipalNewsItem>> LoadLatestAsync(CancellationToken cancellationToken)
    {
        using var response = await _httpClient.GetAsync(NewsPage, cancellationToken);
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync(cancellationToken);
        var items = new List<MunicipalNewsItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var candidates = new List<(string Title, string Url)>();
        foreach (Match match in ArticleLink.Matches(html))
        {
            var url = WebUtility.HtmlDecode(match.Groups["url"].Value);
            var title = CleanText(match.Groups["body"].Value);
            title = Regex.Replace(title, @"\s+\d{1,2}\s+\p{L}+\s+20\d{2}.*$", "").Trim();
            if (title.Length < 8 || !seen.Add(url)) continue;

            var articleUrl = url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? url
                : $"https://www.bandirma.bel.tr{url}";
            candidates.Add((title, articleUrl));
            if (candidates.Count == 20) break;
        }

        for (var index = 0; index < candidates.Count; index++)
            items.Add(new MunicipalNewsItem(
                CleanNewsTitle(candidates[index].Title), "Bandırma Belediyesi", candidates[index].Url,
                null, null));

        return items;
    }

    private static string CleanText(string value) =>
        WebUtility.HtmlDecode(Tags.Replace(value, " ")) is string text
            ? Regex.Replace(text, @"\s+", " ").Trim()
            : string.Empty;

    private static string ExtractParagraphs(string html)
    {
        var paragraphs = ExtractParagraphTexts(html);
        if (paragraphs.Length > 0)
            return string.Join(Environment.NewLine + Environment.NewLine, paragraphs);

        if (string.IsNullOrWhiteSpace(html))
            return string.Empty;

        var normalized = Regex.Replace(html, "<br\\s*/?>", "\n", RegexOptions.IgnoreCase);
        normalized = WebUtility.HtmlDecode(Tags.Replace(normalized, " "));
        var blocks = Regex.Split(normalized, @"\r?\n\s*\r?\n")
            .Select(block => Regex.Replace(block, @"\s+", " ").Trim())
            .Where(block => block.Length > 0)
            .ToArray();

        return string.Join(Environment.NewLine + Environment.NewLine, blocks);
    }

    private static string[] ExtractParagraphTexts(string html) =>
        Regex.Matches(html, "<p\\b[^>]*>(?<text>.*?)</p>", RegexOptions.IgnoreCase | RegexOptions.Singleline)
            .Select(match => CleanText(match.Groups["text"].Value))
            .Where(text => text.Length > 0)
            .ToArray();

    private static string CleanNewsTitle(string title) => Regex.Replace(title.Trim(), @"\.v$", "", RegexOptions.IgnoreCase).Trim();

    private static string FindClassContent(string html, string className, string tagPattern)
    {
        var pattern = $"<(?<tag>{tagPattern})\\b(?=[^>]*\\bclass=[\\\"'][^\\\"']*\\b{Regex.Escape(className)}\\b[^\\\"']*[\\\"'])[^>]*>(?<body>.*?)</\\k<tag>>";
        var match = Regex.Match(html, pattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return match.Success ? match.Groups["body"].Value : string.Empty;
    }
}

public sealed record MunicipalNewsItem(string Title, string Source, string Url, string? Summary, string? Content = null);
public sealed record MunicipalNewsArticle(string Title, string Content, string Url);
