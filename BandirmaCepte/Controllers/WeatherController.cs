using System.Text.Json;
using BandirmaCepte.Services;
using Microsoft.AspNetCore.Mvc;

namespace BandirmaCepte.Controllers;

[ApiController]
[Route("api/[controller]")]
public sealed class WeatherController : ControllerBase
{
    private readonly WeatherService _weatherService;

    public WeatherController(WeatherService weatherService) => _weatherService = weatherService;

    [HttpGet("current")]
    public async Task<ActionResult<CurrentWeather>> GetCurrent(CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _weatherService.GetCurrentAsync(cancellationToken));
        }
        catch (WeatherServiceException exception)
        {
            return StatusCode(exception.StatusCode, new { message = exception.Message });
        }
        catch (HttpRequestException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "Hava durumu servisine şu anda ulaşılamıyor. Biraz sonra yeniden deneyin." });
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "Hava durumu servisi zamanında yanıt vermedi. Biraz sonra yeniden deneyin." });
        }
        catch (JsonException)
        {
            return StatusCode(StatusCodes.Status502BadGateway,
                new { message = "Hava durumu servisi beklenmeyen bir yanıt verdi." });
        }
        catch (InvalidOperationException)
        {
            return StatusCode(StatusCodes.Status502BadGateway,
                new { message = "Hava durumu verisi okunamadı." });
        }
    }

    [HttpGet("forecast")]
    public async Task<ActionResult<IReadOnlyList<DailyWeatherForecast>>> GetForecast(CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _weatherService.GetForecastAsync(cancellationToken));
        }
        catch (WeatherServiceException exception)
        {
            return StatusCode(exception.StatusCode, new { message = exception.Message });
        }
        catch (HttpRequestException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "Hava tahmin servisine şu anda ulaşılamıyor. Biraz sonra yeniden deneyin." });
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = "Hava tahmin servisi zamanında yanıt vermedi. Biraz sonra yeniden deneyin." });
        }
        catch (JsonException)
        {
            return StatusCode(StatusCodes.Status502BadGateway,
                new { message = "Hava tahmin servisi beklenmeyen bir yanıt verdi." });
        }
        catch (InvalidOperationException)
        {
            return StatusCode(StatusCodes.Status502BadGateway,
                new { message = "Hava tahmin verisi okunamadı." });
        }
    }
}
