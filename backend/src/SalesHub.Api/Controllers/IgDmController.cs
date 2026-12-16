using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SalesHub.Core.Domain.Entities;
using SalesHub.Core.Domain.Enums;
using SalesHub.Infrastructure.Instagram;
using SalesHub.Infrastructure.Persistence;

namespace SalesHub.Api.Controllers;

/// <summary>
/// DMs por Instagram de cada app: la configuración del plan (quién manda, tope o rampa semanal,
/// horario, pausas, textos, seguidores) y el reparto para la extensión de Chrome. Cuando manda un
/// celular, el reparto lo hace <see cref="IgOutreachCoordinator"/> por /api/bridge/ig; las reglas
/// del plan (<see cref="IgOutreachPlan"/>) son las mismas para los dos caminos.
/// </summary>
[ApiController]
[Route("api/ig-dm")]
[Authorize]
public class IgDmController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly IgOutreachCoordinator _coordinator;
    private readonly IgDeviceActivity _activity;
    private readonly ILogger<IgDmController> _log;
    private readonly SalesHub.Infrastructure.Options.JwtOptions _jwt;

    public IgDmController(ApplicationDbContext db, IgOutreachCoordinator coordinator, IgDeviceActivity activity, ILogger<IgDmController> log,
        Microsoft.Extensions.Options.IOptions<SalesHub.Infrastructure.Options.JwtOptions> jwt)
    {
        _db = db; _coordinator = coordinator; _activity = activity; _log = log; _jwt = jwt.Value;
    }

    /// <summary>
    /// "next" y "result" los usa también la extensión de Chrome de la Mac (el lector), que no tiene sesión de
    /// SalesHub: se autentica con la misma clave fija de Públicos (X-Audience-Key). La sesión vence a los 7 días
    /// y los DMs se cortaban hasta que alguien volviera a entrar.
    /// </summary>
    private bool CallerOk()
    {
        if (User.Identity?.IsAuthenticated == true) return true;
        var expected = System.Text.Encoding.UTF8.GetBytes(SalesHub.Infrastructure.Services.AudienceLeadService.IngestKey(_jwt.SigningKey));
        var given = System.Text.Encoding.UTF8.GetBytes(Request.Headers[AudienceController.KeyHeader].ToString());
        return given.Length == expected.Length && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(given, expected);
    }

    private static string Norm(string? u) => IgOutreachPlan.Norm(u);

    public record SettingsDto(
        string ProductKey, string DisplayName, bool Enabled, string? AccountUsername, string? DefaultAccount,
        int DailyCap, int MinGapMinutes, int MaxGapMinutes, int FromHour, int ToHour, string Template,
        DateTimeOffset? PausedUntil, string? PausedReason, int SentToday, int Pending, bool RepliesToConversations,
        // Plan: quién manda y la rampa.
        string Sender, Guid? DeviceId, string? ColdRamp, DateOnly? RampStartedOn, int Week, int CapToday,
        DateTimeOffset? ThrottledUntil,
        // Seguidores.
        bool FollowersEnabled, string? FollowerRamp, string FollowerTemplate, string? FollowerExclude,
        int FollowerCapToday, int FollowerSentToday, int FollowersPending, int FollowersTotal, DateTimeOffset? FollowerScanAt,
        // Qué le contestamos al celular la última vez que preguntó por Instagram.
        DateTimeOffset? DeviceAskedAt, string? DeviceStatus, string? DeviceAppVersion,
        // Cola de follow.
        int FollowCap, int FollowedToday, DateTimeOffset? FollowBlockedUntil, int FollowFromHour, int FollowToHour,
        int FollowerFromHour, int FollowerToHour);

    [HttpGet("settings")]
    public async Task<ActionResult<List<SettingsDto>>> GetSettings(CancellationToken ct)
    {
        if (!CurrentUser.IsAdmin(User)) return Forbid();
        var now = DateTimeOffset.UtcNow;
        var dayStart = IgOutreachPlan.ArDayStart(now);
        var products = await _db.Products.AsNoTracking()
            .Where(p => p.Active && p.ProductKey != "").OrderBy(p => p.DisplayName).ToListAsync(ct);
        var all = await _db.IgDmSettings.AsNoTracking().ToDictionaryAsync(s => s.ProductKey, ct);
        var sent = await _db.Leads.AsNoTracking().Where(l => l.IgDmSentAt >= dayStart)
            .GroupBy(l => l.ProductKey).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var followed = await _db.Leads.AsNoTracking().Where(l => l.IgFollowedAt >= dayStart && l.IgFollowStatus == "followed")
            .GroupBy(l => l.ProductKey).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var pending = await IgOutreachPlan.ColdQueue(_db.Leads.AsNoTracking())
            .GroupBy(l => l.ProductKey).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var followers = await _db.IgFollowers.AsNoTracking()
            .GroupBy(f => f.ProductKey)
            .Select(g => new
            {
                g.Key,
                Total = g.Count(),
                Pending = g.Count(f => f.DmSentAt == null && f.Error == null && f.SkippedReason == null),
                SentToday = g.Count(f => f.DmSentAt >= dayStart),
            })
            .ToDictionaryAsync(x => x.Key, ct);

        return products.Select(p =>
        {
            var s = all.GetValueOrDefault(p.ProductKey) ?? new IgDmSettings { ProductKey = p.ProductKey };
            var official = _coordinator.OfficialAccount(p.ProductKey);
            var f = followers.GetValueOrDefault(p.ProductKey);
            var followerSent = f?.SentToday ?? 0;
            var paused = s.PausedUntil > now;
            var device = s.Sender == IgDmSettings.SenderDevice ? _activity.Get(s.DeviceId) : null;
            return new SettingsDto(p.ProductKey, p.DisplayName, s.Enabled, s.AccountUsername, official?.Username,
                s.DailyCap, s.MinGapMinutes, s.MaxGapMinutes, s.FromHour, s.ToHour, s.Template,
                paused ? s.PausedUntil : null, paused ? s.PausedReason : null,
                // Todo DM a un seguidor también marca su lead: lo que queda es lo que salió en frío.
                Math.Max(0, sent.GetValueOrDefault(p.ProductKey) - followerSent), pending.GetValueOrDefault(p.ProductKey), official is not null,
                s.Sender, s.DeviceId, s.ColdRamp, s.RampStartedOn, IgOutreachPlan.WeekOf(s, now), IgOutreachPlan.ColdCapToday(s, now),
                IgOutreachPlan.IsThrottled(s, now) ? s.ThrottledUntil : null,
                s.FollowersEnabled, s.FollowerRamp, s.FollowerTemplate, s.FollowerExclude,
                IgOutreachPlan.FollowerCapToday(s, now), followerSent, f?.Pending ?? 0, f?.Total ?? 0, s.FollowerScanAt,
                device?.At, device?.Text, device?.AppVersion,
                s.FollowCap, followed.GetValueOrDefault(p.ProductKey), s.FollowBlockedUntil > now ? s.FollowBlockedUntil : null,
                s.FollowFromHour, s.FollowToHour, s.FollowerFromHour, s.FollowerToHour);
        }).ToList();
    }

    /// <summary>
    /// <paramref name="Sender"/> null = cliente viejo que no conoce el plan nuevo: se guarda solo lo
    /// de antes y no se toca quién manda, la rampa ni los seguidores.
    /// </summary>
    public record SaveSettingsRequest(
        bool Enabled, string? AccountUsername, int DailyCap, int MinGapMinutes, int MaxGapMinutes,
        int FromHour, int ToHour, string? Template, bool ClearPause = false,
        string? Sender = null, Guid? DeviceId = null, string? ColdRamp = null, bool RestartRamp = false,
        bool FollowersEnabled = false, string? FollowerRamp = null, string? FollowerTemplate = null, string? FollowerExclude = null,
        int? FollowCap = null, int? FollowFromHour = null, int? FollowToHour = null,
        int? FollowerFromHour = null, int? FollowerToHour = null);

    [HttpPut("settings/{productKey}")]
    public async Task<IActionResult> SaveSettings(string productKey, [FromBody] SaveSettingsRequest r, CancellationToken ct)
    {
        if (!CurrentUser.IsAdmin(User)) return Forbid();
        if (!await _db.Products.AnyAsync(p => p.ProductKey == productKey, ct)) return NotFound();
        if (r.DailyCap is < 0 or > 100) return BadRequest(new { error = "El tope diario va de 0 a 100" });
        if (r.MinGapMinutes < 1 || r.MaxGapMinutes < r.MinGapMinutes || r.MaxGapMinutes > 240)
            return BadRequest(new { error = "La pausa va de 1 a 240 minutos y la mínima no puede ser mayor que la máxima" });
        if (r.FromHour is < 0 or > 23 || r.ToHour is < 1 or > 24 || r.FromHour >= r.ToHour)
            return BadRequest(new { error = "Horario inválido: el 'desde' tiene que ser menor que el 'hasta'" });

        var now = DateTimeOffset.UtcNow;
        var s = await _db.IgDmSettings.FirstOrDefaultAsync(x => x.ProductKey == productKey, ct);
        if (s is null) { s = new IgDmSettings { ProductKey = productKey }; _db.IgDmSettings.Add(s); }
        var accountBefore = Norm(_coordinator.AccountOf(s));
        var deviceBefore = s.Sender == IgDmSettings.SenderDevice ? s.DeviceId : null;

        s.AccountUsername = string.IsNullOrWhiteSpace(r.AccountUsername) ? null : Norm(r.AccountUsername);
        s.DailyCap = r.DailyCap;
        s.MinGapMinutes = r.MinGapMinutes;
        s.MaxGapMinutes = r.MaxGapMinutes;
        s.FromHour = r.FromHour;
        s.ToHour = r.ToHour;
        s.Template = (r.Template ?? "").Trim();
        if (r.FollowCap is < 0 or > 100) return BadRequest(new { error = "Los follows por día van de 0 a 100" });
        if (r.FollowCap is { } followCap) s.FollowCap = followCap;
        if (r.FollowFromHour is { } ff && r.FollowToHour is { } ft)
        {
            if (ff is < 0 or > 23 || ft is < 1 or > 24 || ff >= ft)
                return BadRequest(new { error = "Horario de follows inválido: el 'desde' tiene que ser menor que el 'hasta'" });
            s.FollowFromHour = ff;
            s.FollowToHour = ft;
        }
        if (r.FollowerFromHour is { } nf && r.FollowerToHour is { } nt)
        {
            if (nf is < 0 or > 23 || nt is < 1 or > 24 || nf >= nt)
                return BadRequest(new { error = "Horario de bienvenidas inválido: el 'desde' tiene que ser menor que el 'hasta'" });
            s.FollowerFromHour = nf;
            s.FollowerToHour = nt;
        }

        if (r.Sender is not null)
        {
            if (r.Sender is not (IgDmSettings.SenderExtension or IgDmSettings.SenderDevice))
                return BadRequest(new { error = "Quién manda tiene que ser la extensión o un celular" });
            if (!IgOutreachPlan.TryParseRamp(r.ColdRamp, 100, out var coldRamp, out var rampError))
                return BadRequest(new { error = rampError });
            if (!IgOutreachPlan.TryParseRamp(r.FollowerRamp, 150, out var followerRamp, out rampError))
                return BadRequest(new { error = rampError });

            var byDevice = r.Sender == IgDmSettings.SenderDevice;
            if (byDevice)
            {
                if (r.DeviceId is null || !await _db.Devices.AnyAsync(d => d.Id == r.DeviceId, ct))
                    return BadRequest(new { error = "Elegí el celular que manda" });
                // El Instagram del celular tiene una sola cuenta activa: un celular, una app.
                if (await _db.IgDmSettings.AnyAsync(x => x.ProductKey != productKey
                        && x.Sender == IgDmSettings.SenderDevice && x.DeviceId == r.DeviceId, ct))
                    return BadRequest(new { error = "Ese celular ya manda Instagram para otra app: va un celular por cuenta" });
            }
            var followerTemplate = (r.FollowerTemplate ?? "").Trim();
            if (r.FollowersEnabled)
            {
                if (followerTemplate.Length == 0) return BadRequest(new { error = "Falta el texto para los seguidores" });
                if (followerRamp.Length == 0) return BadRequest(new { error = "Falta cuántos seguidores por día (la rampa de seguidores)" });
            }

            // Seguidores con la extensión: al prenderlo, la primera lectura es la foto inicial (los que ya estaban no reciben nada).
            if (r.FollowersEnabled && !byDevice && !IgOutreachPlan.ExtensionFollowers(s))
            {
                s.FollowerBaselineAt = null;
                s.NextFollowerScanAt = now;
            }
            s.Sender = r.Sender;
            s.DeviceId = byDevice ? r.DeviceId : null;
            s.ColdRamp = IgOutreachPlan.FormatRamp(coldRamp);
            s.FollowerRamp = IgOutreachPlan.FormatRamp(followerRamp);
            s.FollowersEnabled = r.FollowersEnabled;
            s.FollowerTemplate = followerTemplate;
            s.FollowerExclude = string.IsNullOrWhiteSpace(r.FollowerExclude) ? null : r.FollowerExclude.Trim();

            // La semana 1 arranca el día que se carga la rampa (o cuando piden volver a empezar).
            var hasRamp = coldRamp.Length > 0 || followerRamp.Length > 0;
            if (!hasRamp) s.RampStartedOn = null;
            else if (s.RampStartedOn is null || r.RestartRamp) s.RampStartedOn = IgOutreachPlan.ArToday(now);
        }

        // Con la extensión hace falta el texto en frío aunque mande a seguidores: la misma cola reparte los dos.
        var hasText = s.Template.Length > 0 || (s.Sender == IgDmSettings.SenderDevice && s.FollowersEnabled && s.FollowerTemplate.Length > 0);
        if (r.Enabled && !hasText)
            return BadRequest(new { error = "Para prenderlo falta el texto del DM" });
        if (r.Enabled && string.IsNullOrWhiteSpace(_coordinator.AccountOf(s)))
            return BadRequest(new { error = "Para prenderlo falta la cuenta de Instagram que manda" });
        if (r.Enabled && s.Sender == IgDmSettings.SenderDevice && s.DeviceId is null)
            return BadRequest(new { error = "Para prenderlo falta elegir el celular que manda" });
        s.Enabled = r.Enabled;

        // Cambió la cuenta o el celular: hay que volver a confirmar que el Instagram del celular es el de la app.
        var deviceNow = s.Sender == IgDmSettings.SenderDevice ? s.DeviceId : null;
        if (accountBefore != Norm(_coordinator.AccountOf(s)) || deviceBefore != deviceNow) s.AccountVerifiedOn = null;

        if (r.ClearPause) { s.PausedUntil = null; s.PausedReason = null; s.ConsecutiveFailures = 0; }
        s.UpdatedAt = now;
        await _db.SaveChangesAsync(ct);
        return Ok();
    }

    // ── Extensión de Chrome ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Respuesta de "next": un DM para mandar, o cuántos segundos esperar y por qué. SwitchTo = otra cuenta de
    /// Instagram que tiene un DM listo para salir ya: la extensión cambia sola a esa cuenta y vuelve a preguntar.
    /// </summary>
    public record NextDm(Guid? LeadId, string? Handle, string? Text, string? ProductKey, int WaitSeconds, string? Reason,
        string? SwitchTo = null, bool Follow = false, string? Kind = null);

    /// <summary>Kind del DM a un seguidor nuevo: LeadId trae el id del seguidor (el lead se crea recién si el mensaje sale).</summary>
    private const string KindFollower = "follower";

    /// <summary>
    /// Próximo DM para la cuenta de IG logueada en la extensión. El lead queda reservado 15 min
    /// (si la extensión se cae, vuelve a la cola).
    /// </summary>
    [HttpGet("next")]
    [AllowAnonymous]
    public async Task<ActionResult<NextDm>> Next([FromQuery] string account, [FromQuery] string? skip, CancellationToken ct)
    {
        if (!CallerOk()) return Unauthorized();
        var acct = Norm(account);
        // Cuentas a las que la extensión no pudo cambiar (piden clave o código): no se las propone, si no se queda
        // esperando ahí y las demás no trabajan (15/12: @efcloudtech pedía clave).
        var skipSet = (skip ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Norm).ToHashSet();
        if (acct.Length == 0) return BadRequest(new { error = "Falta la cuenta" });
        var now = DateTimeOffset.UtcNow;
        var local = IgOutreachPlan.ArLocal(now);
        var dayStart = IgOutreachPlan.ArDayStart(now);

        var settings = (await _db.IgDmSettings.Where(s => s.Enabled).ToListAsync(ct))
            .Where(s => Norm(_coordinator.AccountOf(s)) == acct).ToList();
        if (settings.Count == 0)
            return await WithSwitchAsync(new NextDm(null, null, null, null, 600, $"@{acct} no tiene DMs prendidos en SalesHub"), acct, now, ct, skipSet);
        // Las apps que mandan desde un celular no le dan nada a la extensión: si no, saldrían dos DMs.
        settings = settings.Where(s => s.Sender != IgDmSettings.SenderDevice).ToList();
        if (settings.Count == 0)
            return await WithSwitchAsync(new NextDm(null, null, null, null, 900, $"@{acct} manda desde el celular, no desde la extensión"), acct, now, ct, skipSet);

        NextDm? best = null;
        foreach (var s in settings)
        {
            NextDm Wait(DateTimeOffset until, string why) =>
                new(null, null, null, s.ProductKey, (int)Math.Clamp((until - now).TotalSeconds, 30, 6 * 3600), why);
            DateTimeOffset AtHour(int dayOffset, int hour) =>
                new DateTimeOffset(local.Date.AddDays(dayOffset).AddHours(hour), local.Offset);
            var cap = IgOutreachPlan.ColdCapToday(s, now);
            var (coldSent, _) = await _coordinator.SentTodayAsync(s.ProductKey, dayStart, ct);

            NextDm candidate;
            if (s.PausedUntil > now)
                candidate = Wait(s.PausedUntil.Value, $"Pausado: {s.PausedReason}");
            // Seguidores nuevos: con su propia franja y tope, aparte del turno de los DMs en frío. En la misma visita los
            // sigue de vuelta. La pausa entre mensajes es una sola para los dos.
            else if (!(s.NextAllowedAt > now) && await _coordinator.ClaimFollowerAsync(s, now, ct) is { } fresh)
                return new NextDm(fresh.Follower.Id, fresh.Follower.Username, fresh.Text, s.ProductKey, 0, null,
                    Follow: !(s.FollowBlockedUntil > now), Kind: KindFollower);
            else if (local.Hour < s.FromHour)
                candidate = Wait(AtHour(0, s.FromHour), $"Fuera de horario (manda de {s.FromHour} a {s.ToHour} h)");
            else if (local.Hour >= s.ToHour)
                candidate = Wait(AtHour(1, s.FromHour), $"Fuera de horario (manda de {s.FromHour} a {s.ToHour} h)");
            else if (coldSent >= cap)
                candidate = Wait(AtHour(1, s.FromHour), $"Tope del día alcanzado ({cap})");
            else if (s.NextAllowedAt > now)
                candidate = Wait(s.NextAllowedAt.Value, "Pausa entre DMs");
            else
            {
                var claimCutoff = now.AddMinutes(-15);
                // App con leads traídos para el outbound (Leads → Buscar): le escribe solo a esos, analizados a
                // fondo y por puntaje de prospecto, coordinado con la línea outbound de WhatsApp.
                var outbound = await _db.Leads.AnyAsync(l => l.ProductKey == s.ProductKey
                    && l.Tags.Contains(SalesHub.Infrastructure.Services.Outbound.OutboundService.ReservedTag), ct);
                var lead = outbound
                    ? await SalesHub.Infrastructure.Services.Outbound.OutboundService.InstagramDmQueue(_db, s.ProductKey, followedBefore: FollowGate(s, now))
                        .Include(l => l.Product)
                        .Where(l => l.IgDmClaimedAt == null || l.IgDmClaimedAt < claimCutoff)
                        .FirstOrDefaultAsync(ct)
                    : await IgOutreachPlan.ColdQueue(_db.Leads, s.ProductKey).Include(l => l.Product)
                        .Where(l => l.IgDmClaimedAt == null || l.IgDmClaimedAt < claimCutoff)
                        .OrderByDescending(l => l.Score).ThenByDescending(l => l.CreatedAt)
                        .FirstOrDefaultAsync(ct);
                if (lead is null)
                    candidate = Wait(now.AddMinutes(30), outbound
                        ? (FollowGate(s, now) is null
                            ? "No hay leads analizados a fondo para mandarles DM (el lector sigue leyendo)"
                            : $"No quedan seguidos de antes de hoy para escribirles: la cola de follow sigue de {s.FollowFromHour} a {s.FollowToHour} h")
                        : "No hay leads con Instagram sin contactar");
                else
                {
                    lead.IgDmClaimedAt = now;
                    await _db.SaveChangesAsync(ct);
                    string text;
                    if (outbound)
                    {
                        var sender = await SalesHub.Infrastructure.Services.Outbound.OutboundService.HandoffFirstNameAsync(_db, s.ProductKey, ct) ?? "mateo";
                        var variant = IgOutreachPlan.PickVariant(s.Template);
                        if (string.IsNullOrWhiteSpace(variant)) variant = SalesHub.Infrastructure.Services.Outbound.OutboundService.DefaultIgTemplateFor(s.ProductKey);
                        text = SalesHub.Infrastructure.Services.CopyStyle.Clean(
                            SalesHub.Infrastructure.Services.Outbound.OutboundService.FillTemplate(variant, lead, lead.Product!, sender));
                    }
                    else text = IgOutreachPlan.RenderCold(IgOutreachPlan.PickVariant(s.Template), lead, lead.Product);
                    // Todavía no lo seguimos: la extensión lo sigue en la misma visita, antes de escribirle.
                    var follow = lead.IgFollowedAt is null && !(s.FollowBlockedUntil > now);
                    return new NextDm(lead.Id, Norm(lead.InstagramHandle), text, s.ProductKey, 0, null, Follow: follow);
                }
            }
            if (best is null || candidate.WaitSeconds < best.WaitSeconds) best = candidate;
        }
        return await WithSwitchAsync(best!, acct, now, ct, skipSet);
    }

    /// <summary>
    /// La cuenta que preguntó no tiene nada para mandar ahora: si otra cuenta (de las que mandan desde la
    /// extensión) tiene un DM listo, se lo dice para que cambie sola de cuenta (Eric 24/11/2026: "si está con otra
    /// cuenta tiene que ser autónomo para cambiar de cuenta"; los DMs de @turnos.pro estuvieron 5 días sin salir
    /// porque el Chrome había quedado en @playcrew.app).
    /// </summary>
    private async Task<NextDm> WithSwitchAsync(NextDm next, string acct, DateTimeOffset now, CancellationToken ct,
        IReadOnlySet<string>? skip = null)
    {
        // La cuenta activa todavía tiene follows para hoy en su franja: se queda hasta terminarlos (sin contar la pausa
        // entre follows; si no, cambiaría de cuenta entre uno y otro, y cada cambio arriesga que Instagram pida clave).
        var mine = (await _db.IgDmSettings.AsNoTracking().Where(x => x.Enabled).ToListAsync(ct))
            .FirstOrDefault(x => x.Sender != IgDmSettings.SenderDevice && Norm(_coordinator.AccountOf(x)) == acct);
        if (mine is not null && await FollowReadyAsync(mine, now, ct, ignoreGap: true)) return next;
        // Le toca leer sus seguidores: se queda un rato. Con límite, por si la extensión de ese Chrome es vieja y no sabe leerlos.
        if (mine is not null && IgOutreachPlan.FollowerScanDue(mine, now) && mine.NextFollowerScanAt > now.AddMinutes(-20)) return next;
        var other = await AccountWithDmReadyAsync(acct, now, ct, skip);
        return other is null ? next : next with { SwitchTo = other, Reason = $"{next.Reason} · hay DMs listos en @{other}" };
    }

    /// <summary>
    /// Otra cuenta, distinta de <paramref name="except"/>, con un DM que puede salir YA desde la extensión: prendida,
    /// sin pausa, en horario, debajo del tope de hoy, pasada la espera entre DMs y con un lead en la cola. No
    /// reserva nada: el lead se reserva recién cuando la extensión pregunta desde esa cuenta. Si hay varias, la que
    /// hace más que no manda.
    /// </summary>
    private async Task<string?> AccountWithDmReadyAsync(string except, DateTimeOffset now, CancellationToken ct,
        IReadOnlySet<string>? skip = null)
    {
        var local = IgOutreachPlan.ArLocal(now);
        var dayStart = IgOutreachPlan.ArDayStart(now);
        var claimCutoff = now.AddMinutes(-15);
        var candidates = (await _db.IgDmSettings.AsNoTracking().Where(s => s.Enabled).ToListAsync(ct))
            .Where(s => s.Sender != IgDmSettings.SenderDevice)
            .OrderBy(s => s.NextAllowedAt ?? DateTimeOffset.MinValue);
        foreach (var s in candidates)
        {
            var account = Norm(_coordinator.AccountOf(s));
            if (account.Length == 0 || account == except || skip?.Contains(account) == true) continue;
            if (s.PausedUntil > now || s.NextAllowedAt > now) continue;
            if (await _coordinator.FollowerDmReadyAsync(s, now, ct)) return account;
            if (local.Hour < s.FromHour || local.Hour >= s.ToHour) continue;
            var (coldSent, _) = await _coordinator.SentTodayAsync(s.ProductKey, dayStart, ct);
            if (coldSent >= IgOutreachPlan.ColdCapToday(s, now)) continue;

            var outbound = await _db.Leads.AnyAsync(l => l.ProductKey == s.ProductKey
                && l.Tags.Contains(SalesHub.Infrastructure.Services.Outbound.OutboundService.ReservedTag), ct);
            var queue = outbound
                ? SalesHub.Infrastructure.Services.Outbound.OutboundService.InstagramDmQueue(_db, s.ProductKey, followedBefore: FollowGate(s, now))
                : IgOutreachPlan.ColdQueue(_db.Leads, s.ProductKey);
            if (await queue.AnyAsync(l => l.IgDmClaimedAt == null || l.IgDmClaimedAt < claimCutoff, ct)) return account;
        }
        // Sin DMs para mandar en ninguna: la que tenga follows para hacer (la extensión también cambia de cuenta por eso).
        foreach (var s in candidates)
        {
            var account = Norm(_coordinator.AccountOf(s));
            if (account.Length == 0 || account == except || skip?.Contains(account) == true) continue;
            if (await FollowReadyAsync(s, now, ct)) return account;
        }
        // Y por último la que tenga que leer sus seguidores nuevos.
        foreach (var s in candidates)
        {
            var account = Norm(_coordinator.AccountOf(s));
            if (account.Length == 0 || account == except || skip?.Contains(account) == true) continue;
            if (IgOutreachPlan.FollowerScanDue(s, now)) return account;
        }
        return null;
    }

    /// <summary>
    /// Follows de hoy hechos por la cola (no los que salieron junto con un DM en la misma visita: con la cola prendida
    /// el DM va a seguidos de antes de hoy, así que un seguido de hoy con DM de hoy es de esa visita).
    /// </summary>
    private Task<int> QueueFollowsTodayAsync(string productKey, DateTimeOffset dayStart, CancellationToken ct) =>
        _db.Leads.CountAsync(l => l.ProductKey == productKey && l.IgFollowedAt >= dayStart && l.IgFollowStatus == "followed"
            // Con "!(x >= dayStart)" los que todavía no tienen DM (null) no se contaban y el tope no cortaba nunca (15/12).
            && (l.IgDmSentAt == null || l.IgDmSentAt < dayStart), ct);

    /// <summary>Con la cola de follow prendida, el DM va solo a los que la cuenta siguió antes de hoy.</summary>
    private static DateTimeOffset? FollowGate(IgDmSettings s, DateTimeOffset now) =>
        s.FollowCap > 0 ? IgOutreachPlan.ArDayStart(now) : null;

    /// <summary>Pausa entre follows de la cola: en una hora entran ~14, más de lo que piden los DMs del otro día.</summary>
    private static int NextFollowGapSeconds() => Random.Shared.Next(2 * 60, 5 * 60 + 1);

    /// <summary>¿Esta cuenta tiene un follow que puede hacer ya? (franja, tope, pausa, bloqueo y alguien para seguir).</summary>
    private async Task<bool> FollowReadyAsync(IgDmSettings s, DateTimeOffset now, CancellationToken ct, bool ignoreGap = false)
    {
        var local = IgOutreachPlan.ArLocal(now);
        if (s.FollowCap <= 0 || s.PausedUntil > now || s.FollowBlockedUntil > now) return false;
        if (!ignoreGap && s.NextFollowAt > now) return false;
        if (local.Hour < s.FollowFromHour || local.Hour >= s.FollowToHour) return false;
        var dayStart = IgOutreachPlan.ArDayStart(now);
        var cap = IgOutreachPlan.IsThrottled(s, now) ? (s.FollowCap + 1) / 2 : s.FollowCap;
        if (await QueueFollowsTodayAsync(s.ProductKey, dayStart, ct) >= cap)
            return false;
        var claimCutoff = now.AddMinutes(-15);
        return await SalesHub.Infrastructure.Services.Outbound.OutboundService.InstagramDmQueue(_db, s.ProductKey)
            .AnyAsync(l => l.IgFollowedAt == null && (l.IgDmClaimedAt == null || l.IgDmClaimedAt < claimCutoff), ct);
    }

    // ── Cola de follow ─────────────────────────────────────────────────────────────────────

    /// <param name="Scan">En vez de seguir a alguien, leer la lista de seguidores propia y mandarla a "followers".</param>
    /// <param name="StopAt">Los de más arriba de la lectura anterior: cuando reaparecen no hace falta bajar más.</param>
    public record NextFollowDto(Guid? LeadId, string? Handle, int WaitSeconds, string? Reason,
        bool Scan = false, List<string>? StopAt = null, int ScanMax = 0);

    /// <summary>Filas que baja en la foto inicial y, después, como máximo hasta reencontrar a los conocidos.</summary>
    private const int BaselineScanMax = 80, ScanMaxRows = 200;

    /// <summary>
    /// Próximo perfil para seguir desde la cuenta activa: los de arriba de la lista de DMs que todavía no seguimos,
    /// así cuando les toca el mensaje ya los seguimos de antes. Usa el horario de los DMs de esa cuenta, con su propio
    /// tope (<see cref="IgDmSettings.FollowCap"/>) y pausa. Nunca pide cambiar de cuenta: eso lo decide la cola de DMs.
    /// </summary>
    [HttpGet("next-follow")]
    [AllowAnonymous]
    public async Task<ActionResult<NextFollowDto>> NextFollow([FromQuery] string account, CancellationToken ct, [FromQuery] bool scan = false)
    {
        if (!CallerOk()) return Unauthorized();
        var acct = Norm(account);
        var now = DateTimeOffset.UtcNow;
        var local = IgOutreachPlan.ArLocal(now);
        NextFollowDto Wait(double seconds, string why) => new(null, null, (int)Math.Clamp(seconds, 60, 3600), why);

        var s = (await _db.IgDmSettings.Where(x => x.Enabled).ToListAsync(ct))
            .FirstOrDefault(x => x.Sender != IgDmSettings.SenderDevice && Norm(_coordinator.AccountOf(x)) == acct);
        if (s is not null && scan && IgOutreachPlan.FollowerScanDue(s, now))
        {
            var stopAt = await _coordinator.LastTopFollowersAsync(s, now, ct);
            s.NextFollowerScanAt = now + IgOutreachPlan.FollowerScanRetry;   // si se corta en el medio, reintenta en un rato
            await _db.SaveChangesAsync(ct);
            return new NextFollowDto(null, null, 60, "Leer los seguidores nuevos", Scan: true, StopAt: stopAt,
                ScanMax: stopAt.Count == 0 ? BaselineScanMax : ScanMaxRows);
        }
        if (s is null) return Wait(900, $"@{acct} no tiene DMs prendidos en SalesHub");
        if (s.FollowCap <= 0) return Wait(3600, "Cola de follow apagada");
        if (s.PausedUntil > now) return Wait((s.PausedUntil.Value - now).TotalSeconds, $"Pausado: {s.PausedReason}");
        if (s.FollowBlockedUntil > now) return Wait((s.FollowBlockedUntil.Value - now).TotalSeconds, "Instagram frenó los follows");
        if (local.Hour < s.FollowFromHour || local.Hour >= s.FollowToHour) return Wait(900, $"Fuera de horario de follows (de {s.FollowFromHour} a {s.FollowToHour} h)");
        if (s.NextFollowAt > now) return Wait((s.NextFollowAt.Value - now).TotalSeconds, "Pausa entre follows");
        var dayStart = IgOutreachPlan.ArDayStart(now);
        var cap = IgOutreachPlan.IsThrottled(s, now) ? (s.FollowCap + 1) / 2 : s.FollowCap;
        if (await QueueFollowsTodayAsync(s.ProductKey, dayStart, ct) >= cap)
            return Wait(3600, $"Tope de follows del día ({cap})");

        var claimCutoff = now.AddMinutes(-15);
        var lead = await SalesHub.Infrastructure.Services.Outbound.OutboundService.InstagramDmQueue(_db, s.ProductKey).AsNoTracking()
            .Where(l => l.IgFollowedAt == null && (l.IgDmClaimedAt == null || l.IgDmClaimedAt < claimCutoff))
            .Select(l => new { l.Id, l.InstagramHandle }).FirstOrDefaultAsync(ct);
        return lead is null
            ? Wait(1800, "No hay nadie nuevo para seguir")
            : new NextFollowDto(lead.Id, Norm(lead.InstagramHandle), 0, null);
    }

    public record FollowersReadRequest(string? Account, List<string>? Usernames);

    /// <summary>La extensión manda la lista de seguidores de la cuenta activa, los más nuevos primero.</summary>
    [HttpPost("followers")]
    [AllowAnonymous]
    public async Task<IActionResult> FollowersRead([FromBody] FollowersReadRequest r, CancellationToken ct)
    {
        if (!CallerOk()) return Unauthorized();
        var acct = Norm(r.Account);
        var s = (await _db.IgDmSettings.Where(x => x.Enabled).ToListAsync(ct))
            .FirstOrDefault(x => IgOutreachPlan.ExtensionFollowers(x) && Norm(_coordinator.AccountOf(x)) == acct);
        if (s is null) return NotFound();
        var fresh = await _coordinator.SaveExtensionFollowersAsync(s, (r.Usernames ?? new()).Take(500).ToList(), DateTimeOffset.UtcNow, ct);
        await _db.SaveChangesAsync(ct);
        return Ok(new { fresh });
    }

    public record FollowResultRequest(string? Result);

    [HttpPost("{leadId:guid}/follow-result")]
    [AllowAnonymous]
    public async Task<IActionResult> FollowResult(Guid leadId, [FromBody] FollowResultRequest r, CancellationToken ct)
    {
        if (!CallerOk()) return Unauthorized();
        var lead = await _db.Leads.FirstOrDefaultAsync(l => l.Id == leadId, ct);
        if (lead is null) return NotFound();
        var s = await _db.IgDmSettings.FirstOrDefaultAsync(x => x.ProductKey == lead.ProductKey, ct);
        var now = DateTimeOffset.UtcNow;
        ApplyFollow(lead, s, r.Result, now);
        if (s is not null) s.NextFollowAt = now.AddSeconds(NextFollowGapSeconds());
        // El perfil no existe: tampoco se le puede escribir.
        if (r.Result == "not_found") lead.IgDmError = "el perfil no existe";
        await _db.SaveChangesAsync(ct);
        return Ok();
    }

    /// <summary>Anota el follow en el lead. Un aviso de Instagram frena los follows de la app 24 h y no toca al lead.</summary>
    private void ApplyFollow(Lead lead, IgDmSettings? s, string? result, DateTimeOffset now)
    {
        if (result == "blocked")
        {
            if (s is not null) s.FollowBlockedUntil = now.AddHours(24);
            _log.LogWarning("Follows de IG frenados 24 h para {Product}", lead.ProductKey);
            return;
        }
        if (result is not ("followed" or "already" or "no_button" or "not_found")) return;
        lead.IgFollowedAt = now;
        lead.IgFollowStatus = result;
        lead.UpdatedAt = now;
    }

    /// <param name="Follow">Qué pasó con el follow que se hizo en la misma visita, antes del DM (null = no se intentó).</param>
    public record ResultRequest(bool Ok, string? Text, string? Error, bool Blocked = false, string? Follow = null);

    [HttpPost("{leadId:guid}/result")]
    [AllowAnonymous]
    public async Task<IActionResult> Result(Guid leadId, [FromBody] ResultRequest r, CancellationToken ct)
    {
        if (!CallerOk()) return Unauthorized();
        var lead = await _db.Leads.FirstOrDefaultAsync(l => l.Id == leadId, ct);
        if (lead is null) return await FollowerResultAsync(leadId, r, ct);
        var s = await _db.IgDmSettings.FirstOrDefaultAsync(x => x.ProductKey == lead.ProductKey, ct);
        var now = DateTimeOffset.UtcNow;
        lead.IgDmClaimedAt = null;
        lead.UpdatedAt = now;
        ApplyFollow(lead, s, r.Follow, now);

        if (r.Ok)
        {
            lead.IgDmSentAt = now;
            var text = (r.Text ?? "").Trim();
            _db.LeadNotes.Add(new LeadNote
            {
                Id = Guid.NewGuid(), LeadId = lead.Id, Kind = LeadNoteKind.System, CreatedAt = now,
                Text = $"DM en frío por Instagram a @{Norm(lead.InstagramHandle)}" + (text.Length > 0 ? $": {text}" : ""),
            });
            // Si la cuenta tiene webhook oficial, el DM queda en el chat: cuando conteste, la
            // respuesta cae en el mismo hilo (match por @usuario en ConversationService).
            var official = _coordinator.OfficialAccount(lead.ProductKey);
            if (official is not null && text.Length > 0)
                _db.ConversationMessages.Add(new ConversationMessage
                {
                    Id = Guid.NewGuid(), LeadId = lead.Id, SellerId = lead.SellerId,
                    Direction = MessageDirection.Outbound, Status = MessageDeliveryStatus.Sent,
                    Text = text, EvolutionInstance = InstagramMessengerClient.LineName(official.IgUserId),
                    Timestamp = now, IsRead = true,
                });
            if (s is not null) s.NextAllowedAt = now.AddSeconds(IgOutreachPlan.NextGapSeconds(s));
        }
        else if (r.Blocked)
        {
            // Aviso de bloqueo de Instagram: se frena la app hasta mañana a la hora de arranque y
            // vuelve una semana a mitad de tope. El lead vuelve a la cola (no fue culpa de él).
            if (s is not null) IgOutreachPlan.ApplyBlock(s, now, Trunc(r.Error, 300));
            _log.LogWarning("DMs de IG frenados para {Product}: {Reason}", lead.ProductKey, r.Error);
        }
        else
        {
            lead.IgDmError = Trunc(r.Error, 300) ?? "error";
            if (s is not null) s.NextAllowedAt = now.AddMinutes(1);
        }
        await _db.SaveChangesAsync(ct);
        return Ok();
    }

    /// <summary>El id no era de un lead: es el de un seguidor nuevo (ver <see cref="KindFollower"/>).</summary>
    private async Task<IActionResult> FollowerResultAsync(Guid followerId, ResultRequest r, CancellationToken ct)
    {
        var f = await _db.IgFollowers.FirstOrDefaultAsync(x => x.Id == followerId, ct);
        if (f is null) return NotFound();
        if (f.DmSentAt is not null) return Ok();   // reportó dos veces
        var s = await _db.IgDmSettings.FirstOrDefaultAsync(x => x.ProductKey == f.ProductKey, ct);
        if (s is null) return NotFound();
        await _coordinator.CloseExtensionFollowerAsync(f, s, r.Ok, r.Text, r.Error, r.Blocked, r.Follow, DateTimeOffset.UtcNow, ct);
        await _db.SaveChangesAsync(ct);
        return Ok();
    }

    // ── Celular ────────────────────────────────────────────────────────────────────────────

    public record TaskDto(Guid Id, string Kind, string Status, string? Handle, string? Text, string? Error,
        string? Screen, int? Collected, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt);

    /// <summary>Lo último que se le pidió al celular para esta app (Movimientos).</summary>
    [HttpGet("tasks")]
    public async Task<ActionResult<List<TaskDto>>> Tasks([FromQuery] string productKey, [FromQuery] int take = 12, CancellationToken ct = default)
    {
        if (!CurrentUser.IsAdmin(User)) return Forbid();
        return await _db.IgDeviceTasks.AsNoTracking()
            .Where(t => t.ProductKey == productKey)
            .OrderByDescending(t => t.CreatedAt)
            .Take(Math.Clamp(take, 1, 100))
            .Select(t => new TaskDto(t.Id, t.Kind, t.Status, t.Handle, t.Text, t.Error, t.Screen, t.Collected, t.CreatedAt, t.StartedAt, t.FinishedAt))
            .ToListAsync(ct);
    }

    public record TestRequest(string? Handle, string? Text);

    /// <summary>
    /// DM de prueba: el celular de la app le escribe a este @usuario en su próxima consulta, con
    /// los mismos pasos que un DM real y salteando topes y horario. Para probar el circuito
    /// contra una cuenta propia antes de prenderlo.
    /// </summary>
    [HttpPost("{productKey}/test")]
    public async Task<IActionResult> Test(string productKey, [FromBody] TestRequest r, CancellationToken ct)
    {
        if (!CurrentUser.IsAdmin(User)) return Forbid();
        var (task, error) = await _coordinator.QueueTestAsync(productKey, r.Handle, r.Text, ct);
        return task is null ? BadRequest(new { error }) : Ok(new { id = task.Id, handle = task.Handle, text = task.Text });
    }

    /// <summary>Pide leer la lista de seguidores (celular o extensión) en la próxima consulta dentro del horario.</summary>
    [HttpPost("{productKey}/scan-followers")]
    public async Task<IActionResult> ScanFollowers(string productKey, CancellationToken ct)
    {
        if (!CurrentUser.IsAdmin(User)) return Forbid();
        var s = await _db.IgDmSettings.FirstOrDefaultAsync(x => x.ProductKey == productKey, ct);
        if (s is null || !s.FollowersEnabled || (s.Sender == IgDmSettings.SenderDevice && s.DeviceId is null))
            return BadRequest(new { error = "Primero prendé los seguidores (y, si manda un celular, elegilo)" });
        if (!s.Enabled)
            return BadRequest(new { error = "La app está apagada: los seguidores se leen solo con los DMs prendidos" });
        if (s.Sender == IgDmSettings.SenderDevice) s.FollowerScanRequested = true;
        else s.NextFollowerScanAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return Ok();
    }

    private static string? Trunc(string? s, int max) =>
        string.IsNullOrWhiteSpace(s) ? null : s.Length <= max ? s : s[..max];
}
