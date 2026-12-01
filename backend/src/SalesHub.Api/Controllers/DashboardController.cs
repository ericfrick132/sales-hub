using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using SalesHub.Api.Dtos;
using SalesHub.Core.Abstractions;
using SalesHub.Core.Domain.Entities;
using SalesHub.Core.Domain.Enums;
using SalesHub.Infrastructure.Persistence;

namespace SalesHub.Api.Controllers;

[ApiController]
[Route("api/dashboard")]
[Authorize]
public class DashboardController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly ISendScheduler _scheduler;

    public DashboardController(ApplicationDbContext db, ISendScheduler scheduler)
    {
        _db = db; _scheduler = scheduler;
    }

    /// <summary>
    /// Gasto de la API de Claude (la key de IA): costo USD hoy / 7d / 30d + desglose
    /// por feature de HOY (dónde se gasta: conversación de ventas, SEO, social).
    /// </summary>
    [HttpGet("ai-cost")]
    public async Task<IActionResult> AiCost(CancellationToken ct)
    {
        if (!CurrentUser.IsAdmin(User)) return Forbid();

        TimeZoneInfo arTz;
        try { arTz = TimeZoneInfo.FindSystemTimeZoneById("America/Argentina/Buenos_Aires"); }
        catch { arTz = TimeZoneInfo.CreateCustomTimeZone("AR", TimeSpan.FromHours(-3), "AR", "AR"); }

        var now = DateTimeOffset.UtcNow;
        var nowAr = TimeZoneInfo.ConvertTime(now, arTz);
        var todayStart = new DateTimeOffset(nowAr.Year, nowAr.Month, nowAr.Day, 0, 0, 0, nowAr.Offset);
        var since7 = now.AddDays(-7);
        var since30 = now.AddDays(-30);

        var logs = await _db.AiUsageLogs.AsNoTracking()
            .Where(l => l.CreatedAt >= since30)
            .Select(l => new { l.CreatedAt, l.Feature, l.CostUsd })
            .ToListAsync(ct);

        var todayLogs = logs.Where(l => l.CreatedAt >= todayStart).ToList();
        var byFeatureToday = todayLogs
            .GroupBy(l => l.Feature)
            .Select(g => new { feature = g.Key, costUsd = g.Sum(x => x.CostUsd), calls = g.Count() })
            .OrderByDescending(x => x.costUsd)
            .ToList();

        return Ok(new
        {
            todayUsd = todayLogs.Sum(x => x.CostUsd),
            last7dUsd = logs.Where(l => l.CreatedAt >= since7).Sum(x => x.CostUsd),
            last30dUsd = logs.Sum(x => x.CostUsd),
            byFeatureToday,
        });
    }

    /// <summary>
    /// Reportes del follow-up de abandono unificado, POR APP: cuántos abandonos se detectaron
    /// (triggered), pasos enviados (por canal), convertidos (entraron) y abandonados (gave_up),
    /// con la tasa de conversión. Se alimenta de FollowupEvent (lo reportan las apps).
    /// </summary>
    [HttpGet("followup-metrics")]
    public async Task<IActionResult> FollowupMetrics([FromQuery] string period, CancellationToken ct)
    {
        if (!CurrentUser.IsAdmin(User)) return Forbid();

        var now = DateTimeOffset.UtcNow;
        DateTimeOffset since = (period ?? "7d") switch
        {
            "today" => now.AddHours(-24),
            "30d" => now.AddDays(-30),
            "all" => DateTimeOffset.UnixEpoch,
            _ => now.AddDays(-7),
        };

        var events = await _db.FollowupEvents.AsNoTracking()
            .Where(e => e.CreatedAt >= since)
            .Select(e => new { e.ProductKey, e.Trigger, e.EventType, e.Channel })
            .ToListAsync(ct);

        // Agrupado por (app, trigger) — agnóstico: el trigger lo define cada app.
        var rows = events
            .GroupBy(e => new { e.ProductKey, Trigger = e.Trigger ?? "" })
            .Select(g =>
            {
                var triggered = g.Count(x => x.EventType == "triggered");
                var converted = g.Count(x => x.EventType == "converted");
                return new
                {
                    productKey = g.Key.ProductKey,
                    trigger = g.Key.Trigger,
                    triggered,
                    sent = g.Count(x => x.EventType == "step_sent"),
                    byChannel = g.Where(x => x.EventType == "step_sent" && x.Channel != null)
                        .GroupBy(x => x.Channel!)
                        .ToDictionary(c => c.Key, c => c.Count()),
                    converted,
                    gaveUp = g.Count(x => x.EventType == "gave_up"),
                    conversionRate = triggered > 0 ? Math.Round((double)converted / triggered, 3) : 0.0,
                };
            })
            .OrderBy(x => x.productKey).ThenBy(x => x.trigger)
            .ToList();

        return Ok(new { period = period ?? "7d", rows });
    }

    /// <summary>
    /// Embudo de efectividad por aplicación: leads → contactados → respondieron → demos →
    /// cerrados/perdidos + las tasas (% resp / % demo / % cierre). Filtrable por ventana
    /// (cohorte de leads que entraron en ese período, por CreatedAt).
    /// </summary>
    [HttpGet("effectiveness")]
    public async Task<IActionResult> Effectiveness([FromQuery] string period = "all", [FromQuery] string origin = "all", CancellationToken ct = default)
    {
        if (!CurrentUser.IsAdmin(User)) return Forbid();

        DateTimeOffset? since = null;
        switch ((period ?? "all").ToLowerInvariant())
        {
            case "today":
                TimeZoneInfo arTz;
                try { arTz = TimeZoneInfo.FindSystemTimeZoneById("America/Argentina/Buenos_Aires"); }
                catch { arTz = TimeZoneInfo.CreateCustomTimeZone("AR", TimeSpan.FromHours(-3), "AR", "AR"); }
                var nowAr = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, arTz);
                since = new DateTimeOffset(nowAr.Year, nowAr.Month, nowAr.Day, 0, 0, 0, nowAr.Offset);
                break;
            case "7d": since = DateTimeOffset.UtcNow.AddDays(-7); break;
            case "30d": since = DateTimeOffset.UtcNow.AddDays(-30); break;
            case "90d": since = DateTimeOffset.UtcNow.AddDays(-90); break;
        }

        var q = _db.Leads.AsNoTracking().Where(l => l.ProductKey != "");
        if (since.HasValue) q = q.Where(l => l.CreatedAt >= since.Value);

        // Entrante = nos escriben / vienen de un producto o anuncio (alta intención);
        // Saliente = los buscamos y contactamos nosotros (frío, scraping).
        var inbound = new[]
        {
            LeadSource.WhatsAppAd, LeadSource.DemoSignup, LeadSource.ProductOnboarding,
            LeadSource.ProductReengage, LeadSource.ManualWhatsApp, LeadSource.LandingForm,
        };
        switch ((origin ?? "all").ToLowerInvariant())
        {
            case "inbound": q = q.Where(l => inbound.Contains(l.Source)); break;
            case "outbound": q = q.Where(l => !inbound.Contains(l.Source)); break;
        }

        var raw = await q
            .GroupBy(l => l.ProductKey)
            .Select(g => new
            {
                productKey = g.Key,
                leads = g.Count(),
                contactados = g.Count(l => l.SentAt != null),
                respondieron = g.Count(l => l.FirstReplyAt != null),
                demos = g.Count(l => l.DemoScheduledAt != null),
                cerrados = g.Count(l => l.Status == LeadStatus.Closed),
                perdidos = g.Count(l => l.Status == LeadStatus.Lost),
            })
            .ToListAsync(ct);

        var result = raw
            .Select(r => new
            {
                r.productKey, r.leads, r.contactados, r.respondieron, r.demos, r.cerrados, r.perdidos,
                replyRate = r.contactados > 0 ? Math.Round((double)r.respondieron / r.contactados, 4) : 0,
                demoRate = r.respondieron > 0 ? Math.Round((double)r.demos / r.respondieron, 4) : 0,
                closeRate = r.contactados > 0 ? Math.Round((double)r.cerrados / r.contactados, 4) : 0,
            })
            .OrderByDescending(x => x.leads)
            .ToList();

        return Ok(result);
    }

    public record TrendDay(string Date, int Leads, Dictionary<string, int> ByProduct, int Sent, int Replied, int Closed,
        int AdLeads, Dictionary<string, int> AdByProduct, int AdReplied,
        int? MetaConversations, Dictionary<string, int>? MetaByProduct);
    public record TrendResult(int Days, int Leads, int Sent, int Replied, int Closed,
        Dictionary<string, int> ByProduct, Dictionary<string, int> BySource, List<TrendDay> Daily);

    /// <summary>
    /// Serie diaria (días de Argentina) para los gráficos del Dashboard: leads que entraron
    /// por app, y cuántos se contactaron / respondieron / cerraron ese día (cada uno por su
    /// propia fecha). Totales del período + leads por app y por origen del mismo período.
    /// </summary>
    [HttpGet("trend")]
    public async Task<ActionResult<TrendResult>> Trend(
        [FromServices] SalesHub.Infrastructure.Services.MetaAdsSyncService metaAds,
        [FromServices] SalesHub.Infrastructure.Services.MetaGeoSyncService metaGeo,
        [FromServices] IMemoryCache cache,
        [FromQuery] int days = 30, CancellationToken ct = default)
    {
        if (!CurrentUser.IsAdmin(User)) return Forbid();
        days = Math.Clamp(days, 1, 180);

        TimeZoneInfo arTz;
        try { arTz = TimeZoneInfo.FindSystemTimeZoneById("America/Argentina/Buenos_Aires"); }
        catch { arTz = TimeZoneInfo.CreateCustomTimeZone("AR", TimeSpan.FromHours(-3), "AR", "AR"); }
        var nowAr = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, arTz);
        var firstDay = DateOnly.FromDateTime(nowAr.DateTime).AddDays(-(days - 1));
        var since = new DateTimeOffset(firstDay.ToDateTime(TimeOnly.MinValue), nowAr.Offset);
        string Day(DateTimeOffset t) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(t, arTz).DateTime).ToString("yyyy-MM-dd");

        // Ventana acotada (≤180 días) → se agrupa en memoria por día AR.
        var created = await _db.Leads.AsNoTracking()
            .Where(l => l.CreatedAt >= since)
            .Select(l => new { l.Id, l.CreatedAt, l.ProductKey, l.Source, l.FirstReplyAt })
            .ToListAsync(ct);
        var sent = await _db.Leads.AsNoTracking()
            .Where(l => l.SentAt >= since).Select(l => l.SentAt!.Value).ToListAsync(ct);
        var replied = await _db.Leads.AsNoTracking()
            .Where(l => l.FirstReplyAt >= since).Select(l => l.FirstReplyAt!.Value).ToListAsync(ct);
        var closed = await _db.Leads.AsNoTracking()
            .Where(l => l.ClosedAt >= since && l.Status == LeadStatus.Closed).Select(l => l.ClosedAt!.Value).ToListAsync(ct);

        // Chats nuevos que el hub no reconoció como anuncio al entrar (Meta casi nunca manda el referral y el
        // texto pre-armado puede llegar en el 2º o 3er mensaje) pero que lo traen en sus primeros mensajes:
        // cuentan como de anuncio. Solo para la métrica; el origen del lead no se toca (no prende el bot).
        var inboundIds = created.Where(l => l.Source == LeadSource.WhatsAppInbound).Select(l => l.Id).ToList();
        var adByText = new HashSet<Guid>();
        if (inboundIds.Count > 0)
        {
            var isPrefill = await metaAds.PrefillMatcherAsync(ct);
            var firstMsgs = await _db.ConversationMessages.AsNoTracking()
                .Where(m => inboundIds.Contains(m.LeadId) && m.Direction == MessageDirection.Inbound)
                .Select(m => new { m.LeadId, m.Text, m.Timestamp })
                .ToListAsync(ct);
            foreach (var g in firstMsgs.GroupBy(m => m.LeadId))
                if (g.OrderBy(m => m.Timestamp).Take(3).Any(m => isPrefill(m.Text))) adByText.Add(g.Key);
        }

        // Lo que Meta cuenta como conversaciones iniciadas, en vivo para ayer y hoy (caché 5 min).
        var todayAr = DateOnly.FromDateTime(nowAr.DateTime);
        var metaFrom = todayAr.AddDays(-1) < firstDay ? firstDay : todayAr.AddDays(-1);
        var metaConv = await cache.GetOrCreateAsync($"dashboard-meta-conv-{metaFrom:yyyyMMdd}", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
            try { return await metaGeo.LiveConversationsAsync(metaFrom, todayAr, ct); }
            catch (Exception) { return null; }
        });

        var createdByDay = created.GroupBy(l => Day(l.CreatedAt)).ToDictionary(g => g.Key, g => g.ToList());
        var sentByDay = sent.GroupBy(Day).ToDictionary(g => g.Key, g => g.Count());
        var repliedByDay = replied.GroupBy(Day).ToDictionary(g => g.Key, g => g.Count());
        var closedByDay = closed.GroupBy(Day).ToDictionary(g => g.Key, g => g.Count());

        var daily = new List<TrendDay>();
        for (var i = 0; i < days; i++)
        {
            var key = firstDay.AddDays(i).ToString("yyyy-MM-dd");
            var dayLeads = createdByDay.TryGetValue(key, out var dl) ? dl : [];
            // "De anuncios" = click-to-WhatsApp + formulario de Meta (lo que se paga en Ads).
            var adLeads = dayLeads.Where(l => l.Source is LeadSource.WhatsAppAd or LeadSource.MetaLeadAd || adByText.Contains(l.Id)).ToList();
            var date = firstDay.AddDays(i);
            Dictionary<string, int>? metaDay = metaConv is null || date < metaFrom ? null
                : metaConv.TryGetValue(date, out var md) ? md : new Dictionary<string, int>();
            daily.Add(new TrendDay(key, dayLeads.Count,
                dayLeads.GroupBy(l => l.ProductKey == "" ? "sin-app" : l.ProductKey).ToDictionary(g => g.Key, g => g.Count()),
                sentByDay.GetValueOrDefault(key), repliedByDay.GetValueOrDefault(key), closedByDay.GetValueOrDefault(key),
                adLeads.Count,
                adLeads.GroupBy(l => l.ProductKey == "" ? "sin-app" : l.ProductKey).ToDictionary(g => g.Key, g => g.Count()),
                adLeads.Count(l => l.FirstReplyAt != null),
                metaDay?.Values.Sum(), metaDay));
        }

        return new TrendResult(days, created.Count, sent.Count, replied.Count, closed.Count,
            created.GroupBy(l => l.ProductKey == "" ? "sin-app" : l.ProductKey).ToDictionary(g => g.Key, g => g.Count()),
            created.GroupBy(l => l.Source.ToString()).ToDictionary(g => g.Key, g => g.Count()),
            daily);
    }

    public record OutboundDay(string Date, int Whatsapp, int WhatsappReplied);
    public record OutboundGroup(string Label, int Total, int Today);
    public record OutboundApp(string ProductKey, string DisplayName, int? WhatsappCap, int Ready, int Analyzing,
        List<OutboundDay> Daily, List<OutboundGroup> Sources, List<OutboundGroup> Rubros);
    public record OutboundResult(int Days, List<OutboundApp> Apps);

    /// <summary>
    /// Outbound en frío por WhatsApp, por app y día (días de Argentina), para la card del Dashboard. Solo WhatsApp
    /// (Eric 27/11/2026: "quiero outbound por whatsapp nada mas"): contactos nuevos que abrió la línea outbound
    /// (outbound_contacts enviados). "Contestaron" va por la tanda de ese día: de los que se mandaron ese día, cuántos
    /// contestaron después (sin contar el saludo automático del negocio). El tope es el de hoy; null = la app no tiene
    /// línea outbound prendida. Ready = los que la línea puede mandar ya (mismo filtro que la línea); Analyzing = los
    /// fríos a los que todavía les falta leer la web o el Instagram. Sources y Rubros: de los contactados del período.
    /// </summary>
    [HttpGet("outbound")]
    public async Task<ActionResult<OutboundResult>> Outbound(
        [FromServices] SalesHub.Infrastructure.Services.Outbound.OutboundService outbound,
        [FromQuery] int days = 7, CancellationToken ct = default)
    {
        if (!CurrentUser.IsAdmin(User)) return Forbid();
        days = Math.Clamp(days, 1, 31);
        var today = SalesHub.Infrastructure.Services.LeadEntryService.TodayAr();
        var firstDay = today.AddDays(-(days - 1));
        var since = SalesHub.Infrastructure.Services.LeadEntryService.ArDayStartUtc(firstDay);
        static DateOnly Day(DateTimeOffset t) => SalesHub.Infrastructure.Services.LeadEntryService.ArDay(t);

        var wa = await _db.OutboundContacts.AsNoTracking()
            .Where(c => c.Status == OutboundContact.Sent && c.SentAt >= since)
            .Select(c => new
            {
                c.LeadId, c.Lead!.ProductKey, c.Lead.Source, Rubro = c.Lead.ProspectRubro,
                At = c.SentAt!.Value, Replied = c.RepliedAt != null,
            })
            .ToListAsync(ct);

        // Líneas outbound prendidas: el tope de hoy de la app es la suma de sus líneas.
        var lines = await _db.EvolutionInstances.AsNoTracking()
            .Where(i => i.SellerId == null && i.OutboundCap > 0 && i.ProductKey != null && i.ProductKey != "")
            .ToListAsync(ct);
        var linesBy = lines.GroupBy(i => i.ProductKey!).ToDictionary(g => g.Key, g => g.ToList());

        var names = (await _db.Products.AsNoTracking().Select(p => new { p.ProductKey, p.DisplayName }).ToListAsync(ct))
            .GroupBy(p => p.ProductKey).ToDictionary(g => g.Key, g => g.First().DisplayName);

        var waBy = wa.GroupBy(x => (x.ProductKey, Day: Day(x.At)))
            .ToDictionary(g => g.Key, g => (Sent: g.Count(), Replied: g.Count(x => x.Replied)));

        var contacted = wa.GroupBy(x => x.LeadId)
            .Select(g => (g.First().ProductKey, g.First().Source, g.First().Rubro, Today: g.Any(x => Day(x.At) == today)))
            .ToList();
        List<OutboundGroup> Groups(string productKey, Func<(string ProductKey, LeadSource Source, string? Rubro, bool Today), string> label) =>
            contacted.Where(x => x.ProductKey == productKey)
                .GroupBy(label)
                .Select(g => new OutboundGroup(g.Key, g.Count(), g.Count(x => x.Today)))
                .OrderByDescending(g => g.Total).ThenBy(g => g.Label)
                .ToList();

        var apps = new List<OutboundApp>();
        foreach (var k in linesBy.Keys.Concat(wa.Select(x => x.ProductKey)).Where(k => !string.IsNullOrEmpty(k)).Distinct())
        {
            var daily = new List<OutboundDay>();
            for (var i = 0; i < days; i++)
            {
                var d = firstDay.AddDays(i);
                var w = waBy.GetValueOrDefault((k, d));
                daily.Add(new OutboundDay(d.ToString("yyyy-MM-dd"), w.Sent, w.Replied));
            }

            int? cap = null; int ready = 0, analyzing = 0;
            if (linesBy.TryGetValue(k, out var appLines))
            {
                cap = appLines.Sum(l => l.OutboundCap);
                // Las líneas de una misma app comparten los leads: cuenta la que más tiene listos.
                foreach (var line in appLines)
                    ready = Math.Max(ready, await outbound.CandidatesFor(line).CountAsync(ct));
                var minScore = appLines.Min(l => l.OutboundMinScore);
                // Por analizar: la web sin leer todavía, o la web leída con buen puntaje y el Instagram sin leer.
                var webPending = await _db.Leads.AsNoTracking().CountAsync(l => l.ProductKey == k && (int)l.Source < 400
                    && l.ProspectEnrichedAt == null && l.SentAt == null
                    && (l.Status == LeadStatus.New || l.Status == LeadStatus.Assigned), ct);
                var igPending = await outbound.Eligible(k).CountAsync(l => l.ProspectScore >= minScore
                    && l.ProspectEnrichedAt != null && l.InstagramCheckedAt == null, ct);
                analyzing = webPending + igPending;
            }

            apps.Add(new OutboundApp(k, names.GetValueOrDefault(k) is { Length: > 0 } n ? n : k, cap, ready, analyzing, daily,
                Groups(k, x => OutboundSourceLabel(x.Source)),
                Groups(k, x => SalesHub.Infrastructure.Services.Outbound.ProspectScorer.RubroByKey(x.Rubro)?.Label ?? "Sin rubro")));
        }

        return new OutboundResult(days, apps
            .OrderByDescending(a => a.Daily[^1].Whatsapp)
            .ThenByDescending(a => a.Daily.Sum(d => d.Whatsapp))
            .ThenBy(a => a.DisplayName)
            .ToList());
    }

    public record OutboundNextLead(Guid LeadId, string Name, int Score);
    public record OutboundLineNow(string InstanceName, string Label, string? ProductKey, string? Phone, int Cap, int Used,
        bool CanSend, string Reason, DateTimeOffset? NextAt, OutboundNextLead? Next, int Ready);
    public record OutboundSend(Guid Id, Guid LeadId, string Name, string? ProductKey, string? Line, string? Phone, string? City,
        string? Rubro, string Source, int Score, string Status, DateTimeOffset CreatedAt, DateTimeOffset? SentAt,
        DateTimeOffset? RepliedAt, string Message, string? Error);
    public record OutboundSendsResult(int Days, int Total, List<OutboundLineNow> Lines, List<OutboundSend> Sends);

    /// <summary>
    /// Todos los mensajes que abrió la línea outbound (Eric 01/12/2026: "mostrá en el dashboard todos los outbounds que
    /// se están enviando"): uno por contacto nuevo, de todas las líneas, el último primero, con su estado (mandando,
    /// enviado, falló, contestó) y el texto que salió. Arriba, cada línea prendida ahora: cuántos lleva hoy, por qué
    /// espera y a quién le toca después (el primero de la fila; si no tiene WhatsApp se saltea al mandar).
    /// </summary>
    [HttpGet("outbound-sends")]
    public async Task<ActionResult<OutboundSendsResult>> OutboundSends(
        [FromServices] SalesHub.Infrastructure.Services.Outbound.OutboundService outbound,
        [FromQuery] int days = 7, CancellationToken ct = default)
    {
        if (!CurrentUser.IsAdmin(User)) return Forbid();
        days = Math.Clamp(days, 1, 90);
        var today = SalesHub.Infrastructure.Services.LeadEntryService.TodayAr();
        var since = SalesHub.Infrastructure.Services.LeadEntryService.ArDayStartUtc(today.AddDays(-(days - 1)));

        var instances = (await _db.EvolutionInstances.AsNoTracking()
                .Select(i => new { i.InstanceName, i.Label, i.ProductKey }).ToListAsync(ct))
            .GroupBy(i => i.InstanceName).ToDictionary(g => g.Key, g => g.First());
        // El nombre de la línea es el de HOY: si la línea cambió de app (tel_motorola pasó de TurnosPro a PlayCrew el
        // 01/12/2026), los mensajes de la app anterior no llevan el nombre nuevo.
        string? LineLabel(string instance, string? productKey) =>
            instances.GetValueOrDefault(instance) is { } i
                ? (i.ProductKey == productKey ? i.Label ?? i.InstanceName : null)
                : instance;

        var query = _db.OutboundContacts.AsNoTracking().Where(c => c.CreatedAt >= since);
        var total = await query.CountAsync(ct);
        var rows = await query
            .OrderByDescending(c => c.CreatedAt)
            .Take(500)
            .Select(c => new
            {
                c.Id, c.LeadId, c.InstanceName, c.Lead!.Name, c.Lead.ProductKey, c.Lead.WhatsappPhone, c.Lead.City,
                c.Lead.ProspectRubro, c.Lead.Source, c.Score, c.Status, c.CreatedAt, c.SentAt, c.RepliedAt, c.Message, c.Error,
            })
            .ToListAsync(ct);
        var sends = rows.Select(c => new OutboundSend(c.Id, c.LeadId, c.Name, c.ProductKey,
                LineLabel(c.InstanceName, c.ProductKey), c.WhatsappPhone, c.City,
                SalesHub.Infrastructure.Services.Outbound.ProspectScorer.RubroByKey(c.ProspectRubro)?.Label,
                OutboundSourceLabel(c.Source), c.Score, c.Status, c.CreatedAt, c.SentAt, c.RepliedAt, c.Message, c.Error))
            .ToList();

        var lines = new List<OutboundLineNow>();
        foreach (var l in await _db.EvolutionInstances.AsNoTracking()
                     .Where(i => i.SellerId == null && i.OutboundCap > 0).OrderBy(i => i.CreatedAt).ToListAsync(ct))
        {
            var state = await outbound.StateAsync(l, ct);
            OutboundNextLead? next = null;
            var ready = 0;
            if (!string.IsNullOrWhiteSpace(l.ProductKey))
            {
                var candidates = outbound.CandidatesFor(l);
                ready = await candidates.CountAsync(ct);
                next = await candidates.Select(x => new OutboundNextLead(x.Id, x.Name, x.ProspectScore ?? 0)).FirstOrDefaultAsync(ct);
            }
            lines.Add(new OutboundLineNow(l.InstanceName, l.Label ?? l.InstanceName, l.ProductKey, l.ConnectedPhoneNumber,
                state.Cap, state.Used, state.CanSend, state.Reason, state.NextAt, next, ready));
        }

        return new OutboundSendsResult(days, total, lines, sends);
    }

    public record EnrichDay(string Date, int Read, int Found);
    public record EnrichBatch(int Number, string ProductKey, string DisplayName, string? Dataset, string? Competitor,
        int Total, int ToFind, int Found, int Read, int Pending, int WaitingPlaces, int NotFound, int? EtaDays,
        List<EnrichDay> Daily, List<OutboundGroup> Sources, DateTimeOffset CreatedAt);
    public record EnrichReader(string Reader, DateTimeOffset At, bool Alive, string? State, string? Current, string? CurrentApp,
        int IgToday, int? DailyCap, int? AppVisitCap, Dictionary<string, int> AppToday, DateTimeOffset? RestUntil,
        DateTimeOffset? BlockedUntil, string? LastError, int? HourStart, int? HourEnd);
    public record EnrichResult(int Days, List<EnrichBatch> Batches, List<EnrichReader> Readers, int PlacesToday, int PlacesDailyMax);

    /// <summary>
    /// Enriquecimiento de los listados de la competencia (Eric 30/11/2026: "mostrá el progreso y qué estamos haciendo"):
    /// por cada batch de la extensión con algo pendiente o actividad en el período, cuántos negocios tiene, a cuántos les
    /// faltaba el teléfono, cuántos se encontraron y por dónde (Instagram, web, Google, Places, cruce con leads), cuántos
    /// faltan leer, cuántos esperan Google Places y cuántos se buscaron en todo sin número. Día por día (AR): leídos por
    /// la extensión y números encontrados. Readers = último latido de cada copia de la extensión (qué está haciendo ahora).
    /// "Ya tenía teléfono" = del listado del competidor o de un cruce entre listados (mismo criterio que AudienceLeadService).
    /// </summary>
    [HttpGet("enrichment")]
    public async Task<ActionResult<EnrichResult>> Enrichment([FromServices] IConfiguration config,
        [FromQuery] int days = 7, CancellationToken ct = default)
    {
        if (!CurrentUser.IsAdmin(User)) return Forbid();
        days = Math.Clamp(days, 1, 31);
        var today = SalesHub.Infrastructure.Services.LeadEntryService.TodayAr();
        var firstDay = today.AddDays(-(days - 1));
        var since = SalesHub.Infrastructure.Services.LeadEntryService.ArDayStartUtc(firstDay);
        var todayStart = SalesHub.Infrastructure.Services.LeadEntryService.ArDayStartUtc(today);
        static DateOnly Day(DateTimeOffset t) => SalesHub.Infrastructure.Services.LeadEntryService.ArDay(t);
        static bool HadPhone(string? source) => source == "competidor" || source?.StartsWith("cruce:") == true;

        var batches = await _db.FinderBatches.AsNoTracking()
            .Where(b => b.Status == "open" || b.ClosedAt >= since)
            .OrderBy(b => b.Number)
            .ToListAsync(ct);
        var ids = batches.Select(b => (Guid?)b.Id).ToList();
        var rows = await _db.AudienceLeads.AsNoTracking()
            .Where(a => ids.Contains(a.FinderBatchId))
            .Select(a => new
            {
                a.FinderBatchId, a.Competitor, HasPhone = a.Phone != null, a.PhoneSource, a.FinderStatus,
                a.FinderCheckedAt, a.PlacesCheckedAt, HasIg = a.Instagram != null,
            })
            .ToListAsync(ct);
        var names = (await _db.Products.AsNoTracking().Select(p => new { p.ProductKey, p.DisplayName }).ToListAsync(ct))
            .GroupBy(p => p.ProductKey).ToDictionary(g => g.Key, g => g.First().DisplayName);

        // Latidos de la extensión: qué hace cada copia ahora y con qué topes.
        var readers = new List<EnrichReader>();
        foreach (var (reader, s, at) in AudienceController.ReaderHeartbeats())
        {
            string? Str(string k) => s.TryGetProperty(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() : null;
            int? Int(string k) => s.TryGetProperty(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number ? v.GetInt32() : null;
            DateTimeOffset? When(string k) => DateTimeOffset.TryParse(Str(k), out var d) ? d : null;
            var appToday = new Dictionary<string, int>();
            if (s.TryGetProperty("appToday", out var apps) && apps.ValueKind == System.Text.Json.JsonValueKind.Object)
                foreach (var p in apps.EnumerateObject())
                    if (p.Value.ValueKind == System.Text.Json.JsonValueKind.Number) appToday[p.Name] = p.Value.GetInt32();
            readers.Add(new EnrichReader(reader, at, DateTimeOffset.UtcNow - at < TimeSpan.FromMinutes(10), Str("state"),
                Str("current"), Str("currentApp"), Int("igToday") ?? 0, Int("dailyCap"), Int("appVisitCap"), appToday,
                When("restUntil"), When("blockedUntil"), Str("lastError"), Int("hourStart"), Int("hourEnd")));
        }
        // Perfiles por día que la extensión le da a cada app (el de la copia viva; 165 desde el 30/11).
        var perDay = readers.Where(r => r.Alive && r.AppVisitCap > 0).Select(r => r.AppVisitCap!.Value).DefaultIfEmpty(165).Max();

        var result = new List<EnrichBatch>();
        foreach (var b in batches)
        {
            var mine = rows.Where(r => r.FinderBatchId == b.Id).ToList();
            var found = mine.Where(r => r.HasPhone && !HadPhone(r.PhoneSource)).ToList();
            var pending = mine.Count(r => r.FinderStatus == null && (!r.HasPhone || r.HasIg));
            var waitingPlaces = mine.Count(r => !r.HasPhone && r.FinderStatus == "google" && r.PlacesCheckedAt == null);
            var active = mine.Any(r => r.FinderCheckedAt >= since || r.PlacesCheckedAt >= since);
            if (pending == 0 && waitingPlaces == 0 && !active) continue;

            var daily = new List<EnrichDay>();
            for (var i = 0; i < days; i++)
            {
                var d = firstDay.AddDays(i);
                daily.Add(new EnrichDay(d.ToString("yyyy-MM-dd"),
                    mine.Count(r => r.FinderCheckedAt is { } f && Day(f) == d),
                    found.Count(r => r.PhoneSource is "google_places" or "lead"
                        ? r.PlacesCheckedAt is { } p && Day(p) == d
                        : r.FinderCheckedAt is { } f && Day(f) == d)));
            }
            var sources = found.GroupBy(r => EnrichSourceLabel(r.PhoneSource))
                .Select(g => new OutboundGroup(g.Key, g.Count(),
                    g.Count(r => (r.PhoneSource is "google_places" or "lead" ? r.PlacesCheckedAt : r.FinderCheckedAt) >= todayStart)))
                .OrderByDescending(g => g.Total).ThenBy(g => g.Label)
                .ToList();

            result.Add(new EnrichBatch(b.Number, b.ProductKey, names.GetValueOrDefault(b.ProductKey) is { Length: > 0 } n ? n : b.ProductKey,
                b.Dataset, mine.Select(r => r.Competitor).FirstOrDefault(c => !string.IsNullOrEmpty(c)),
                mine.Count, mine.Count(r => !(r.HasPhone && HadPhone(r.PhoneSource))), found.Count,
                mine.Count(r => r.FinderStatus != null), pending, waitingPlaces,
                mine.Count(r => !r.HasPhone && r.FinderStatus != null && !(r.FinderStatus == "google" && r.PlacesCheckedAt == null)),
                pending == 0 ? null : (int)Math.Ceiling(pending / (double)perDay),
                daily, sources, b.CreatedAt));
        }

        var placesToday = await _db.AudienceLeads.AsNoTracking().CountAsync(a => a.PlacesCheckedAt >= todayStart, ct);
        return new EnrichResult(days, result, readers, placesToday, config.GetValue<int?>("Audience:PlacesDailyMax") ?? 100);
    }

    /// <summary>De dónde salió el número que encontró la búsqueda (phone_source de audience_leads).</summary>
    private static string EnrichSourceLabel(string? source) => source switch
    {
        "instagram_bio" => "Bio de Instagram",
        "instagram_link" => "Link de Instagram",
        "web_whatsapp" or "web_tel" => "Su web",
        "google_panel" => "Google",
        "google_places" => "Google Places",
        "lead" => "Ya estaba en leads",
        _ => source ?? "Otro",
    };

    /// <summary>De dónde se trajo el lead, como se lee en la card de outbound.</summary>
    private static string OutboundSourceLabel(LeadSource s) => s switch
    {
        LeadSource.GooglePlaces or LeadSource.ApifyGoogleMaps or LeadSource.ManualMaps => "Google Maps",
        LeadSource.ApifyInstagram or LeadSource.InstagramScraper or LeadSource.ManualInstagram => "Instagram",
        LeadSource.InstagramFollower => "Seguidores de Instagram",
        LeadSource.ApifyMetaAdsLibrary => "Biblioteca de anuncios",
        LeadSource.ApifyFacebookPages => "Facebook",
        LeadSource.BrowserCapture => "Captura del navegador",
        LeadSource.Manual or LeadSource.ManualWhatsApp or LeadSource.ManualWeb => "Carga manual",
        _ => s.ToString(),
    };

    public record BusinessApp(string ProductKey, bool Connected, DateTimeOffset? LastSyncAt, string? Error,
        decimal MrrUsd, int Active, int Trial, int Free, int PastDue, int NewPaid, int Cancelled, double? ChurnPct, double? TrialToPaidPct);
    public record BusinessTotals(decimal MrrUsd, int Active, int Trial, int Free, int NewPaid, int Cancelled);
    public record BusinessDay(string Date, Dictionary<string, decimal> ByProduct);
    public record BusinessResult(int Days, decimal UsdArs, BusinessTotals Totals, List<BusinessApp> Apps, List<BusinessDay> Daily);

    /// <summary>
    /// Negocio por app (tab "Negocio" del Dashboard): MRR en USD, pagos, trials, altas pagas,
    /// bajas, churn y trial→pago del período. Sale de app_tenants / app_metrics_daily, que
    /// llena TenantMetricsWorker con lo que reporta cada app.
    /// <paramref name="chartDays"/> es el rango del gráfico de MRR, aparte del período de las
    /// tarjetas: 0 = desde el primer pago registrado. Ver <see cref="MrrSeries"/>.
    /// </summary>
    [HttpGet("business")]
    public async Task<ActionResult<BusinessResult>> Business(
        [FromServices] SalesHub.Infrastructure.Services.TenantMetricsService metrics,
        [FromQuery] int days = 90, [FromQuery] int? chartDays = null, CancellationToken ct = default)
    {
        if (!CurrentUser.IsAdmin(User)) return Forbid();
        days = Math.Clamp(days, 7, 365);
        var since = DateTimeOffset.UtcNow.AddDays(-days);

        var tenants = await _db.AppTenants.AsNoTracking().Where(t => t.Status != "deleted").ToListAsync(ct);
        var productKeys = (await _db.Products.AsNoTracking().Select(p => p.ProductKey).ToListAsync(ct))
            .Concat(metrics.Sources().Select(s => s.ProductKey))
            .Concat(tenants.Select(t => t.ProductKey))
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct().OrderBy(k => k).ToList();

        var apps = new List<BusinessApp>();
        foreach (var key in productKeys)
        {
            var mine = tenants.Where(t => t.ProductKey == key).ToList();
            SalesHub.Infrastructure.Services.TenantMetricsService.LastSync.TryGetValue(key, out var sync);
            var connected = mine.Count > 0 || sync is { Ok: true };
            var active = mine.Where(t => t.Status == "active").ToList();
            // Pagos al inicio del período: ya habían pagado antes y no estaban dados de baja.
            var paidAtStart = mine.Count(t => t.FirstPaidAt < since && (t.CancelledAt == null || t.CancelledAt >= since));
            var cancelled = mine.Count(t => t.CancelledAt >= since && t.FirstPaidAt != null);
            var trialsStarted = mine.Where(t => t.CreatedAt >= since).ToList();
            apps.Add(new BusinessApp(
                key, connected, sync?.At, sync is { Ok: false } ? sync.Error : null,
                Math.Round(active.Sum(t => metrics.ToUsd(t.MonthlyAmount, t.Currency)), 2),
                active.Count,
                mine.Count(t => t.Status == "trial"),
                // Plan Gratis: cuenta viva que no paga (no es trial ni baja).
                mine.Count(t => t.Status == "free"),
                mine.Count(t => t.Status == "past_due"),
                mine.Count(t => t.FirstPaidAt >= since),
                cancelled,
                paidAtStart > 0 ? Math.Round(100.0 * cancelled / paidAtStart, 1) : null,
                trialsStarted.Count > 0 ? Math.Round(100.0 * trialsStarted.Count(t => t.FirstPaidAt != null) / trialsStarted.Count, 1) : null));
        }

        var daily = await MrrSeries(metrics, tenants, chartDays ?? days, ct);

        var connectedApps = apps.Where(a => a.Connected).ToList();
        return new BusinessResult(days, metrics.UsdArs,
            new BusinessTotals(connectedApps.Sum(a => a.MrrUsd), connectedApps.Sum(a => a.Active), connectedApps.Sum(a => a.Trial), connectedApps.Sum(a => a.Free),
                connectedApps.Sum(a => a.NewPaid), connectedApps.Sum(a => a.Cancelled)),
            apps, daily);
    }

    // Un cobro mensual se da por cubierto unos días más: los débitos y las transferencias no
    // caen exactamente el mismo día cada mes, y sin esto el MRR "parpadea" entre cobros.
    private const int PaidPeriodToleranceDays = 7;

    /// <summary>
    /// Serie de MRR por app para el gráfico. Desde la primera foto diaria de cada app
    /// (app_metrics_daily, existe desde el 09/10/2026) es la foto; si falta un día se repite
    /// la anterior. Antes de eso sale de los cobros reales (app_paid_periods): cada tenant suma
    /// el cobro que cubría ese día (el más reciente si hay más de uno). Los tenants sin cobros
    /// reportados (apps que no mandan "periods", o pagos in-app) suman su cuota entre su primer
    /// pago y su baja. Más de 180 días van de a una semana.
    /// </summary>
    private async Task<List<BusinessDay>> MrrSeries(
        SalesHub.Infrastructure.Services.TenantMetricsService metrics, List<AppTenant> tenants, int chartDays, CancellationToken ct)
    {
        static DateOnly Ar(DateTimeOffset at) => SalesHub.Infrastructure.Services.TenantMetricsService.DateAr(at);
        var today = SalesHub.Infrastructure.Services.TenantMetricsService.TodayAr();

        var periods = (await _db.AppPaidPeriods.AsNoTracking().ToListAsync(ct))
            .GroupBy(p => (p.ProductKey, p.ExternalId))
            .ToDictionary(g => g.Key, g => g
                .Select(p => (From: Ar(p.From), To: Ar(p.To).AddDays(PaidPeriodToleranceDays), p.MonthlyAmount))
                .OrderByDescending(p => p.From).ThenBy(p => p.MonthlyAmount)
                .ToList());
        var paid = tenants.Where(t => t.FirstPaidAt != null)
            .Select(t => new
            {
                t.ProductKey,
                t.Currency,
                From = Ar(t.FirstPaidAt!.Value),
                To = t.CancelledAt is { } c ? Ar(c) : (DateOnly?)null,
                t.MonthlyAmount,
                Periods = periods.GetValueOrDefault((t.ProductKey, t.ExternalId))
            })
            .ToList();

        var from = chartDays > 0
            ? today.AddDays(-(Math.Clamp(chartDays, 7, 3650) - 1))
            : paid.Count > 0 ? paid.Min(p => p.Periods?.Count > 0 ? p.Periods.Min(x => x.From) : p.From) : today.AddDays(-89);
        if (from > today) from = today;

        var snaps = (await _db.AppMetricsDaily.AsNoTracking().ToListAsync(ct))
            .GroupBy(d => d.ProductKey)
            .ToDictionary(g => g.Key, g => g.OrderBy(d => d.Date).ToList());
        var keys = snaps.Keys.Concat(paid.Select(p => p.ProductKey)).Distinct().ToList();

        var step = today.DayNumber - from.DayNumber + 1 > 180 ? 7 : 1;
        var dates = new List<DateOnly>();
        for (var d = today; d >= from; d = d.AddDays(-step)) dates.Add(d);
        dates.Reverse();

        var days = new List<BusinessDay>(dates.Count);
        foreach (var d in dates)
        {
            var byProduct = new Dictionary<string, decimal>();
            foreach (var key in keys)
            {
                var snap = snaps.GetValueOrDefault(key)?.LastOrDefault(s => s.Date <= d);
                if (snap != null) { byProduct[key] = snap.MrrUsd; continue; }
                decimal mrr = 0;
                foreach (var t in paid.Where(p => p.ProductKey == key))
                {
                    decimal amount;
                    if (t.Periods is { Count: > 0 })
                        amount = t.Periods.FirstOrDefault(p => p.From <= d && d < p.To).MonthlyAmount;
                    else
                        amount = t.From <= d && (t.To == null || t.To > d) ? t.MonthlyAmount : 0;
                    mrr += metrics.ToUsd(amount, t.Currency);
                }
                if (mrr > 0) byProduct[key] = Math.Round(mrr, 2);
            }
            days.Add(new BusinessDay(d.ToString("yyyy-MM-dd"), byProduct));
        }
        return days;
    }

    public record BusinessTenant(string ExternalId, string? Name, string Status, string? Plan, decimal MonthlyAmount, string Currency,
        decimal MonthlyUsd, DateTimeOffset? CreatedAt, DateTimeOffset? FirstPaidAt, DateTimeOffset? CancelledAt, DateTimeOffset LastSeenAt);

    /// <summary>
    /// Detalle de una app del tab Negocio (fila desplegable): los tenants que la app reporta como
    /// pagos (active / past_due) con cuándo pagaron por primera vez y cuánto. Sirve para auditar
    /// lo que reporta cada app en /api/hub/tenant-metrics.
    /// </summary>
    [HttpGet("business/{productKey}/tenants")]
    public async Task<ActionResult<List<BusinessTenant>>> BusinessTenants(string productKey,
        [FromServices] SalesHub.Infrastructure.Services.TenantMetricsService metrics, CancellationToken ct = default)
    {
        if (!CurrentUser.IsAdmin(User)) return Forbid();
        var rows = await _db.AppTenants.AsNoTracking()
            .Where(t => t.ProductKey == productKey && (t.Status == "active" || t.Status == "past_due"))
            .ToListAsync(ct);
        return rows
            .OrderByDescending(t => t.FirstPaidAt ?? DateTimeOffset.MinValue)
            .Select(t => new BusinessTenant(t.ExternalId, t.Name, t.Status, t.Plan, t.MonthlyAmount, t.Currency,
                Math.Round(metrics.ToUsd(t.MonthlyAmount, t.Currency), 2), t.CreatedAt, t.FirstPaidAt, t.CancelledAt, t.LastSeenAt))
            .ToList();
    }

    /// <summary>Fuerza la sync de tenants de todas las apps (sin esperar al worker).</summary>
    [HttpPost("business/sync")]
    public async Task<IActionResult> SyncBusiness([FromServices] SalesHub.Infrastructure.Services.TenantMetricsService metrics, CancellationToken ct)
    {
        if (!CurrentUser.IsAdmin(User)) return Forbid();
        await metrics.SyncAllAsync(ct);
        return Ok(SalesHub.Infrastructure.Services.TenantMetricsService.LastSync);
    }

    /// <summary>
    /// Leads de ANUNCIOS por app: Meta Lead Ads (formularios) + WhatsApp Ads (click-to-WhatsApp).
    /// Una fila por producto → alimenta las cards del dashboard con drill-down a /leads filtrado.
    /// </summary>
    [HttpGet("ad-leads")]
    public async Task<IActionResult> AdLeads(CancellationToken ct = default)
    {
        if (!CurrentUser.IsAdmin(User)) return Forbid();

        var adSources = new[] { LeadSource.MetaLeadAd, LeadSource.WhatsAppAd };
        var since7d = DateTimeOffset.UtcNow.AddDays(-7);

        var raw = await _db.Leads.AsNoTracking()
            .Where(l => adSources.Contains(l.Source) && l.ProductKey != "")
            .GroupBy(l => new { l.ProductKey, l.Source })
            .Select(g => new
            {
                g.Key.ProductKey,
                g.Key.Source,
                total = g.Count(),
                last7d = g.Count(l => l.CreatedAt >= since7d),
            })
            .ToListAsync(ct);

        var names = await _db.Products.AsNoTracking()
            .Select(p => new { p.ProductKey, p.DisplayName })
            .ToListAsync(ct);
        var nameByKey = names
            .GroupBy(p => p.ProductKey)
            .ToDictionary(g => g.Key, g => g.First().DisplayName);

        var result = raw
            .GroupBy(r => r.ProductKey)
            .Select(g => new AdLeadsRow(
                g.Key,
                nameByKey.TryGetValue(g.Key, out var dn) && !string.IsNullOrWhiteSpace(dn) ? dn : g.Key,
                g.Where(x => x.Source == LeadSource.MetaLeadAd).Sum(x => x.total),
                g.Where(x => x.Source == LeadSource.WhatsAppAd).Sum(x => x.total),
                g.Sum(x => x.total),
                g.Sum(x => x.last7d)))
            .OrderByDescending(x => x.Total)
            .ToList();

        return Ok(result);
    }

    public record AdLeadsRow(string ProductKey, string DisplayName, int MetaLeadAd, int WhatsAppAd, int Total, int Last7d);

    public record IgFollowAccountStatus(
        Guid AccountId, string Username, bool IsActive, bool IsLoggedIn, bool IsActionBlocked,
        bool IsAwaitingTwoFactor, DateTimeOffset? BlockedUntil, DateTimeOffset? LastLoginAt,
        DateTimeOffset? LastFollowAt, int ActiveCampaigns, int DailyRate, int FollowedToday,
        int Pending, string? LastError, string Status);
    public record IgFollowSummary(
        bool Enabled, int Accounts, int Ok, int Attention, int FollowedToday,
        IEnumerable<IgFollowAccountStatus> Rows);

    /// <summary>
    /// Salud del auto-follow de Instagram por cuenta: si el worker está prendido (flag),
    /// login vivo, bloqueos/2FA, follows de hoy vs. ritmo diario y último follow/error. Sirve
    /// para ver de un vistazo si las cuentas están andando o si alguna se trabó (típico: túnel
    /// de proxy caído → login OK pero 0 follows → status "trabada").
    /// </summary>
    [HttpGet("instagram-follow")]
    public async Task<ActionResult<IgFollowSummary>> InstagramFollow(CancellationToken ct)
    {
        if (!CurrentUser.IsAdmin(User)) return Forbid();

        var enabled = await _db.IsFlagOnAsync("instagram", true, ct);
        var todayUtc = DateTimeOffset.UtcNow.Date;
        var staleCutoff = DateTimeOffset.UtcNow.AddHours(-26); // margen sobre ventana 10-22h + noche

        var accounts = await _db.InstagramAccounts
            .Where(a => a.IsActive)
            .OrderBy(a => a.Username)
            .ToListAsync(ct);
        var campaigns = await _db.InstagramFollowCampaigns.ToListAsync(ct);

        var followedToday = await _db.InstagramFollowActions
            .Where(a => a.Status == InstagramFollowActionStatus.Done
                     && a.ExecutedAt != null && a.ExecutedAt >= todayUtc)
            .GroupBy(a => a.InstagramAccountId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct);

        var pending = await _db.InstagramFollowActions
            .Where(a => a.Status == InstagramFollowActionStatus.Pending)
            .GroupBy(a => a.InstagramAccountId)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct);

        // Último error por cuenta: ordenamos en SQL y reducimos en memoria (GroupBy+First no
        // traduce confiable en Npgsql).
        var recentFailed = await _db.InstagramFollowActions
            .Where(a => a.Status == InstagramFollowActionStatus.Failed && a.ErrorMessage != null)
            .OrderByDescending(a => a.ExecutedAt ?? a.EnqueuedAt)
            .Take(200)
            .Select(a => new { a.InstagramAccountId, a.ErrorMessage })
            .ToListAsync(ct);
        var lastErrorByAccount = recentFailed
            .GroupBy(a => a.InstagramAccountId)
            .ToDictionary(g => g.Key, g => g.First().ErrorMessage);

        var rows = accounts.Select(a =>
        {
            var mine = campaigns.Where(c => c.InstagramAccountId == a.Id).ToList();
            var active = mine.Where(c => c.IsActive).ToList();
            var lastFollow = mine.Where(c => c.LastFollowAt != null)
                .Select(c => c.LastFollowAt).DefaultIfEmpty(null).Max();
            var todayCount = followedToday.GetValueOrDefault(a.Id);

            string status =
                !enabled ? "off"
                : a.IsAwaitingTwoFactor ? "2fa"
                : a.IsActionBlocked ? "blocked"
                : !a.IsLoggedIn ? "logged_out"
                : active.Count == 0 ? "idle"
                : (todayCount == 0 && (lastFollow == null || lastFollow < staleCutoff)) ? "stale"
                : "ok";

            return new IgFollowAccountStatus(
                a.Id, a.Username, a.IsActive, a.IsLoggedIn, a.IsActionBlocked,
                a.IsAwaitingTwoFactor, a.BlockedUntil, a.LastLoginAt, lastFollow,
                active.Count, active.Sum(c => c.DailyRate), todayCount,
                pending.GetValueOrDefault(a.Id),
                // Deslogueada por un login que IG rechazó: ese motivo explica más que el último follow fallido.
                (!a.IsLoggedIn && a.LastLoginError != null ? "Login: " + a.LastLoginError : null)
                    ?? lastErrorByAccount.GetValueOrDefault(a.Id),
                status);
        }).ToList();

        var attention = rows.Count(r => r.Status is "2fa" or "blocked" or "logged_out" or "stale");
        return new IgFollowSummary(
            enabled, rows.Count, rows.Count(r => r.Status == "ok"), attention,
            rows.Sum(r => r.FollowedToday), rows);
    }

    [HttpGet("admin")]
    public async Task<ActionResult<GlobalMetrics>> Admin(CancellationToken ct)
    {
        if (!CurrentUser.IsAdmin(User)) return Forbid();
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var since7d = now.AddDays(-7);

        var totalLeads = await _db.Leads.CountAsync(ct);
        var leadsToday = await _db.Leads.CountAsync(l => l.CreatedAt >= today.ToDateTime(TimeOnly.MinValue), ct);
        var leadsSent7d = await _db.Leads.CountAsync(l => l.SentAt >= since7d, ct);
        var leadsReplied7d = await _db.Leads.CountAsync(l => l.FirstReplyAt >= since7d, ct);
        var leadsClosed7d = await _db.Leads.CountAsync(l => l.ClosedAt >= since7d && l.Status == LeadStatus.Closed, ct);

        var byProduct = await _db.Leads.GroupBy(l => l.ProductKey).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var bySource = await _db.Leads.GroupBy(l => l.Source).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key.ToString(), x => x.Count, ct);

        var sellers = await _db.Sellers.Include(s => s.EvolutionInstance).ToListAsync(ct);
        var rows = new List<SellerMetricRow>();
        foreach (var s in sellers.Where(s => s.Role == SellerRole.Seller))
        {
            rows.Add(await BuildRowAsync(s, today, ct));
        }
        return new GlobalMetrics(totalLeads, leadsToday, leadsSent7d, leadsReplied7d, leadsClosed7d, byProduct, bySource, rows);
    }

    public record DailyActivity(string Date, int Total, Dictionary<string, int> ByProduct, Dictionary<string, int> ByStatus);
    public record SellerActivity(
        Guid SellerId, string DisplayName, string Email, string InstanceStatus, bool SendingEnabled,
        int Total, int Total7d, int TodayCount, int YesterdayCount,
        Dictionary<string, int> TopProducts, List<DailyActivity> Daily);

    [HttpGet("sellers/activity")]
    public async Task<ActionResult<IEnumerable<SellerActivity>>> SellersActivity(
        [FromQuery] int days = 14, CancellationToken ct = default)
    {
        if (!CurrentUser.IsAdmin(User)) return Forbid();
        days = Math.Clamp(days, 1, 60);

        var sellers = await _db.Sellers.AsNoTracking()
            .Include(s => s.EvolutionInstance)
            .Where(s => s.IsActive)
            .OrderBy(s => s.DisplayName)
            .ToListAsync(ct);

        var now = DateTimeOffset.UtcNow;
        var todayLocal = DateOnly.FromDateTime(now.UtcDateTime);
        var since = todayLocal.AddDays(-(days - 1)).ToDateTime(TimeOnly.MinValue);
        var sinceOffset = new DateTimeOffset(since, TimeSpan.Zero);

        // Pull all leads in window for active sellers in one shot, then group in-memory.
        // The dataset is bounded (sellers × days × leads-per-day, typically < 5k rows) so this is fine.
        var sellerIds = sellers.Select(s => s.Id).ToList();
        var leads = await _db.Leads.AsNoTracking()
            .Where(l => l.SellerId != null && sellerIds.Contains(l.SellerId!.Value)
                     && (l.AssignedAt ?? l.CreatedAt) >= sinceOffset)
            .Select(l => new
            {
                l.SellerId,
                l.ProductKey,
                l.Status,
                Stamp = l.AssignedAt ?? l.CreatedAt
            })
            .ToListAsync(ct);

        var rows = new List<SellerActivity>();
        foreach (var s in sellers)
        {
            var mine = leads.Where(l => l.SellerId == s.Id).ToList();

            var byDay = new List<DailyActivity>();
            for (var i = 0; i < days; i++)
            {
                var d = todayLocal.AddDays(-i);
                var dStart = new DateTimeOffset(d.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                var dEnd = dStart.AddDays(1);
                var dayLeads = mine.Where(l => l.Stamp >= dStart && l.Stamp < dEnd).ToList();
                var byProduct = dayLeads.GroupBy(l => l.ProductKey).ToDictionary(g => g.Key, g => g.Count());
                var byStatus = dayLeads.GroupBy(l => l.Status.ToString()).ToDictionary(g => g.Key, g => g.Count());
                byDay.Add(new DailyActivity(d.ToString("yyyy-MM-dd"), dayLeads.Count, byProduct, byStatus));
            }

            var todayCount = byDay.FirstOrDefault(d => d.Date == todayLocal.ToString("yyyy-MM-dd"))?.Total ?? 0;
            var yesterdayCount = byDay.FirstOrDefault(d => d.Date == todayLocal.AddDays(-1).ToString("yyyy-MM-dd"))?.Total ?? 0;
            var total7d = byDay.Take(7).Sum(d => d.Total);
            var topProducts = mine.GroupBy(l => l.ProductKey)
                .Select(g => new { Key = g.Key, Count = g.Count() })
                .OrderByDescending(x => x.Count).Take(3)
                .ToDictionary(x => x.Key, x => x.Count);

            rows.Add(new SellerActivity(
                s.Id, s.DisplayName, s.Email,
                s.EvolutionInstance?.Status.ToString() ?? "no_instance",
                s.SendingEnabled,
                mine.Count, total7d, todayCount, yesterdayCount,
                topProducts, byDay));
        }
        return rows;
    }

    public record OutboxItemDto(
        Guid Id, Guid LeadId, string LeadName, string ProductKey, string? ProductName,
        string WhatsappPhone, string Message, OutboxStatus Status,
        DateTimeOffset ScheduledAt, DateTimeOffset? SentAt, int Attempts, string? Error,
        string? SearchCategory, bool HasMedia, string? MediaMimeType, string? City,
        /// <summary>
        /// Hora estimada real de envío considerando la config del seller (cap diario, ventana
        /// horaria, warmup, skip-day, jitter entre mensajes). Null si el envío está pausado
        /// (SendingEnabled=false o instancia no conectada) — en ese caso no se puede proyectar.
        /// </summary>
        DateTimeOffset? ProjectedAt);

    [HttpGet("outbox")]
    public async Task<ActionResult<IEnumerable<OutboxItemDto>>> Outbox(
        [FromQuery] OutboxStatus? status, [FromQuery] int limit = 100,
        [FromQuery] string? order = null, CancellationToken ct = default)
    {
        var id = CurrentUser.Id(User);
        // Misma whitelist del seller que aplica el OutboxSender al enviar. Sin esto, el
        // dashboard mostraba rows que en realidad nunca van a salir (porque el sender los
        // skipea), confundiendo al seller. Aplica sólo a rows Scheduled — los Sent/Failed
        // históricos se ven igual independiente de la whitelist actual.
        var sellerVerticals = await _db.Sellers.AsNoTracking()
            .Where(s => s.Id == id)
            .Select(s => s.VerticalsWhitelist)
            .FirstOrDefaultAsync(ct);
        var hasWhitelist = sellerVerticals is { Count: > 0 };

        var q = _db.Outbox.AsNoTracking()
            .Include(o => o.Lead).ThenInclude(l => l!.Product)
            .Include(o => o.MediaAsset)
            .Where(o => o.SellerId == id);
        if (status is not null) q = q.Where(o => o.Status == status);
        if (hasWhitelist)
        {
            q = q.Where(o => o.Status != OutboxStatus.Scheduled
                          || (o.Lead != null && sellerVerticals!.Contains(o.Lead.ProductKey)));
        }
        // order=upcoming → próximos primero (asc por ScheduledAt). Default = desc por última actividad.
        q = order == "upcoming"
            ? q.OrderBy(o => o.ScheduledAt)
            : q.OrderByDescending(o => o.SentAt ?? o.ScheduledAt);
        q = q.Take(Math.Min(limit, 500));
        var rows = await q.ToListAsync(ct);

        // Proyección de hora real de envío sólo para upcoming/Scheduled — para el resto
        // (Sent, Failed, Cancelled) la hora real es SentAt o no aplica.
        Dictionary<Guid, DateTimeOffset> projections = new();
        if (order == "upcoming" && rows.Count > 0 && rows.Any(o => o.Status == OutboxStatus.Scheduled))
        {
            var seller = await _db.Sellers.AsNoTracking()
                .Include(s => s.EvolutionInstance)
                .FirstOrDefaultAsync(s => s.Id == id, ct);
            if (seller is not null)
            {
                projections = await ProjectDispatchesAsync(seller, rows, ct);
            }
        }

        return rows.Select(o => new OutboxItemDto(
            o.Id, o.LeadId, o.Lead?.Name ?? "—", o.Lead?.ProductKey ?? "",
            o.Lead?.Product?.DisplayName, o.WhatsappPhone, o.Message,
            o.Status, o.ScheduledAt, o.SentAt, o.Attempts, o.Error,
            o.Lead?.SearchCategory, o.MediaAssetId is not null,
            o.MediaAsset?.MimeType, o.Lead?.City,
            projections.TryGetValue(o.Id, out var p) ? p : (DateTimeOffset?)null)).ToList();
    }

    /// <summary>
    /// Simula el OutboxSender hacia adelante para estimar a qué hora real va a salir cada
    /// item Scheduled. Considera:
    ///   - ventana horaria del seller (ActiveHoursStart/End en su timezone)
    ///   - cap diario con warmup ramp (ISendScheduler.ComputeTodayCap)
    ///   - skip-day determinístico (ISendScheduler.IsSkipDay)
    ///   - jitter entre mensajes (promedio de DelayMin/Max)
    ///   - ScheduledAt como piso (el item nunca sale antes de su scheduled)
    /// No considera (deliberadamente, para mantener la proyección simple):
    ///   - burst pauses
    ///   - ventana horaria por producto (asume seller-wide)
    ///   - typing/recording overhead (segundos, negligible vs. jitter de minutos)
    ///   - reintentos
    /// Devuelve {} si el seller no puede mandar (SendingEnabled=false o instancia
    /// no conectada) — el frontend muestra "envío pausado".
    /// </summary>
    private async Task<Dictionary<Guid, DateTimeOffset>> ProjectDispatchesAsync(
        Seller seller, List<MessageOutbox> items, CancellationToken ct)
    {
        var result = new Dictionary<Guid, DateTimeOffset>();
        if (!seller.SendingEnabled) return result;
        if (seller.EvolutionInstance is null || seller.EvolutionInstance.Status != InstanceStatus.Connected)
            return result;

        var tz = SafeTz(seller.Timezone);
        var nowUtc = DateTimeOffset.UtcNow;
        var nowLocal = TimeZoneInfo.ConvertTime(nowUtc, tz).DateTime;

        // Promedio del jitter entre mensajes — la mejor estimación lineal sin RNG.
        var avgDelaySec = Math.Max(1, (seller.DelayMinSeconds + seller.DelayMaxSeconds) / 2);

        var day = DateOnly.FromDateTime(nowLocal);
        var sentToday = await _db.Outbox.CountAsync(o =>
            o.SellerId == seller.Id && o.Status == OutboxStatus.Sent
            && o.SentAt != null
            && o.SentAt.Value >= day.ToDateTime(TimeOnly.MinValue)
            && o.SentAt.Value < day.AddDays(1).ToDateTime(TimeOnly.MinValue), ct);

        // Avanzar el día si hoy es skip-day o ya pasamos la ventana / cap.
        DateTime dayStart = day.ToDateTime(new TimeOnly(seller.ActiveHoursStart, 0));
        DateTime dayEnd = day.ToDateTime(new TimeOnly(seller.ActiveHoursEnd, 0));
        int cap = _scheduler.ComputeTodayCap(seller, day);
        DateTime cursor = nowLocal < dayStart ? dayStart : nowLocal;

        void RollToNextValidDay()
        {
            do
            {
                day = day.AddDays(1);
            } while (_scheduler.IsSkipDay(seller, day));
            dayStart = day.ToDateTime(new TimeOnly(seller.ActiveHoursStart, 0));
            dayEnd = day.ToDateTime(new TimeOnly(seller.ActiveHoursEnd, 0));
            cap = _scheduler.ComputeTodayCap(seller, day);
            sentToday = 0;
            cursor = dayStart;
        }

        if (_scheduler.IsSkipDay(seller, day) || cursor >= dayEnd || sentToday >= cap)
            RollToNextValidDay();

        foreach (var o in items)
        {
            if (o.Status != OutboxStatus.Scheduled) continue;

            // Piso: el item no puede salir antes de su ScheduledAt (en hora local del seller).
            var schedLocal = TimeZoneInfo.ConvertTime(o.ScheduledAt, tz).DateTime;
            if (schedLocal > cursor) cursor = schedLocal;

            // Si caímos fuera de ventana o sobrepasamos cap, rolleamos a próximo día válido,
            // pero respetando que el ScheduledAt del item podría estar todavía adelante.
            while (sentToday >= cap || cursor >= dayEnd)
            {
                RollToNextValidDay();
                if (schedLocal > cursor) cursor = schedLocal;
            }

            if (cursor < dayStart) cursor = dayStart;

            result[o.Id] = TimeZoneInfo.ConvertTimeToUtc(
                DateTime.SpecifyKind(cursor, DateTimeKind.Unspecified), tz);
            sentToday++;
            cursor = cursor.AddSeconds(avgDelaySec);
        }
        return result;
    }

    private static TimeZoneInfo SafeTz(string id)
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch { return TimeZoneInfo.Utc; }
    }

    [HttpGet("seller/{id:guid}")]
    public async Task<ActionResult<SellerDashboard>> ForSeller(Guid id, CancellationToken ct)
    {
        if (!CurrentUser.IsAdmin(User) && CurrentUser.Id(User) != id) return Forbid();
        return await BuildSellerDashboardAsync(id, ct);
    }

    [HttpGet("me")]
    public async Task<ActionResult<SellerDashboard>> Me(CancellationToken ct)
    {
        var id = CurrentUser.Id(User);
        return await BuildSellerDashboardAsync(id, ct);
    }

    private async Task<ActionResult<SellerDashboard>> BuildSellerDashboardAsync(Guid id, CancellationToken ct)
    {
        var seller = await _db.Sellers.Include(s => s.EvolutionInstance).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (seller is null) return NotFound();
        var today = DateOnly.FromDateTime(DateTimeOffset.UtcNow.UtcDateTime);
        var row = await BuildRowAsync(seller, today, ct);
        var todayStart = today.ToDateTime(TimeOnly.MinValue);
        var active = await _db.Leads.AsNoTracking()
            .Include(l => l.Product)
            .Where(l => l.SellerId == id && l.Status != LeadStatus.Closed && l.Status != LeadStatus.Lost)
            .OrderByDescending(l => l.AssignedAt)
            .Take(200)
            .ToListAsync(ct);
        // "En cola" cuenta LEADS en estado Queued, no filas de outbox (varias por
        // lead). Así Asignados + En cola + Enviados particionan limpio. El conteo
        // de mensajes de outbox sigue disponible en /dashboard/outbox.
        // Respetamos la whitelist del seller: si el producto del lead no está en
        // la whitelist el sender lo skipea, así que no debe contar como "En cola".
        var queuedQ = _db.Leads.Where(l => l.SellerId == id && l.Status == LeadStatus.Queued);
        if (seller.VerticalsWhitelist is { Count: > 0 })
        {
            var wl = seller.VerticalsWhitelist;
            queuedQ = queuedQ.Where(l => wl.Contains(l.ProductKey));
        }
        var queued = await queuedQ.CountAsync(ct);
        var leads = active.Select(l => new LeadDto(
            l.Id, l.ProductKey, l.Product?.DisplayName, l.Source, l.Name, l.City, l.Province,
            l.WhatsappPhone, l.Website, l.InstagramHandle, l.FacebookUrl, l.Rating, l.TotalReviews,
            l.Score, l.Status, l.SellerId, seller.DisplayName, l.RenderedMessage, l.WhatsappLink,
            l.AssignedAt, l.SentAt, l.FirstReplyAt, l.Notes, l.CreatedAt,
            l.SearchCategory, l.SearchQuery)).ToList();
        return new SellerDashboard(row, leads, queued, row.TodaySent, row.TodayCap);
    }

    private async Task<SellerMetricRow> BuildRowAsync(Seller s, DateOnly today, CancellationToken ct)
    {
        var dayStart = today.ToDateTime(TimeOnly.MinValue);
        var dayEnd = today.AddDays(1).ToDateTime(TimeOnly.MinValue);
        // "Asignados" = leads actualmente asignados sin encolar/enviar. Sin el filtro
        // de estado contaba todo (incluido Sent/Closed/Lost) y no reconciliaba.
        var assigned = await _db.Leads.CountAsync(l => l.SellerId == s.Id && l.Status == LeadStatus.Assigned, ct);
        // Enviados, respuestas y ganados son de quien originó el lead: si la cold caller lo llevó
        // a demo y se lo pasó a otro, el ganado sigue siendo de ella y no del que dio la demo.
        var credited = _db.Leads.Where(l => (l.OriginSellerId ?? l.SellerId) == s.Id);
        var sent = await credited.CountAsync(l => l.SentAt != null, ct);
        var replied = await credited.CountAsync(l => l.FirstReplyAt != null, ct);
        var closed = await credited.CountAsync(l => l.Status == LeadStatus.Closed, ct);
        var nowAr = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(-3));
        var monthStart = new DateTimeOffset(nowAr.Year, nowAr.Month, 1, 0, 0, 0, nowAr.Offset);
        var closedThisMonth = await credited.CountAsync(l => l.Status == LeadStatus.Closed && l.ClosedAt >= monthStart, ct);
        // "Enviados hoy" = leads distintos contactados hoy. Lead.SentAt lo setean
        // tanto el envío manual como el OutboxSender, así que basta contar leads
        // (antes se sumaba además las filas de outbox → doble conteo).
        var dayStartOffset = new DateTimeOffset(dayStart, TimeSpan.Zero);
        var dayEndOffset = new DateTimeOffset(dayEnd, TimeSpan.Zero);
        var todaySent = await _db.Leads.CountAsync(l => l.SellerId == s.Id
            && l.SentAt != null && l.SentAt >= dayStartOffset && l.SentAt < dayEndOffset, ct);
        return new SellerMetricRow(
            s.Id, s.DisplayName, assigned, sent, replied, closed,
            sent == 0 ? 0 : Math.Round((double)replied / sent, 3),
            sent == 0 ? 0 : Math.Round((double)closed / sent, 3),
            _scheduler.ComputeTodayCap(s, today), todaySent,
            s.EvolutionInstance?.Status.ToString() ?? "no_instance", s.SendingEnabled, closedThisMonth, s.IsActive);
    }
}
