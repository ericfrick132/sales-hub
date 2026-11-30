using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SalesHub.Core.Domain.Entities;
using SalesHub.Infrastructure.Arca;
using SalesHub.Infrastructure.Persistence;
using SalesHub.Infrastructure.Services.Outbound;

namespace SalesHub.Api.Controllers;

/// <summary>
/// Piloto automático del outbound (Leads → Buscar, hoy EFCloud). Solo admin.
///   GET  api/outbound/autopilot/{app}        config + estado (esperando a la línea, búsquedas de hoy) + próxima idea + lo aprendido por rubro + últimas búsquedas
///   PUT  api/outbound/autopilot/{app}        guarda la config (prender/apagar, búsquedas por día, rubros, ciudades...)
///   POST api/outbound/autopilot/{app}/run    busca ya una vez (respeta el tope del día)
/// </summary>
[ApiController]
[Route("api/outbound/autopilot")]
[Authorize(Roles = "Admin")]
public class ProspectAutopilotController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly ProspectAutopilotService _pilot;

    public ProspectAutopilotController(ApplicationDbContext db, ProspectAutopilotService pilot)
    {
        _db = db; _pilot = pilot;
    }

    public record SaveRequest(bool Enabled, int DailySearches, int PerQuery, int MinFit, bool SkipOtherApps,
        List<string>? Zones, int FromHour = 9, int ToHour = 21, string? Source = null);

    [HttpGet("{productKey}")]
    public async Task<IActionResult> Get(string productKey, CancellationToken ct) => Ok(await ViewAsync(productKey, ct));

    [HttpPut("{productKey}")]
    public async Task<IActionResult> Save(string productKey, [FromBody] SaveRequest req, CancellationToken ct)
    {
        if (!await _db.Products.AnyAsync(p => p.ProductKey == productKey, ct)) return NotFound(new { error = "Esa app no existe." });
        var pilot = await _db.ProspectAutopilots.FirstOrDefaultAsync(p => p.ProductKey == productKey, ct);
        if (pilot is null)
        {
            pilot = new ProspectAutopilot { ProductKey = productKey };
            _db.ProspectAutopilots.Add(pilot);
        }
        var valid = ProspectAutopilotService.AllZones.Select(z => z.Key).ToHashSet();
        pilot.Enabled = req.Enabled;
        if (req.Source is ProspectSearch.SourceExtension or ProspectSearch.SourcePlaces) pilot.Source = req.Source;
        // Con la extensión (gratis) se puede buscar mucho más que con Places (paga por ficha).
        var extension = pilot.Source == ProspectSearch.SourceExtension;
        pilot.DailySearches = Math.Clamp(req.DailySearches, 0, extension ? 300 : 40);
        pilot.PerQuery = Math.Clamp(req.PerQuery, 1, extension ? 60 : 20);
        pilot.MinFit = Math.Clamp(req.MinFit, 1, 3);
        pilot.SkipOtherApps = req.SkipOtherApps;
        pilot.Zones = (req.Zones ?? new()).Where(valid.Contains).Distinct().ToList();
        pilot.FromHour = Math.Clamp(req.FromHour, 0, 23);
        pilot.ToHour = Math.Clamp(req.ToHour, pilot.FromHour + 1, 24);
        pilot.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return Ok(await ViewAsync(productKey, ct));
    }

    [HttpPost("{productKey}/run")]
    public async Task<IActionResult> Run(string productKey, CancellationToken ct)
    {
        var pilot = await _db.ProspectAutopilots.FirstOrDefaultAsync(p => p.ProductKey == productKey, ct);
        if (pilot is null) return BadRequest(new { error = "Primero guardá la configuración del piloto." });
        if (pilot.Source != ProspectSearch.SourcePlaces)
            return BadRequest(new { error = "Busca la extensión de Chrome: toma la próxima búsqueda sola en unos minutos." });
        var note = await _pilot.RunAsync(pilot, force: true, ct);
        if (note is not null) pilot.LastNote = note.Length <= 300 ? note : note[..300];
        pilot.LastRunAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return Ok(new { note, view = await ViewAsync(productKey, ct) });
    }

    private async Task<object> ViewAsync(string productKey, CancellationToken ct)
    {
        var pilot = await _db.ProspectAutopilots.AsNoTracking().FirstOrDefaultAsync(p => p.ProductKey == productKey, ct)
            ?? new ProspectAutopilot { ProductKey = productKey };
        var status = await _pilot.StatusAsync(pilot, ct);
        var next = await _pilot.PickAsync(pilot, status.RequireWhatsapp, ct);

        // Lo aprendido por rubro: búsquedas, leads, alcanzables, contactados y contestaron.
        var searches = await _db.ProspectSearches.AsNoTracking()
            .Where(s => s.ProductKey == productKey && s.ArcaCode != null)
            .GroupBy(s => s.ArcaCode!)
            .Select(g => new { Code = g.Key, Searches = g.Count(), Found = g.Sum(x => x.Found), Created = g.Sum(x => x.Created), Last = g.Max(x => x.CreatedAt) })
            .ToListAsync(ct);
        var reachable = await _db.Leads.AsNoTracking()
            .Where(l => l.ProductKey == productKey && l.ArcaActivityCode != null && l.Tags.Contains(OutboundService.ReservedTag)
                && (l.PhoneOrigin == "whatsapp-publicado" || l.PhoneOrigin == "whatsapp-instagram"))
            .GroupBy(l => l.ArcaActivityCode!)
            .Select(g => new { g.Key, N = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var learning = await ProspectLearning.LoadAsync(_db, productKey, ct);
        var codes = searches.Select(s => s.Code).Concat(learning.ByCode.Keys).Distinct().ToList();
        var names = await _db.ArcaActivities.AsNoTracking().Where(a => codes.Contains(a.Code))
            .ToDictionaryAsync(a => a.Code, a => a.Description, ct);
        var rubros = codes.Select(code =>
            {
                var s = searches.FirstOrDefault(x => x.Code == code);
                var l = learning.ByCode.GetValueOrDefault(code);
                var fit = ArcaEfcloudIdeas.For(code).Fit;
                return new
                {
                    code,
                    description = names.GetValueOrDefault(code),
                    fit,
                    searches = s?.Searches ?? 0,
                    found = s?.Found ?? 0,
                    leads = s?.Created ?? 0,
                    reachable = reachable.GetValueOrDefault(code),
                    contacted = l?.Contacted ?? 0,
                    replied = l?.Replied ?? 0,
                    estimatedRate = Math.Round(learning.ReplyRate(code, fit), 3),
                    lastSearch = s?.Last,
                };
            })
            .OrderByDescending(r => r.contacted).ThenByDescending(r => r.searches).ThenBy(r => r.code)
            .Take(60)
            .ToList();

        var zoneLabels = ProspectAutopilotService.AllZones.ToDictionary(z => z.Key, z => z.Label);
        var recentRows = await _db.ProspectSearches.AsNoTracking()
            .Where(s => s.ProductKey == productKey)
            .OrderByDescending(s => s.CreatedAt).Take(20)
            .ToListAsync(ct);
        var recentCodes = recentRows.Where(r => r.ArcaCode != null).Select(r => r.ArcaCode!).Distinct().ToList();
        var recentNames = await _db.ArcaActivities.AsNoTracking()
            .Where(a => recentCodes.Contains(a.Code))
            .ToDictionaryAsync(a => a.Code, a => a.Description, ct);
        var recent = recentRows.Select(r => new
        {
            r.ArcaCode, r.Source, r.Status, r.Note,
            description = r.ArcaCode is null ? r.RubroKey : recentNames.GetValueOrDefault(r.ArcaCode),
            zone = zoneLabels.GetValueOrDefault(r.ZoneKey, r.ZoneKey),
            r.Term, r.Found, r.Created, r.Duplicates, r.Discarded, r.Auto, r.CreatedAt,
        });

        return new
        {
            settings = new
            {
                pilot.ProductKey, pilot.Enabled, pilot.Source, pilot.DailySearches, pilot.PerQuery, pilot.MinFit,
                pilot.SkipOtherApps, pilot.Zones, pilot.FromHour, pilot.ToHour, pilot.LastRunAt, pilot.LastNote,
                saved = await _db.ProspectAutopilots.AnyAsync(p => p.ProductKey == productKey, ct),
            },
            status,
            next,
            rubros,
            recent,
            learnedTotal = new { learning.Total.Contacted, learning.Total.Replied },
            zones = ProspectAutopilotService.AllZones.Select(z => new { z.Key, z.Label }),
            // La extensión de Chrome de la Mac (latido cada 2 min): si está prendida y qué está haciendo en Maps.
            readers = AudienceController.ReaderStatus(),
        };
    }
}
