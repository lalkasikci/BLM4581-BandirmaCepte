using BandirmaCepte.Services;
using Microsoft.AspNetCore.Mvc;

namespace BandirmaCepte.Controllers;

[ApiController]
[Route("api/transit")]
public sealed class TransitController(BandirmaTransitService transitService, ILogger<TransitController> logger) : ControllerBase
{
    [HttpGet("bus-lines")]
    public async Task<IActionResult> GetBusLines(CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await transitService.GetRoutesAsync(cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return StatusCode(499, new { message = "İstek iptal edildi." });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            logger.LogError(ex, "Bandırma Ulaşım kalkış saatleri alınamadı.");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                message = "Bandırma Ulaşım sitesine şu anda ulaşılamıyor. Lütfen daha sonra yeniden deneyin.",
                source = "https://www.bandirmaulasim.com/yolculuk/kalkis-saatleri.html"
            });
        }
    }
}
