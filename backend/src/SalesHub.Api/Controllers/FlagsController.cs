using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SalesHub.Core.Domain.Entities;
using SalesHub.Infrastructure.Persistence;

namespace SalesHub.Api.Controllers;

/// <summary>
/// Switches on/off de los runners autónomos (posteos, captación, SEO) persistidos en DB,
/// para prenderlos/apagarlos desde la UI sin tocar env vars ni reiniciar. Si no hay fila,
/// el worker cae al valor de config (Workers:*AutoStart / Seo:AutoStart).
/// </summary>
[ApiController]
[Route("api/flags")]
[Authorize(Roles = "Admin")]
public class FlagsController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly IConfiguration _config;
    public FlagsController(ApplicationDbContext db, IConfiguration config) { _db = db; _config = config; }

    private static readonly (string Key, string ConfigKey, string Label)[] Defs =
    {
        ("whatsapp", "Workers:WhatsAppAutoStart", "WhatsApp (envíos + respuestas IA)"),
        ("onboarding", "Workers:OnboardingAutoStart", "Onboarding ads GymHero (reemplaza n8n)"),
        ("instagram", "Workers:InstagramAutoStart", "Instagram (DMs + follow + scraping)"),
        ("posteos", "Workers:PosteosAutoStart", "Posteos automáticos"),
        ("captacion", "Workers:PipelineAutoStart", "Captación de leads"),
        ("rebalance", "Workers:RebalanceAutoStart", "Auto-reparto de leads (pool + reconexiones de WhatsApp)"),
        ("seo", "Seo:AutoStart", "Artículos SEO"),
        ("reengage", "LeadImport:AutoStart", "Importar leads B2B (TurnosPro/GymHero)"),
        ("voicenote", "Workers:VoiceNoteAutoStart", "Notas de voz IA (respuestas en audio en momentos decisivos)"),
        ("chat-sync", "Workers:ChatSyncAutoStart", "Sync de chats de Evolution (todos los chats → Conversaciones)"),
        ("sla-alerts", "Workers:SlaAlertsAutoStart", "Aviso de chats colgados (SLA de respuesta sin cumplir)"),
        ("closer-gymhero", "Workers:CloserGymHeroAutoStart", "Bot nuevo de GymHero (guion closer, 12/11/2026)"),
        ("meta-capi", "MetaCapi:Enabled", "Avisos a Meta (CAPI): lead de anuncio calificado, demo agendada, vino y primer pago"),
        // Marca interna del backfill inicial: APAGARLA fuerza un re-barrido completo de
        // Sync:ChatSyncBootstrapDays (default 30 días) en el próximo tick del sync.
        ("chat-sync-bootstrapped", "Workers:ChatSyncBootstrapped", "Chat sync: backfill hecho (apagar = re-barrer 30 días)"),
    };

    public record FlagDto(string Key, string Label, bool Enabled);
    public record SetFlagRequest(bool Enabled);

    [HttpGet]
    public async Task<IActionResult> Get(CancellationToken ct)
    {
        var map = (await _db.RuntimeFlags.AsNoTracking().ToListAsync(ct)).ToDictionary(r => r.Key, r => r.Enabled);
        var result = Defs.Select(d => new FlagDto(d.Key, d.Label,
            map.TryGetValue(d.Key, out var v) ? v : _config.GetValue<bool>(d.ConfigKey, true)));
        return Ok(result);
    }

    [HttpPost("{key}")]
    public async Task<IActionResult> Set(string key, [FromBody] SetFlagRequest req, CancellationToken ct)
    {
        var def = Defs.FirstOrDefault(d => d.Key == key);
        if (def.Key is null) return BadRequest(new { error = "Flag desconocido" });

        var row = await _db.RuntimeFlags.FirstOrDefaultAsync(f => f.Key == key, ct);
        if (row is null) { row = new RuntimeFlag { Key = key }; _db.RuntimeFlags.Add(row); }
        row.Enabled = req.Enabled;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return Ok(new FlagDto(key, def.Label, row.Enabled));
    }
}
