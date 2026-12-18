using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using SalesHub.Core.Abstractions;
using SalesHub.Core.Domain.Entities;
using SalesHub.Infrastructure.Persistence;

namespace SalesHub.Api.Controllers;

/// <summary>
/// Lista de espera de un producto que todavía no abrió (hoy: Rootia, rootia.com.ar). El formulario
/// lo manda el navegador del visitante, así que lleva las mismas defensas que el de las landings
/// (CORS por dominio, rate limit por IP, honeypot, productos fijos).
/// A propósito NO pasa por <see cref="ILeadIngestService"/>: un anotado no es un lead, no tiene
/// vendedor ni cadencia y ningún bot le escribe. Solo se guarda y se le avisa a Eric.
/// </summary>
[ApiController]
[Route("api/public/waitlist")]
[AllowAnonymous]
[EnableCors(LandingCors.Policy)]
public class PublicWaitlistController : ControllerBase
{
    /// <summary>Productos con lista de espera y su nombre comercial para el aviso.</summary>
    public static readonly Dictionary<string, string> Products = new(StringComparer.Ordinal)
    {
        ["rootia"] = "Rootia",
    };

    private readonly ApplicationDbContext _db;
    private readonly IPhoneNormalizer _phones;
    private readonly IAdminAlerter _alerter;
    private readonly ILogger<PublicWaitlistController> _log;

    public PublicWaitlistController(ApplicationDbContext db, IPhoneNormalizer phones,
        IAdminAlerter alerter, ILogger<PublicWaitlistController> log)
    {
        _db = db; _phones = phones; _alerter = alerter; _log = log;
    }

    public record WaitlistRequest(
        string? ProductKey, string? Name, string? Phone, string? Email, string? Business, string? Page,
        /// <summary>Honeypot: campo oculto que una persona nunca completa.</summary>
        string? Website);

    [HttpPost]
    [EnableRateLimiting(LandingCors.RateLimitPolicy)]
    public async Task<IActionResult> Join([FromBody] WaitlistRequest req, CancellationToken ct)
    {
        // Bot: respondemos OK para no darle señal, y no guardamos nada.
        if (!string.IsNullOrWhiteSpace(req.Website))
        {
            _log.LogInformation("Lista de espera: descartado por honeypot ({Product})", req.ProductKey);
            return Ok(new { ok = true });
        }

        var productKey = (req.ProductKey ?? string.Empty).Trim().ToLowerInvariant();
        if (!Products.TryGetValue(productKey, out var productName))
            return BadRequest(new { error = "Producto inválido." });

        var name = Clip(req.Name, 80);
        if (name is null || name.Length < 2) return BadRequest(new { error = "Decinos tu nombre." });

        var digits = new string((req.Phone ?? string.Empty).Where(char.IsDigit).ToArray());
        if (digits.Length < 8 || digits.Length > 15)
            return BadRequest(new { error = "Revisá el número de WhatsApp (con código de área)." });
        // Mismo criterio que los leads: estricto para AR y, si no aplica (otro país), los dígitos tal cual.
        var phone = _phones.NormalizeArStrict(req.Phone) ?? digits;

        var now = DateTimeOffset.UtcNow;
        var raw = JsonSerializer.Serialize(req with { Website = null });
        var row = await _db.WaitlistSignups.FirstOrDefaultAsync(w => w.ProductKey == productKey && w.Phone == phone, ct);
        var isNew = row is null;
        if (row is null)
        {
            row = new WaitlistSignup { ProductKey = productKey, Phone = phone, CreatedAt = now };
            _db.WaitlistSignups.Add(row);
        }
        row.Name = name;
        row.Business = Clip(req.Business, 120) ?? row.Business;
        row.Email = Clip(req.Email, 120) ?? row.Email;
        row.Page = Clip(req.Page, 200) ?? row.Page;
        row.RawJson = raw;
        row.UpdatedAt = now;

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException) when (isNew)
        {
            // Doble clic: el mismo número entró dos veces a la vez y ganó el otro pedido. Ya está anotado.
            return Ok(new { ok = true });
        }

        // Aviso a Eric solo la primera vez que el número se anota (best-effort, nunca tira).
        if (isNew)
        {
            var total = await _db.WaitlistSignups.CountAsync(w => w.ProductKey == productKey, ct);
            var alert = $"📝 Lista de espera de {productName}: {name} · +{phone}";
            if (row.Business is not null) alert += $"\nConsultorio: {row.Business}.";
            if (row.Email is not null) alert += $"\nMail: {row.Email}.";
            alert += $"\nVan {total} en la lista. No se le escribió nada.";
            await _alerter.AlertAsync(alert, ct);
        }

        _log.LogInformation("Lista de espera {Product}: {Outcome} (page={Page})",
            productKey, isNew ? "nuevo" : "ya estaba", req.Page ?? "-");
        return Ok(new { ok = true });
    }

    private static string? Clip(string? v, int max)
    {
        if (string.IsNullOrWhiteSpace(v)) return null;
        var t = v.Trim().ReplaceLineEndings(" ");
        return t.Length > max ? t[..max] : t;
    }
}

/// <summary>La lista de espera para verla desde el panel (solo admin).</summary>
[ApiController]
[Route("api/waitlist")]
[Authorize(Roles = "Admin")]
public class WaitlistController : ControllerBase
{
    private readonly ApplicationDbContext _db;

    public WaitlistController(ApplicationDbContext db) => _db = db;

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? productKey, CancellationToken ct)
    {
        var q = _db.WaitlistSignups.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(productKey)) q = q.Where(w => w.ProductKey == productKey);
        var rows = await q.OrderByDescending(w => w.CreatedAt)
            .Select(w => new { w.Id, w.ProductKey, w.Name, w.Business, w.Phone, w.Email, w.Page, w.CreatedAt, w.UpdatedAt })
            .ToListAsync(ct);
        return Ok(new { total = rows.Count, items = rows });
    }
}
