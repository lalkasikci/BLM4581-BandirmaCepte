using System.Globalization;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace BandirmaCepte.Services;

public sealed record CurrentWeather(
    double Temperature, double FeelsLike, int Humidity, double WindSpeed,
    double Precipitation, int WeatherCode, bool IsDay, DateTime ObservedAtUtc, string Condition);
public sealed record DailyWeatherForecast(
    DateOnly Date, double MinTemperature, double MaxTemperature, int WeatherCode, string Condition);

public sealed class WeatherServiceException(string message, int statusCode = 503) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

public sealed class WeatherService
{
    private const string Endpoint = "https://api.openweathermap.org/data/2.5/weather";
    private const string ForecastEndpoint = "https://api.openweathermap.org/data/2.5/forecast";
    private readonly HttpClient _httpClient;
    private readonly IMemoryCache _cache;
    private readonly IConfiguration _configuration;

    public WeatherService(HttpClient httpClient, IMemoryCache cache, IConfiguration configuration)
    {
        _httpClient = httpClient;
        _cache = cache;
        _configuration = configuration;
    }

    public async Task<CurrentWeather> GetCurrentAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue<CurrentWeather>("bandirma-current-weather", out var cached) && cached is not null)
            return cached;

        var apiKey = _configuration["OpenWeather:ApiKey"];
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new WeatherServiceException("OpenWeather API anahtarı ayarlanmamış. Proje klasöründeki .env dosyasına OpenWeather__ApiKey değerini ekleyin.");

        var url = $"{Endpoint}?lat=40.3522&lon=27.9767&appid={Uri.EscapeDataString(apiKey)}&units=metric&lang=tr";
        using var response = await _httpClient.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var message = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "OpenWeather API anahtarı geçersiz veya henüz etkinleşmemiş. Anahtarı kontrol edin.",
                HttpStatusCode.NotFound => "OpenWeather Bandırma için hava durumu kaydı bulamadı.",
                (HttpStatusCode)429 => "OpenWeather istek sınırına ulaşıldı. Biraz sonra yeniden deneyin.",
                _ when (int)response.StatusCode >= 500 => "OpenWeather servisi geçici olarak yanıt vermiyor. Biraz sonra yeniden deneyin.",
                _ => $"OpenWeather isteği başarısız oldu (HTTP {(int)response.StatusCode})."
            };
            throw new WeatherServiceException(message, (int)response.StatusCode >= 500 ? 503 : 502);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;
        var main = root.GetProperty("main");
        var weatherDetails = root.GetProperty("weather")[0];
        var code = weatherDetails.GetProperty("id").GetInt32();
        var description = weatherDetails.GetProperty("description").GetString() ?? "Hava durumu bilgisi";
        var observedAt = DateTimeOffset.FromUnixTimeSeconds(root.GetProperty("dt").GetInt64()).UtcDateTime;
        var precipitation = root.TryGetProperty("rain", out var rain) && rain.TryGetProperty("1h", out var rainLastHour)
            ? rainLastHour.GetDouble()
            : 0;

        var weather = new CurrentWeather(
            main.GetProperty("temp").GetDouble(),
            main.GetProperty("feels_like").GetDouble(),
            main.GetProperty("humidity").GetInt32(),
            root.GetProperty("wind").GetProperty("speed").GetDouble() * 3.6,
            precipitation,
            code,
            weatherDetails.GetProperty("icon").GetString()?.EndsWith('d') == true,
            observedAt,
            CultureInfo.GetCultureInfo("tr-TR").TextInfo.ToTitleCase(description));

        _cache.Set("bandirma-current-weather", weather, TimeSpan.FromMinutes(10));
        return weather;
    }

    public async Task<IReadOnlyList<DailyWeatherForecast>> GetForecastAsync(CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue<IReadOnlyList<DailyWeatherForecast>>("bandirma-five-day-weather", out var cached) && cached is not null)
            return cached;

        var apiKey = _configuration["OpenWeather:ApiKey"];
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new WeatherServiceException("OpenWeather API anahtarı ayarlanmamış. Proje klasöründeki .env dosyasına OpenWeather__ApiKey değerini ekleyin.");

        var url = $"{ForecastEndpoint}?lat=40.3522&lon=27.9767&appid={Uri.EscapeDataString(apiKey)}&units=metric&lang=tr";
        using var response = await _httpClient.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var message = response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "OpenWeather API anahtarı geçersiz veya henüz etkinleşmemiş. Anahtarı kontrol edin.",
                (HttpStatusCode)429 => "OpenWeather istek sınırına ulaşıldı. Biraz sonra yeniden deneyin.",
                _ when (int)response.StatusCode >= 500 => "OpenWeather tahmin servisi geçici olarak yanıt vermiyor. Biraz sonra yeniden deneyin.",
                _ => $"OpenWeather tahmin isteği başarısız oldu (HTTP {(int)response.StatusCode})."
            };
            throw new WeatherServiceException(message, (int)response.StatusCode >= 500 ? 503 : 502);
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        var root = document.RootElement;
        var offset = root.TryGetProperty("city", out var city) && city.TryGetProperty("timezone", out var timezone)
            ? TimeSpan.FromSeconds(timezone.GetInt32())
            : TimeSpan.Zero;
        var grouped = new Dictionary<DateOnly, List<(DateTime LocalTime, double Min, double Max, int Code, string Condition)>>();

        foreach (var item in root.GetProperty("list").EnumerateArray())
        {
            var utc = DateTimeOffset.FromUnixTimeSeconds(item.GetProperty("dt").GetInt64());
            var local = utc.ToOffset(offset).DateTime;
            var date = DateOnly.FromDateTime(local);
            var main = item.GetProperty("main");
            var weatherItem = item.GetProperty("weather")[0];
            var forecast = (
                local,
                main.GetProperty("temp_min").GetDouble(),
                main.GetProperty("temp_max").GetDouble(),
                weatherItem.GetProperty("id").GetInt32(),
                CultureInfo.GetCultureInfo("tr-TR").TextInfo.ToTitleCase(weatherItem.GetProperty("description").GetString() ?? "Hava durumu bilgisi"));
            if (!grouped.TryGetValue(date, out var entries)) grouped[date] = entries = [];
            entries.Add(forecast);
        }

        var today = DateOnly.FromDateTime(DateTime.UtcNow + offset);
        var days = grouped.OrderBy(pair => pair.Key).Where(pair => pair.Key >= today).Take(5).Select(pair =>
        {
            var representative = pair.Value.OrderBy(entry => Math.Abs(entry.LocalTime.Hour - 12)).First();
            return new DailyWeatherForecast(
                pair.Key,
                pair.Value.Min(entry => entry.Min),
                pair.Value.Max(entry => entry.Max),
                representative.Code,
                representative.Condition);
        }).ToArray();

        if (days.Length == 0)
            throw new WeatherServiceException("OpenWeather Bandırma için 5 günlük tahmin verisi döndürmedi.", 502);

        _cache.Set("bandirma-five-day-weather", days, TimeSpan.FromHours(3));
        return days;
    }
}
