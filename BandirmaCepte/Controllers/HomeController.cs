using Microsoft.AspNetCore.Mvc;
using BandirmaCepte.Services;
using BandirmaCepte.Data;
using BandirmaCepte.Models;
using Microsoft.EntityFrameworkCore;

namespace BandirmaCepte.Controllers;

public class HomeController : Controller
{
    private readonly MunicipalNewsService _municipalNews;
    private readonly BandirmaContext _context;

    public HomeController(MunicipalNewsService municipalNews, BandirmaContext context)
    {
        _municipalNews = municipalNews;
        _context = context;
    }

    public IActionResult Index()
    {
        return View();
    }

    public IActionResult Login()
    {
        return View();
    }

    public IActionResult Register()
    {
        return View();
    }

    public async Task<IActionResult> Admin()
    {
        var model = new AdminPanelViewModel
        {
            News = await _context.News.AsNoTracking().OrderByDescending(item => item.PublishedAt).ToListAsync(),
            BusLines = await _context.BusLines.AsNoTracking().Include(line => line.Schedules).OrderBy(line => line.LineNumber).ToListAsync(),
            Pharmacies = await _context.Pharmacies.AsNoTracking().OrderBy(item => item.Name).ToListAsync()
        };
        return View(model);
    }

    public async Task<IActionResult> News(CancellationToken cancellationToken)
    {
        try
        {
            return View(await _municipalNews.GetLatestAsync(cancellationToken));
        }
        catch (HttpRequestException)
        {
            ViewBag.NewsUnavailable = true;
            return View(Array.Empty<MunicipalNewsItem>());
        }
    }
}
