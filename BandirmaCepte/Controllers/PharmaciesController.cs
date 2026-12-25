using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using BandirmaCepte.Data;
using BandirmaCepte.Models;
using BandirmaCepte.Services;
using Microsoft.AspNetCore.Authorization;

namespace BandirmaCepte.Controllers;

[ApiController]
[Route("api/[controller]")]
public class PharmaciesController : ControllerBase
{
    private readonly BandirmaContext _context;
    private readonly BandirmaPharmacyService _pharmacyService;
    private readonly ILogger<PharmaciesController> _logger;

    public PharmaciesController(
        BandirmaContext context,
        BandirmaPharmacyService pharmacyService,
        ILogger<PharmaciesController> logger)
    {
        _context = context;
        _pharmacyService = pharmacyService;
        _logger = logger;
    }

    [HttpGet("on-call")]
    [AllowAnonymous]
    public async Task<ActionResult<OnCallPharmaciesResult>> GetOnCall(CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _pharmacyService.GetOnCallAsync(cancellationToken));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return StatusCode(499, new { message = "İstek iptal edildi." });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidDataException)
        {
            _logger.LogError(ex, "Bandırma Belediyesi nöbetçi eczane bilgisi alınamadı.");
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new
            {
                message = "Bandırma Belediyesi nöbetçi eczane servisine şu anda ulaşılamıyor.",
                source = BandirmaPharmacyService.SourceUrl
            });
        }
    }

    [HttpGet]
    public async Task<ActionResult<IEnumerable<Pharmacy>>> GetAll()
    {
        return await _context.Pharmacies.ToListAsync();
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<Pharmacy>> GetById(int id)
    {
        var pharmacy = await _context.Pharmacies.FindAsync(id);
        return pharmacy is null ? NotFound() : pharmacy;
    }

    [Authorize(Policy = "AdminOnly")]
    [HttpPost]
    public async Task<ActionResult<Pharmacy>> Create(Pharmacy pharmacy)
    {
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        _context.Pharmacies.Add(pharmacy);
        await _context.SaveChangesAsync();
        return CreatedAtAction(nameof(GetById), new { id = pharmacy.Id }, pharmacy);
    }

    [Authorize(Policy = "AdminOnly")]
    [HttpPut("{id}")]
    public async Task<IActionResult> Update(int id, Pharmacy pharmacy)
    {
        if (id != pharmacy.Id) return BadRequest();
        if (!ModelState.IsValid) return ValidationProblem(ModelState);
        var existing = await _context.Pharmacies.FindAsync(id);
        if (existing is null) return NotFound();
        existing.Name = pharmacy.Name;
        existing.Address = pharmacy.Address;
        existing.Phone = pharmacy.Phone;
        existing.IsOnCall = pharmacy.IsOnCall;
        await _context.SaveChangesAsync();
        return NoContent();
    }

    [Authorize(Policy = "AdminOnly")]
    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(int id)
    {
        var pharmacy = await _context.Pharmacies.FindAsync(id);
        if (pharmacy is null) return NotFound();
        _context.Pharmacies.Remove(pharmacy);
        await _context.SaveChangesAsync();
        return NoContent();
    }
}
