using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using BandirmaCepte.Data;
using BandirmaCepte.Models;
using BandirmaCepte.Services;

namespace BandirmaCepte.Controllers;

[ApiController]
[Route("api/[controller]")]
public class EarthquakesController : ControllerBase
{
    private readonly BandirmaContext _context;
    private readonly AfadEarthquakeService _afadEarthquakeService;

    public EarthquakesController(BandirmaContext context, AfadEarthquakeService afadEarthquakeService)
    {
        _context = context;
        _afadEarthquakeService = afadEarthquakeService;
    }

    [HttpGet("recent")]
    public async Task<ActionResult<IEnumerable<Earthquake>>> GetRecent(CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _afadEarthquakeService.GetRecentAsync(cancellationToken));
        }
        catch (HttpRequestException)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "AFAD deprem servisine şu anda ulaşılamıyor." });
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "AFAD deprem servisi zamanında yanıt vermedi." });
        }
        catch (InvalidDataException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { message = "AFAD deprem servisi beklenmeyen bir yanıt döndürdü." });
        }
        catch (System.Text.Json.JsonException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, new { message = "AFAD deprem verisi okunamadı." });
        }
    }

    [HttpGet]
    public async Task<ActionResult<IEnumerable<Earthquake>>> GetAll()
    {
        return await _context.Earthquakes
            .OrderByDescending(e => e.OccurrenceTime)
            .ToListAsync();
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<Earthquake>> GetById(int id)
    {
        var earthquake = await _context.Earthquakes.FindAsync(id);
        if (earthquake == null) return NotFound();
        return earthquake;
    }

    [Authorize(Policy = "AdminOnly")]
    [HttpPost]
    public async Task<ActionResult<Earthquake>> Create([FromBody] Earthquake earthquake)
    {
        if (!ModelState.IsValid) return BadRequest(ModelState);

        if (earthquake.OccurrenceTime == default)
            earthquake.OccurrenceTime = DateTime.UtcNow;

        _context.Earthquakes.Add(earthquake);
        await _context.SaveChangesAsync();

        return CreatedAtAction(nameof(GetById), new { id = earthquake.Id }, earthquake);
    }

    [Authorize(Policy = "AdminOnly")]
    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int id)
    {
        var existing = await _context.Earthquakes.FindAsync(id);
        if (existing == null) return NotFound();

        _context.Earthquakes.Remove(existing);
        await _context.SaveChangesAsync();
        return NoContent();
    }
}
