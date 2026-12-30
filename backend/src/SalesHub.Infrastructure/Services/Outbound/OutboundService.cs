using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SalesHub.Core.Abstractions;
using SalesHub.Core.Domain.Entities;
using SalesHub.Core.Domain.Enums;
using SalesHub.Infrastructure.Persistence;

namespace SalesHub.Infrastructure.Services.Outbound;

/// <summary>
/// Línea OUTBOUND (pedido de Eric 19/11/2026): se escanea el QR de un teléfono y la línea le escribe sola a
/// los mejores leads del CRM, uno por vez y espaciados, hasta un tope de contactos nuevos POR DÍA (día de
/// Argentina, <see cref="EvolutionInstance.OutboundCap"/>, 10), todos los días. Como son pocos, va a los de
/// mayor <see cref="Lead.ProspectScore"/>.
///
/// El mensaje sigue un outreach real que cerró (PlayCrew, 15/11): UN solo mensaje que nombra al negocio, se
/// presenta con nombre y marca, dice con qué rubro trabajamos y qué hacemos, y cierra pidiendo una llamada. No
/// dice "vi que toman los turnos por whatsapp" (Eric 24/11/2026: implica que están haciendo las cosas mal). Lo que sigue lo maneja una PERSONA: el bot queda muteado en
/// esas charlas y, cuando contestan algo que no es un "no", se le pasa el lead a la persona de la app (pase de
/// la pre-calificación) con copia al maestro y con lo que dijo el lead en el aviso. El que dice que no, que ya
/// tiene sistema o que el número es de otro queda Perdido sin pase (14/12/2026). Al que no contesta no se le
/// escribe más: sin re-enganche, sin cadencia.
/// </summary>
public class OutboundService
{
    /// <summary>Lead traído para el outbound: el reparto automático y los DMs en frío no lo tocan.</summary>
    public const string ReservedTag = "outbound";
    /// <summary>Excluido a mano del outbound (no se le escribe aunque tenga buen puntaje).</summary>
    public const string ExcludedTag = "outbound-no";
    /// <summary>Ya recibió la apertura de una línea outbound.</summary>
    public const string SentTag = "outbound-enviado";
    /// <summary>
    /// Contestó que no le interesa, que ya tiene sistema o que el número es de otro (14/12/2026): no es un interesado,
    /// así que no se le pasa a nadie ni queda en "Interesado". Queda Perdido con una nota de lo que dijo.
    /// </summary>
    public const string RejectedTag = "outbound-rechazo";

    /// <summary>
    /// Apertura por defecto. Placeholders: {negocio} (si el nombre de Maps no sirve, se saca "hablo con ...?"),
    /// {vendedor}, {app}, {rubros}, {clientes}, {cobro}, {toman}. Se limpia con CopyStyle (sin tildes ni ¿).
    /// Misma estructura que el DM de Instagram que le gustó a Eric (24/11): sin observar cómo toman los turnos hoy.
    /// </summary>
    public const string DefaultTemplate =
        "hola como va? hablo con {negocio}? soy {vendedor} de {app}. trabajamos con {rubros}: un sistema donde " +
        "{clientes} sacan el turno desde tu link a cualquier hora, {cobro} y les llega el recordatorio por whatsapp " +
        "el dia anterior. queres que te llame y te cuento mejor?";

    /// <summary>
    /// Apertura de GymHero (elegida por Eric el 24/11/2026: "cuota, clases y recordatorio"). Misma estructura; solo
    /// dice cosas que GymHero hace hoy (cobro por Mercado Pago, reserva de clases, recordatorio de vencimiento).
    /// </summary>
    public const string GymHeroTemplate =
        "hola como va? hablo con {negocio}? soy {vendedor} de {app}. trabajamos con {rubros}: un sistema donde " +
        "{clientes} pagan la cuota por mercado pago, reservan la clase desde el celu y les llega el recordatorio de " +
        "vencimiento por whatsapp. queres que te llame y te cuento mejor?";

    /// <summary>
    /// Apertura de EFCloud (sistemas a medida, 30/11/2026). Misma estructura que cerró en PlayCrew: nombra al negocio,
    /// se presenta con el nombre, dice qué le armamos a SU rubro ({que}, de <see cref="Arca.ArcaEfcloudIdeas"/>) y pide
    /// la llamada. Solo promete lo que EFCloud hace hoy: sistema propio con lo que llevan en Excel, andando en 2 o 3 días.
    /// </summary>
    public const string EfcloudTemplate =
        "hola como va? hablo con {negocio}? soy {vendedor} de {app}. armamos sistemas a medida para {rubros}: {que}, " +
        "todo en un solo lugar en vez de excel o papel, y queda andando en 2 o 3 dias. queres que te llame y te cuento mejor?";

    /// <summary>
    /// Apertura de PlayCrew (01/12/2026, clubes de pádel y tenis de ATC). La del outreach que cerró el 15/11, sin
    /// agente IA ni recordatorios (no están andando): reserva desde el link, seña por Mercado Pago, todo el club junto.
    /// </summary>
    public const string PlayCrewTemplate =
        "hola como va? hablo con {negocio}? soy {vendedor} de {app}. trabajamos con {rubros}: un sistema donde " +
        "{clientes} reservan la cancha desde tu link a cualquier hora y {cobro}, y vos ves todo el club en un solo " +
        "lugar. queres que te llame y te cuento mejor?";

    /// <summary>{que} cuando el rubro del lead no es una idea cargada.</summary>
    public const string DefaultWhatWeBuild = "pedidos, stock, clientes y cobros";

    /// <summary>La apertura por defecto de la app de la línea (la de TurnosPro para las que no tienen una propia).</summary>
    public static string DefaultTemplateFor(string? productKey) => productKey switch
    {
        ProspectScorer.GymHero => GymHeroTemplate,
        ProspectScorer.EfCloud => EfcloudTemplate,
        ProspectScorer.PlayCrew => PlayCrewTemplate,
        _ => DefaultTemplate,
    };

    private readonly ApplicationDbContext _db;
    private readonly IEvolutionClient _evo;
    private readonly IMessageRenderer _renderer;
    private readonly PersonHandoffService _handoff;
    private readonly IAdminAlerter _alerter;
    private readonly IConfiguration _config;
    private readonly ILogger<OutboundService> _log;

    public OutboundService(ApplicationDbContext db, IEvolutionClient evo, IMessageRenderer renderer,
        PersonHandoffService handoff, IAdminAlerter alerter, IConfiguration config, ILogger<OutboundService> log)
    {
        _db = db; _evo = evo; _renderer = renderer; _handoff = handoff; _alerter = alerter; _config = config; _log = log;
    }

    // ── Elegibles ──────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Leads a los que una línea outbound les puede escribir: fríos (scrapeados), nunca contactados por
    /// nadie, con WhatsApp, con puntaje, sin cadencia en cola, no tomados a mano por un vendedor, no
    /// excluidos, abiertos, que no sean ya clientes y que no usen ya otro sistema.
    /// </summary>
    public IQueryable<Lead> Eligible(string productKey) => EligibleQuery(_db).Where(l => l.ProductKey == productKey);

    /// <summary>Horas entre el primer canal y el segundo (WhatsApp ↔ Instagram) para el mismo lead.</summary>
    public const int SecondChannelHours = 20;

    /// <summary>
    /// DM en frío por Instagram desde la cuenta de la app (@turnos.pro): los mismos analizados a fondo, mejores
    /// primero, con la cuenta de Instagram confirmada. Si ya le llegó el WhatsApp, recién 20 h después y si no
    /// contestó (los mejores van por los dos canales, escalonado).
    /// </summary>
    /// <param name="followedBefore">
    /// Con valor, solo los que la cuenta ya siguió antes de ese momento (Eric 15/12/2026: primero el follow y al otro
    /// día el mensaje). null = sin esa condición (la cola de follow usa la misma lista para elegir a quién seguir).
    /// </param>
    public static IQueryable<Lead> InstagramDmQueue(ApplicationDbContext db, string productKey, int minScore = 50,
        DateTimeOffset? followedBefore = null)
    {
        var secondChannel = DateTimeOffset.UtcNow.AddHours(-SecondChannelHours);
        return db.Leads.Where(l => l.ProductKey == productKey
            && (followedBefore == null || (l.IgFollowedAt != null && l.IgFollowedAt < followedBefore))
            && l.Tags.Contains(ReservedTag) && !l.Tags.Contains(ExcludedTag)
            && l.ProspectEnrichedAt != null && l.InstagramCheckedAt != null
            && l.InstagramHandle != null && l.InstagramHandle != ""
            // Los del listado de ATC se buscaron en Instagram por nombre y la mitad son de otro negocio ("Anker" →
            // @anker_skate, "Madison" → @madisonrestobarjunin): solo si el usuario dice que es un club.
            && (l.Source != LeadSource.Listado || Regex.IsMatch(l.InstagramHandle, ClubHandlePattern, RegexOptions.IgnoreCase))
            && l.IgDmSentAt == null && l.IgDmError == null && l.InstagramScopedId == null
            && l.FirstReplyAt == null
            && (l.Status == LeadStatus.New || l.Status == LeadStatus.Assigned || l.Status == LeadStatus.Sent)
            && (l.BusinessStatus == null || l.BusinessStatus == "OPERATIONAL")
            // Ya usa otro sistema (o ya es cliente nuestro): no se le escribe (ver EligibleQuery).
            && (l.BookingPlatform == null || l.BookingPlatform == ""
                || (l.ProductKey == ProspectScorer.EfCloud && !l.BookingPlatform.EndsWith(ProspectScorer.OwnClientMark)))
            && l.ProspectScore >= minScore
            && (l.SentAt == null || l.SentAt < secondChannel)
            // Tomado a mano por un vendedor (que no sea el pase de la propia línea outbound): no.
            && !(l.SellerId != null && l.ManualAssignedAt != null && !l.Tags.Contains(SentTag))
            && !db.ConversationMessages.Any(m => m.LeadId == l.Id && m.Direction == MessageDirection.Inbound)
            && !db.Outbox.Any(o => o.LeadId == l.Id && (o.Status == OutboxStatus.Scheduled || o.Status == OutboxStatus.Sending)))
            .OrderByDescending(l => l.ProspectScore).ThenByDescending(l => l.TotalReviews);
    }

    /// <summary>
    /// DM en frío por Instagram (Eric 14/12/2026: "que diga directo hola como va? mi nombre es tal. tenes sistema de
    /// gestion"). Es una pregunta: el que contesta que NO tiene es el que buscamos (ver <see cref="OnReplyAsync"/>).
    /// </summary>
    public const string DefaultIgTemplate = "hola como va? mi nombre es {vendedor}. tenes sistema de gestion?";

    /// <summary>El mismo DM para los clubes de PlayCrew.</summary>
    public const string PlayCrewIgTemplate = "hola como va? mi nombre es {vendedor}. tenes sistema de reservas?";

    /// <summary>Usuario de Instagram que dice que es un club (va a la base como regex).</summary>
    public const string ClubHandlePattern = "padel|paddle|tenis|tennis|cancha|complejo|futbol|club";

    public static string DefaultIgTemplateFor(string? productKey) =>
        productKey == ProspectScorer.PlayCrew ? PlayCrewIgTemplate : DefaultIgTemplate;

    public static string IgObservation(Lead lead)
    {
        var rubro = ProspectScorer.RubroByKey(lead.ProspectRubro)?.Plural ?? ProspectScorer.CopyFor(lead.ProductKey).Rubros;
        if (lead.SentAt is not null) return $"te escribi por whatsapp, por si no lo viste: trabajamos con {rubro}";
        return $"vi su perfil y justo trabajamos con {rubro}";
    }

    /// <summary>
    /// Completa los placeholders del outbound ({negocio}, {vendedor}, {app}, {rubros}, {clientes}, {cobro}, {toman},
    /// {observacion}, {visto}, {que}, {link}). {que} = qué le armaría EFCloud a ese rubro ARCA.
    /// </summary>
    public static string FillTemplate(string template, Lead lead, Product product, string senderName)
    {
        var rubro = ProspectScorer.RubroByKey(lead.ProspectRubro);
        var copy = ProspectScorer.CopyFor(product.ProductKey);
        var negocio = BusinessName(lead.Name);
        if (negocio is null) template = Regex.Replace(template, @"hablo con \{negocio\}\?\s*", "", RegexOptions.IgnoreCase);
        return template
            .Replace("{que}", Arca.ArcaEfcloudIdeas.WhatWeBuild(lead.ArcaActivityCode) ?? DefaultWhatWeBuild)
            .Replace("{observacion}", IgObservation(lead))
            // Dónde lo vimos, siempre cierto: su Instagram si lo tiene, si no su web (de ahí salió el WhatsApp).
            .Replace("{visto}", InstagramHandleOf(lead.InstagramHandle, lead.Website) is not null ? "vi su instagram"
                : !string.IsNullOrWhiteSpace(lead.Website) ? "vi su pagina" : "vi su perfil")
            .Replace("{link}", LandingFor(lead.ProspectRubro, product))
            .Replace("{negocio}", negocio ?? "")
            .Replace("{vendedor}", senderName.Trim().ToLowerInvariant())
            .Replace("{app}", product.DisplayName)
            .Replace("{rubros}", rubro?.Plural ?? copy.Rubros)
            .Replace("{clientes}", rubro?.Clientes ?? copy.Clientes)
            .Replace("{cobro}", rubro?.Cobro ?? copy.Cobro)
            .Replace("{toman}", rubro?.Toman ?? copy.Toman);
    }

    /// <summary>Rubros que tienen página propia en la web de la app: a un estudio de pilates le llega la de pilates.</summary>
    private static readonly Dictionary<string, string> RubroLandings = new()
    {
        ["gymhero:crossfit"] = "https://gymhero.fitness/crossfit",
        ["gymhero:funcional"] = "https://gymhero.fitness/funcional",
        ["gymhero:pilates"] = "https://gymhero.fitness/pilates",
        ["gymhero:yoga"] = "https://gymhero.fitness/yoga",
    };

    /// <summary>{link}: la página del rubro del lead si la app tiene una, si no la web de la app.</summary>
    public static string LandingFor(string? rubroKey, Product product) =>
        rubroKey is not null && RubroLandings.TryGetValue($"{product.ProductKey}:{rubroKey}", out var url)
            ? url : product.CheckoutUrl ?? "";

    /// <summary>Nombre de pila de la persona de la app (la del pase), para "soy mateo de...".</summary>
    public static async Task<string?> HandoffFirstNameAsync(ApplicationDbContext db, string productKey, CancellationToken ct)
    {
        var id = await db.OnboardingConfigs.AsNoTracking().Where(c => c.ProductKey == productKey)
            .Select(c => c.HandoffSellerId).FirstOrDefaultAsync(ct);
        if (id is null) return null;
        var name = await db.Sellers.AsNoTracking().Where(s => s.Id == id).Select(s => s.DisplayName).FirstOrDefaultAsync(ct);
        return name?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
    }

    /// <summary>Contactables con Instagram conocido que todavía no se leyó (la extensión de la Mac los recorre).</summary>
    public static IQueryable<Lead> InstagramPendingQuery(ApplicationDbContext db) =>
        EligibleQuery(db).Where(l => l.InstagramCheckedAt == null
            && ((l.InstagramHandle != null && l.InstagramHandle != "") || (l.Website != null && l.Website.Contains("instagram.com/"))));

    /// <summary>Handle de Instagram del lead: el cargado o el de su "web" cuando es un perfil de Instagram.</summary>
    public static string? InstagramHandleOf(string? handle, string? website)
    {
        if (!string.IsNullOrWhiteSpace(handle)) return handle.Trim().TrimStart('@').TrimEnd('/');
        var m = Regex.Match(website ?? "", @"instagram\.com/([A-Za-z0-9_\.]{2,30})");
        return m.Success && m.Groups[1].Value is not ("p" or "reel" or "explore" or "whatsapp") ? m.Groups[1].Value.TrimEnd('.') : null;
    }

    public static IQueryable<Lead> EligibleQuery(ApplicationDbContext db) =>
        db.Leads.Where(l => (int)l.Source < 400
            && l.Source != LeadSource.Remarketing && l.Source != LeadSource.Competencia
            && (l.Status == LeadStatus.New || l.Status == LeadStatus.Assigned)
            && l.SentAt == null && l.FirstReplyAt == null && l.BotMutedAt == null
            && l.WhatsappPhone != null && l.WhatsappPhone != ""
            && l.ProspectScore != null
            && !l.Tags.Contains(ExcludedTag)
            && (l.BusinessStatus == null || l.BusinessStatus == "OPERATIONAL")
            // Ya usa otro sistema (su web, su Instagram o el listado de la competencia lo dicen) o ya es cliente
            // nuestro: no se le escribe. Antes "usa otro sistema" solo restaba 20 puntos y el mensaje salía igual
            // (01-07/12/2026: 9 clubes del listado de activos de ATC; "estamos con ATC"). En EFCloud sigue solo
            // restando: un sistema a medida se vende también a quien ya tiene Tango.
            && (l.BookingPlatform == null || l.BookingPlatform == ""
                || (l.ProductKey == ProspectScorer.EfCloud && !l.BookingPlatform.EndsWith(ProspectScorer.OwnClientMark)))
            && !(l.SellerId != null && l.ManualAssignedAt != null)
            && !db.OutboundContacts.Any(c => c.LeadId == l.Id)
            // Lo único que puede tener es el DM en frío por Instagram (los mejores van por los dos canales, Eric
            // 19/11): ninguna respuesta, ningún mensaje por WhatsApp, y el DM de hace más de 20 h.
            && !db.ConversationMessages.Any(m => m.LeadId == l.Id
                && (m.Direction == MessageDirection.Inbound || !m.EvolutionInstance.StartsWith(Instagram.InstagramMessengerClient.LinePrefix)))
            && (l.IgDmSentAt == null || l.IgDmSentAt < DateTimeOffset.UtcNow.AddHours(-SecondChannelHours))
            && !db.Outbox.Any(o => o.LeadId == l.Id
                && (o.Status == OutboxStatus.Sent || o.Status == OutboxStatus.Sending || o.Status == OutboxStatus.Scheduled)));

    public IQueryable<Lead> CandidatesFor(EvolutionInstance line)
    {
        // Solo los ANALIZADOS A FONDO (Eric 19/11: "los outbounds que tienen que salir son los que haya analizado el
        // bridge"): su web leída por el worker Y su Instagram leído por el lector de la Mac. Sin Instagram leído no sale.
        var q = Eligible(line.ProductKey!).Where(l => l.ProspectScore >= line.OutboundMinScore
            && l.ProspectEnrichedAt != null && l.InstagramCheckedAt != null);
        // Solo los que publican su WhatsApp (web o Instagram): el número es de WhatsApp seguro y lo atiende el negocio.
        if (line.OutboundRequireWhatsapp)
            q = q.Where(l => l.PhoneOrigin == "whatsapp-publicado" || l.PhoneOrigin == "whatsapp-instagram");
        if (line.OutboundRubros is { Count: > 0 })
        {
            var rubros = line.OutboundRubros;
            q = q.Where(l => l.ProspectRubro != null && rubros.Contains(l.ProspectRubro));
        }
        return q.OrderByDescending(l => l.ProspectScore).ThenByDescending(l => l.TotalReviews).ThenBy(l => l.CreatedAt);
    }

    // ── Estado de una línea ────────────────────────────────────────────────────────────

    public sealed record LineState(bool CanSend, string Reason, DateTimeOffset? NextAt, int Used, int Cap);

    public async Task<LineState> StateAsync(EvolutionInstance line, CancellationToken ct)
    {
        // El tope es del NÚMERO: cuentan también los primeros contactos de las campañas que salen por esta línea
        // (ver LinePacing, Eric 21/12/2026: "recordá el pacing para que no nos baneen").
        var used = await LinePacing.FirstContactsTodayAsync(_db, line.InstanceName, ct);
        var cap = line.OutboundCap;
        LineState Wait(string why, DateTimeOffset? at = null) => new(false, why, at, used, cap);

        if (cap <= 0) return Wait("No es una línea outbound");
        if (used >= cap)
            return Wait($"Ya mandó sus {cap} de hoy",
                NextWindowStart(LeadEntryService.ArDayStartUtc(LeadEntryService.TodayAr().AddDays(1))));
        if (line.OutboundPausedAt is not null) return Wait("En pausa");
        if (line.ListenOnly) return Wait("Está en solo escucha: destildalo para que pueda mandar");
        if (string.IsNullOrWhiteSpace(line.ProductKey)) return Wait("La línea no tiene app");
        if (line.Status != InstanceStatus.Connected || line.ConnectedAt is null) return Wait("Escaneá el QR para que arranque");
        if (string.IsNullOrWhiteSpace(await SenderNameAsync(line, ct))) return Wait("Falta el nombre con el que se presenta");

        var now = DateTimeOffset.UtcNow;
        var warmup = line.ConnectedAt.Value.AddMinutes(_config.GetValue("Outbound:WarmupMinutes", 10));
        if (now < warmup) return Wait("Recién vinculada: arranca en unos minutos", warmup);

        var window = NextWindowStart(now);
        if (window > now) return Wait("Fuera de horario (lun a vie 10-19, sáb 10-13)", window);

        var last = await _db.OutboundContacts.AsNoTracking()
            .Where(c => c.InstanceName == line.InstanceName)
            .OrderByDescending(c => c.CreatedAt)
            .Select(c => new { c.Id, c.CreatedAt, c.Status })
            .FirstOrDefaultAsync(ct);
        if (last is { Status: OutboundContact.Reserved } && now - last.CreatedAt < TimeSpan.FromMinutes(10))
            return Wait("Mandando…");
        if (last is not null)
        {
            var next = last.CreatedAt + GapAfter(last.Id);
            if (next > now) return Wait("Espaciando entre contactos", next);
        }
        // Lo último que mandó una campaña por esta misma línea también espacia.
        var lastCampaign = await _db.VideoCampaigns.AsNoTracking().Where(c => c.InstanceName == line.InstanceName)
            .MaxAsync(c => c.LastSentAt, ct);
        if (lastCampaign is { } lc && lc + LinePacing.MinGap(_config) > now)
            return Wait("Espaciando con la campaña que sale por esta linea", lc + LinePacing.MinGap(_config));
        return new LineState(true, "Lista para mandar", now, used, cap);
    }

    /// <summary>Contactos nuevos que abrió la línea HOY (día de Argentina): es lo que cuenta para el tope.</summary>
    public Task<int> UsedTodayAsync(string instanceName, CancellationToken ct)
    {
        var dayStart = LeadEntryService.ArDayStartUtc(LeadEntryService.TodayAr());
        return _db.OutboundContacts.CountAsync(c => c.InstanceName == instanceName && c.CreatedAt >= dayStart, ct);
    }

    /// <summary>Todos los contactos que abrió la línea desde siempre (para mostrar).</summary>
    public Task<int> TotalAsync(string instanceName, CancellationToken ct) =>
        _db.OutboundContacts.CountAsync(c => c.InstanceName == instanceName, ct);

    /// <summary>
    /// Espera entre un contacto y el siguiente (Outbound:GapMinutes, 30 por defecto) con jitter de ±1/3. El
    /// jitter sale del id del último contacto, así es estable entre ticks (si se sorteara en cada tick,
    /// terminaría saliendo siempre en el mínimo).
    /// </summary>
    private TimeSpan GapAfter(Guid lastId)
    {
        var baseMin = Math.Max(1, _config.GetValue("Outbound:GapMinutes", 30));
        var h = (lastId.GetHashCode() & 0x7fffffff) / (double)int.MaxValue; // 0..1
        return TimeSpan.FromMinutes(baseMin * (2.0 / 3 + h * 2.0 / 3));
    }

    /// <summary>Ventana de envío en hora de Argentina: lunes a viernes 10-19, sábados 10-13.</summary>
    public static DateTimeOffset NextWindowStart(DateTimeOffset now)
    {
        var tz = LeadEntryService.ArTz;
        var local = TimeZoneInfo.ConvertTime(now, tz);
        for (var i = 0; i < 8; i++)
        {
            var day = local.Date.AddDays(i);
            var (start, end) = day.DayOfWeek switch
            {
                DayOfWeek.Sunday => (0, 0),
                DayOfWeek.Saturday => (10, 13),
                _ => (10, 19),
            };
            if (end <= start) continue;
            var s = day.AddHours(start);
            var e = day.AddHours(end);
            var cursor = i == 0 ? local.DateTime : s;
            if (cursor < s) cursor = s;
            if (cursor < e) return new DateTimeOffset(cursor, tz.GetUtcOffset(cursor)).ToUniversalTime();
        }
        return now.AddDays(1);
    }

    // ── Envío ──────────────────────────────────────────────────────────────────────────

    /// <summary>Un tick: cada línea outbound lista manda a lo sumo UN contacto nuevo.</summary>
    public async Task<int> TickAsync(CancellationToken ct)
    {
        var lines = await _db.EvolutionInstances
            .Where(i => i.SellerId == null && i.OutboundCap > 0)
            .ToListAsync(ct);
        try
        {
            await ResolveRepliesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogError(ex, "Outbound: falló el seguimiento de las respuestas");
        }
        var sent = 0;
        foreach (var line in lines)
        {
            try
            {
                if (await TrySendNextAsync(line, ct)) sent++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogError(ex, "Outbound: falló el tick de {Line}", line.InstanceName);
            }
        }
        return sent;
    }

    private async Task<bool> TrySendNextAsync(EvolutionInstance line, CancellationToken ct)
    {
        var state = await StateAsync(line, ct);
        if (!state.CanSend) return false;

        var product = await _db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.ProductKey == line.ProductKey, ct);
        if (product is null) return false;

        // Hasta 5 por tick: los que no tienen WhatsApp se marcan y se sigue con el próximo.
        var candidates = await CandidatesFor(line).Take(5).ToListAsync(ct);
        if (candidates.Count == 0)
        {
            _log.LogInformation("Outbound {Line}: no hay leads con puntaje >= {Min}", line.InstanceName, line.OutboundMinScore);
            return false;
        }

        var accounts = await ProspectEnricher.AccountNamesAsync(_db, line.ProductKey!, ct);
        foreach (var lead in candidates)
        {
            // El puntaje pudo calcularse antes de que se diera de alta: se mira de nuevo justo antes de escribirle.
            if (accounts.Contains(ProspectScorer.NameKey(lead.Name)))
            {
                lead.BookingPlatform = ProspectScorer.OwnClientLabel(product.DisplayName);
                lead.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
                _log.LogInformation("Outbound {Line}: {Lead} ya tiene cuenta en la app, no le escribo", line.InstanceName, lead.Name);
                continue;
            }
            var check = (await _evo.CheckNumbersAsync(line.InstanceName, new[] { lead.WhatsappPhone! }, ct)).FirstOrDefault();
            if (check is null || (!check.Exists && check.Jid is null))
            {
                // Evolution no contestó (la respuesta de error no trae jid): no se puede decir que no tenga.
                _log.LogWarning("Outbound {Line}: no pude verificar el WhatsApp de {Phone}, reintento en el próximo tick",
                    line.InstanceName, lead.WhatsappPhone);
                return false;
            }
            if (!check.Exists)
            {
                lead.Status = LeadStatus.NoWhatsApp;
                lead.WhatsappValidated = false;
                lead.UpdatedAt = DateTimeOffset.UtcNow;
                await _db.SaveChangesAsync(ct);
                _log.LogInformation("Outbound {Line}: {Lead} no tiene WhatsApp, sigo con el próximo", line.InstanceName, lead.Name);
                continue;
            }
            lead.WhatsappValidated = true;
            lead.WhatsappJid = check.Jid;
            await SendAsync(line, lead, product, ct);
            return true;
        }
        return false;
    }

    private async Task SendAsync(EvolutionInstance line, Lead lead, Product product, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var handoffId = await HandoffSellerAsync(product.ProductKey, ct);
        var text = CopyStyle.Clean(Render(lead, product, line, await SenderNameAsync(line, ct) ?? ""));

        // 1) Reservar el lugar ANTES de mandar: si algo se cae en el medio, el tope del día no se pasa nunca.
        var contact = new OutboundContact
        {
            InstanceName = line.InstanceName,
            LeadId = lead.Id,
            Score = lead.ProspectScore ?? 0,
            Message = text,
            Status = OutboundContact.Reserved,
            CreatedAt = now,
        };
        _db.OutboundContacts.Add(contact);

        // El lead pasa a la persona de la app (la que llama) y queda fuera del reparto y del bot.
        if (handoffId is not null) lead.SellerId = handoffId;
        lead.AssignedAt = now;
        lead.ManualAssignedAt = now;
        lead.BotMutedAt = now;
        lead.LastNudgeAt = now;
        if (!lead.Tags.Contains(SentTag)) lead.Tags = lead.Tags.Append(SentTag).ToList();
        lead.UpdatedAt = now;

        // 2) El outbound se registra antes de mandar: el eco fromMe del webhook llega en ~1 s y sin esto se
        // tomaría como mensaje manual.
        var msg = new ConversationMessage
        {
            Id = Guid.NewGuid(),
            LeadId = lead.Id,
            SellerId = lead.SellerId,
            Direction = MessageDirection.Outbound,
            Status = MessageDeliveryStatus.Sent,
            Text = text,
            EvolutionInstance = line.InstanceName,
            Timestamp = now,
            IsRead = true,
        };
        _db.ConversationMessages.Add(msg);
        await _db.SaveChangesAsync(ct);

        try
        {
            // "escribiendo…" proporcional al largo (Evolution espera ese tiempo antes de volver).
            var typing = Math.Clamp(text.Length / 12, 6, 20);
            await _evo.SetPresenceTypingAsync(line.InstanceName, $"{lead.WhatsappPhone}@s.whatsapp.net", typing, ct);
            var ok = await _evo.SendTextAsync(line.InstanceName, lead.WhatsappPhone!, text, ct);
            if (!ok) throw new InvalidOperationException("Evolution rechazó el envío");

            contact.Status = OutboundContact.Sent;
            contact.SentAt = DateTimeOffset.UtcNow;
            lead.Status = LeadStatus.Sent;
            lead.SentAt = contact.SentAt;
            lead.RenderedMessage = text;
            msg.Timestamp = contact.SentAt.Value;
            _log.LogInformation("Outbound {Line}: le escribí a {Lead} (puntaje {Score})", line.InstanceName, lead.Name, contact.Score);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Pudo haber salido igual: el lugar queda gastado (cuenta para el tope) y no se reintenta.
            _log.LogWarning(ex, "Outbound {Line}: falló el envío a {Lead}", line.InstanceName, lead.Name);
            contact.Status = OutboundContact.Failed;
            contact.Error = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;
            msg.Status = MessageDeliveryStatus.Failed;
        }
        await _db.SaveChangesAsync(ct);
    }

    // ── Mensaje ────────────────────────────────────────────────────────────────────────

    public string Render(Lead lead, Product product, EvolutionInstance line, string senderName)
    {
        var template = string.IsNullOrWhiteSpace(line.OutboundTemplate) ? DefaultTemplateFor(product.ProductKey) : line.OutboundTemplate!;
        var text = FillTemplate(template, lead, product, senderName);
        // Spin-text {a|b} y el resto de los placeholders de siempre ({saludo}, {nombre}...).
        return _renderer.RenderTemplate(text, lead, product);
    }

    /// <summary>El segundo mensaje de la línea para este lead (mismos placeholders que la apertura).</summary>
    public string RenderFollowup(Lead lead, Product product, EvolutionInstance line, string senderName) =>
        _renderer.RenderTemplate(FillTemplate(line.OutboundFollowupTemplate ?? "", lead, product, senderName), lead, product);

    /// <summary>
    /// Nombre del negocio usable en "hablo con X?": el de Maps suele venir con todo el SEO adentro
    /// ("Nails Studio Palermo | Uñas esculpidas - Kapping"). Se corta en el primer separador y, si queda
    /// largo o raro, se devuelve null (el mensaje sale sin esa pregunta).
    /// </summary>
    public static string? BusinessName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var n = Regex.Split(name, @"\s[|\-–—·•:/]\s|\s?[|•·]\s?|\(|,")[0].Trim();
        n = Regex.Replace(n, @"[®™]", "").Trim();
        // Nombres de Instagram con letras "de fantasía" (𝙎𝙋 𝘿𝙖𝙣𝙘𝙚 𝘾𝙚𝙣𝙩𝙚𝙧, Ｃｏｒｅ): NFKC las vuelve letras comunes.
        n = n.Normalize(System.Text.NormalizationForm.FormKC);
        // "Psicóloga Diana Usach" / "Lic. Juan Pérez" → "Diana Usach": se le habla a la persona, no al título.
        n = Regex.Replace(n, @"^(psic[oó]log[oa]s?|lic\.?|licenciad[oa]|dra?\.?|doctor[a]?)\s+", "", RegexOptions.IgnoreCase).Trim();
        if (n.Length < 3 || n.Length > 32) return null;
        if (n.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length > 5) return null;
        // Todo en mayúsculas grita: se pasa a "Título".
        if (n.Any(char.IsLetter) && n.Where(char.IsLetter).All(char.IsUpper) && n.Length > 4)
            n = System.Globalization.CultureInfo.GetCultureInfo("es-AR").TextInfo.ToTitleCase(n.ToLowerInvariant());
        return n;
    }

    /// <summary>Con qué nombre se presenta: el de la línea, o el de pila de la persona de la app.</summary>
    public async Task<string?> SenderNameAsync(EvolutionInstance line, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(line.OutboundSenderName)) return line.OutboundSenderName!.Trim();
        var id = await HandoffSellerAsync(line.ProductKey, ct);
        if (id is null) return null;
        var name = await _db.Sellers.AsNoTracking().Where(s => s.Id == id).Select(s => s.DisplayName).FirstOrDefaultAsync(ct);
        return name?.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
    }

    /// <summary>La persona que sigue las charlas de la app (pase de la pre-calificación, /onboarding-apps).</summary>
    public Task<Guid?> HandoffSellerAsync(string? productKey, CancellationToken ct) =>
        _db.OnboardingConfigs.AsNoTracking()
            .Where(c => c.ProductKey == productKey)
            .Select(c => c.HandoffSellerId)
            .FirstOrDefaultAsync(ct);

    // ── Respuesta ──────────────────────────────────────────────────────────────────────

    /// <summary>
    /// El lead contestó la apertura. Acá solo se anota que contestó una persona (no el saludo automático); qué
    /// se hace con la respuesta lo decide el tick cuando deja de escribir (<see cref="ResolveRepliesAsync"/>): la
    /// gente contesta en varios mensajes ("hola" / "decime" / "no gracias, ya tenemos sistema") y decidir con el
    /// primero pasaba como interesados a los que estaban por decir que no. No guarda: lo persiste quien llama.
    /// </summary>
    public async Task OnReplyAsync(Lead lead, DateTimeOffset at, string? text, CancellationToken ct)
    {
        var contact = await _db.OutboundContacts
            .FirstOrDefaultAsync(c => c.LeadId == lead.Id && c.Status != OutboundContact.Reserved, ct);
        if (contact is not null && !lead.Tags.Contains(PersonHandoffService.Tag))
        {
            if (lead.Tags.Contains(RejectedTag))
            {
                // Había dicho que no. Solo vuelve a una persona si ahora pide algo (precio, info, una llamada).
                if (!ShowsInterest(text, afterQuestion: true)) return;
                lead.Tags = lead.Tags.Where(t => t != RejectedTag).ToList();
                lead.Status = LeadStatus.Replied;
                lead.ClosedAt = null;
                await _handoff.HandoffAsync(lead, await HandoffSellerAsync(lead.ProductKey, ct), "volvió a escribir al outbound", text,
                    $"Le escribimos desde la línea outbound: {contact.Message}\nHabía dicho que no y ahora pide algo.", ct, mute: true,
                    quote: Quote(new[] { text }));
                return;
            }
            if (contact.RepliedAt is null)
            {
                if (IsAutoGreeting(text, at, contact.SentAt))
                {
                    _log.LogInformation("Outbound: saludo automático de {Lead} ({Sec:0}s), se espera a que conteste una persona",
                        lead.Id, (at - (contact.SentAt ?? at)).TotalSeconds);
                    return;
                }
                contact.RepliedAt = at;
            }
            return;
        }
        // Contestó el DM en frío por Instagram de un lead del outbound: mismo pase (una sola vez).
        if (lead.IgDmSentAt is not null && lead.Tags.Contains(ReservedTag) && !lead.Tags.Contains(PersonHandoffService.Tag)
            && !lead.Tags.Contains(RejectedTag) && !IsAutoGreeting(text, at, lead.IgDmSentAt))
        {
            // El DM pregunta "tenes sistema de…?": un "no" es justo a quien buscamos y pasa a la persona.
            if (IsNegativeReply(text, afterQuestion: true))
            {
                Reject(lead, new[] { text }, at);
                return;
            }
            await _handoff.HandoffAsync(lead, await HandoffSellerAsync(lead.ProductKey, ct), "contestó el DM de Instagram del outbound", text,
                "Le escribimos por Instagram (DM en frío) desde la cuenta de la app.", ct, mute: true, quote: Quote(new[] { text }));
        }
    }

    /// <summary>
    /// Qué se hace con los que contestaron, cuando dejan de escribir (Outbound:FollowupDelaySeconds desde su último
    /// mensaje, 60 por defecto). Reemplaza al envío del segundo mensaje y al pase inmediato (14/12/2026):
    ///   antes del segundo mensaje: dijo que no / ya tiene sistema / número equivocado → se cierra, sin pase;
    ///                              ya le escribió una persona → pase; si no, sale el segundo mensaje (Eric 02/12/2026);
    ///   después del segundo:       dijo que no o que ya tiene sistema → se cierra; cualquier otra cosa → pase a la
    ///                              persona de la app, con lo que dijo el lead en el aviso.
    /// En el outbound del 02 al 11/12 unos 34 de 51 pases eran rechazos: el aviso de quien pedía precio llegaba
    /// mezclado con los "no, gracias", todos con el mismo texto.
    /// </summary>
    private async Task ResolveRepliesAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var delay = TimeSpan.FromSeconds(Math.Max(15, _config.GetValue("Outbound:FollowupDelaySeconds", 60)));
        // Solo charlas con movimiento reciente: a nadie que contestó hace días le sale ahora un segundo mensaje.
        var since = now.AddHours(-48);
        var pending = await _db.OutboundContacts
            .Include(c => c.Lead)
            .Where(c => c.Status == OutboundContact.Sent && c.RepliedAt != null
                && c.Lead!.LastInboundAt != null
                // Los de la repregunta sin contestar también, para cerrarlos a las 48 h.
                && (c.Lead!.LastInboundAt >= since || (c.CounterSentAt != null && c.CounterSentAt < since))
                && !c.Lead!.Tags.Contains(PersonHandoffService.Tag) && !c.Lead!.Tags.Contains(RejectedTag))
            .ToListAsync(ct);
        if (pending.Count == 0) return;

        var names = pending.Select(c => c.InstanceName).Distinct().ToList();
        var lines = await _db.EvolutionInstances.Where(i => names.Contains(i.InstanceName)).ToDictionaryAsync(i => i.InstanceName, ct);
        var products = new Dictionary<string, Product?>();

        foreach (var contact in pending)
        {
            var lead = contact.Lead!;
            var chat = await _db.ConversationMessages.AsNoTracking()
                .Where(m => m.LeadId == lead.Id && m.Timestamp >= contact.SentAt)
                .OrderBy(m => m.Timestamp)
                .Select(m => new { m.Direction, m.Timestamp, m.Text })
                .ToListAsync(ct);
            var replies = chat.Where(m => m.Direction == MessageDirection.Inbound && m.Timestamp >= contact.RepliedAt
                && !AiSuggestionService.IsAutoResponder(m.Text)).ToList();
            if (replies.Count == 0 || now - replies[^1].Timestamp < delay) continue; // todavía escribiendo

            var followupAt = contact.FollowupSentAt;
            var counterAt = contact.CounterSentAt;
            // Lo que escribió una persona nuestra después de que contestó (nuestro segundo mensaje y la repregunta no cuentan).
            var manual = chat.Any(m => m.Direction == MessageDirection.Outbound && m.Timestamp > contact.RepliedAt
                && !(followupAt is { } fs && Math.Abs((m.Timestamp - fs).TotalSeconds) < 2)
                && !(counterAt is { } cs && Math.Abs((m.Timestamp - cs).TotalSeconds) < 2));
            var handoffId = await HandoffSellerAsync(lead.ProductKey, ct);
            lines.TryGetValue(contact.InstanceName, out var line);
            // La línea pudo cambiar de app después de escribirle (tel_motorola pasó de TurnosPro a PlayCrew el 01/12): a un
            // salón no le puede salir la propuesta de canchas. Sin segundo mensaje de SU app, sigue una persona.
            var hasFollowup = line is not null && line.ProductKey == lead.ProductKey && !string.IsNullOrWhiteSpace(line.OutboundFollowupTemplate);

            // Dijo que ya tiene sistema y le salió la repregunta: vale lo que contestó después.
            if (counterAt is not null)
            {
                var answer = replies.Where(r => r.Timestamp > counterAt).Select(r => r.Text).ToList();
                if (answer.Count == 0 && !manual)
                {
                    if (now - counterAt < TimeSpan.FromHours(48)) continue;
                    Reject(lead, replies.Select(r => r.Text).ToList(), now);
                }
                else if (!manual && answer.Any(KeepsOwnSystem) && !answer.Any(t => ShowsInterest(t, afterQuestion: true)))
                {
                    Reject(lead, answer, now);
                }
                else
                {
                    var asked = chat.Where(m => m.Direction == MessageDirection.Outbound && m.Timestamp >= counterAt)
                        .Select(m => m.Text).FirstOrDefault();
                    var last = answer.Count > 0 ? answer : replies.Select(r => r.Text).ToList();
                    await _handoff.HandoffAsync(lead, handoffId, "ya tiene sistema pero contestó la repregunta", last[^1],
                        $"Le escribimos desde la línea outbound: {contact.Message}\nDijo que ya tiene sistema y le preguntamos: {asked}",
                        ct, mute: true, quote: Quote(last));
                }
                await _db.SaveChangesAsync(ct);
                continue;
            }

            var canWrite = line is not null && line.ProductKey == lead.ProductKey && !line.ListenOnly && line.Status == InstanceStatus.Connected;

            if (followupAt is null)
            {
                var said = replies.Select(r => r.Text).ToList();
                if (manual)
                {
                    await _handoff.HandoffAsync(lead, handoffId, "contestó al outbound", said[^1],
                        $"Le escribimos desde la línea outbound: {contact.Message}\nYa le escribieron a mano: no salió el segundo mensaje.",
                        ct, mute: true, quote: Quote(said));
                }
                else if (said.Any(t => IsNegativeReply(t)) && !said.Any(t => ShowsInterest(t)))
                {
                    if (canWrite && CounterQuestionFor(lead, said) is { } question)
                    {
                        await SendCounterAsync(line!, contact, lead, question, handoffId, said, ct);
                        continue;
                    }
                    Reject(lead, said, now);
                }
                else if (hasFollowup && !line!.ListenOnly && line.Status == InstanceStatus.Connected)
                {
                    if (!products.TryGetValue(lead.ProductKey, out var product))
                        products[lead.ProductKey] = product = await _db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.ProductKey == lead.ProductKey, ct);
                    if (product is null) continue;
                    await SendFollowupAsync(line, contact, lead, product, handoffId, said, ct);
                    continue; // SendFollowupAsync ya guardó
                }
                else if (hasFollowup && now - replies[^1].Timestamp < TimeSpan.FromHours(2))
                {
                    continue; // la línea está caída ahora: se le da 2 h antes de pasárselo a una persona
                }
                else
                {
                    // La línea no tiene segundo mensaje (o no pudo mandarlo): sigue una persona.
                    await _handoff.HandoffAsync(lead, handoffId, "contestó al outbound", said[^1],
                        $"Le escribimos desde la línea outbound: {contact.Message}", ct, mute: true, quote: Quote(said));
                }
                await _db.SaveChangesAsync(ct);
                continue;
            }

            // Ya salió el segundo mensaje ("tenes sistema para…?" + la propuesta): vale lo que contestó después.
            // Lo que llega pegado al segundo mensaje es el saludo automático del negocio, salvo que diga que sí o que no.
            var after = replies.Where(r => r.Timestamp > followupAt
                    && (r.Timestamp - followupAt > AutoGreetingWindow || IsNegativeReply(r.Text, afterQuestion: true) || ShowsInterest(r.Text)))
                .Select(r => r.Text).ToList();
            if (after.Count == 0) continue;
            if (!manual && after.Any(t => IsNegativeReply(t, afterQuestion: true)) && !after.Any(t => ShowsInterest(t, afterQuestion: true)))
            {
                if (canWrite && CounterQuestionFor(lead, after) is { } question)
                {
                    await SendCounterAsync(line!, contact, lead, question, handoffId, after, ct);
                    continue;
                }
                Reject(lead, after, now);
            }
            else
            {
                var second = chat.Where(m => m.Direction == MessageDirection.Outbound && m.Timestamp >= followupAt)
                    .Select(m => m.Text).FirstOrDefault();
                await _handoff.HandoffAsync(lead, handoffId, "contestó al outbound", after[^1],
                    $"Le escribimos desde la línea outbound: {contact.Message}\nContestó y le salió solo el segundo: {second}",
                    ct, mute: true, quote: Quote(after));
            }
            await _db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// Segundo mensaje de la apertura (Eric 02/12/2026), para quien contestó la primera y no dijo que no. Se marca y
    /// se registra ANTES de mandar: nunca sale dos veces, y el eco fromMe del webhook (~1 s) no se toma como manual.
    /// </summary>
    private async Task SendFollowupAsync(EvolutionInstance line, OutboundContact contact, Lead lead, Product product,
        Guid? handoffId, IReadOnlyList<string?> said, CancellationToken ct)
    {
        var sender = await SenderNameAsync(line, ct) ?? "";
        var sentAt = DateTimeOffset.UtcNow;
        contact.FollowupSentAt = sentAt;
        await SendInChatAsync(line, contact, lead, CopyStyle.Clean(RenderFollowup(lead, product, line, sender)), sentAt,
            "el segundo mensaje", handoffId, said, ct);
    }

    /// <summary>La repregunta a quien dijo que ya tiene sistema. Queda anotado que usa otro: no se le vuelve a escribir en frío.</summary>
    private async Task SendCounterAsync(EvolutionInstance line, OutboundContact contact, Lead lead, string question,
        Guid? handoffId, IReadOnlyList<string?> said, CancellationToken ct)
    {
        var sentAt = DateTimeOffset.UtcNow;
        contact.CounterSentAt = sentAt;
        if (string.IsNullOrWhiteSpace(lead.BookingPlatform))
            lead.BookingPlatform = SaidPlatform(string.Join(" / ", said), lead.ProductKey) ?? "otro sistema (lo dijo)";
        await SendInChatAsync(line, contact, lead, CopyStyle.Clean(question), sentAt, "la repregunta", handoffId, said, ct);
    }

    /// <summary>Mensaje automático dentro de una charla del outbound: se registra antes de mandarlo y no se reintenta.</summary>
    private async Task SendInChatAsync(EvolutionInstance line, OutboundContact contact, Lead lead, string text, DateTimeOffset sentAt,
        string what, Guid? handoffId, IReadOnlyList<string?> said, CancellationToken ct)
    {
        var msg = new ConversationMessage
        {
            Id = Guid.NewGuid(),
            LeadId = lead.Id,
            SellerId = lead.SellerId,
            Direction = MessageDirection.Outbound,
            Status = MessageDeliveryStatus.Sent,
            Text = text,
            EvolutionInstance = line.InstanceName,
            Timestamp = sentAt,
            IsRead = true,
        };
        _db.ConversationMessages.Add(msg);
        lead.LastNudgeAt = sentAt;
        lead.UpdatedAt = sentAt;
        await _db.SaveChangesAsync(ct);

        try
        {
            var typing = Math.Clamp(text.Length / 12, 6, 20);
            await _evo.SetPresenceTypingAsync(line.InstanceName, $"{lead.WhatsappPhone}@s.whatsapp.net", typing, ct);
            var ok = await _evo.SendTextAsync(line.InstanceName, lead.WhatsappPhone!, text, ct);
            if (!ok) throw new InvalidOperationException("Evolution rechazó el envío");
            _log.LogInformation("Outbound {Line}: {What} a {Lead}", line.InstanceName, what, lead.Name);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // No se reintenta (pudo haber salido): sigue una persona.
            _log.LogWarning(ex, "Outbound {Line}: falló {What} a {Lead}", line.InstanceName, what, lead.Name);
            msg.Status = MessageDeliveryStatus.Failed;
            await _handoff.HandoffAsync(lead, handoffId, "contestó al outbound", said.Count > 0 ? said[^1] : null,
                $"Le escribimos desde la línea outbound: {contact.Message}\nNo pude mandarle {what}: seguí vos.",
                ct, mute: true, quote: Quote(said));
        }
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Dijo que no, que ya tiene sistema o que el número es de otro: queda Perdido, con una nota de lo que dijo y
    /// sin aviso a nadie. Si nombró el sistema que usa (o dijo que tiene uno) se guarda en el lead, así el ranking
    /// lo muestra y no se le vuelve a escribir. No guarda: lo persiste quien llama.
    /// </summary>
    private void Reject(Lead lead, IReadOnlyList<string?> said, DateTimeOffset now)
    {
        var all = string.Join(" / ", said.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t!.Trim()));
        var wrong = said.Any(IsWrongNumberReply);
        lead.Status = LeadStatus.Lost;
        lead.ClosedAt ??= now;
        lead.BotMutedAt ??= now;
        if (!lead.Tags.Contains(RejectedTag)) lead.Tags = lead.Tags.Append(RejectedTag).ToList();
        if (!wrong && string.IsNullOrWhiteSpace(lead.BookingPlatform) && SaidPlatform(all, lead.ProductKey) is { } platform)
            lead.BookingPlatform = platform;
        lead.UpdatedAt = now;
        _db.LeadNotes.Add(new LeadNote
        {
            Id = Guid.NewGuid(),
            LeadId = lead.Id,
            Kind = LeadNoteKind.System,
            Text = (wrong ? "Outbound: el número no es de ese negocio. Dijo: " : "Outbound: contestó que no. Dijo: ")
                 + (all.Length > 400 ? all[..400] + "…" : all),
            CreatedAt = now,
        });
        _log.LogInformation("Outbound: {Lead} contestó que no ({Why}), queda Perdido sin pase", lead.Id, wrong ? "número equivocado" : "no le interesa");
    }

    /// <summary>Lo que dijo el lead, para el aviso a la persona: sus últimos mensajes, corto.</summary>
    internal static string? Quote(IEnumerable<string?> said)
    {
        var parts = said.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => Regex.Replace(t!.Trim(), @"\s+", " ")).ToList();
        if (parts.Count == 0) return null;
        var q = string.Join(" / ", parts.TakeLast(3));
        return q.Length > 220 ? q[..220] + "…" : q;
    }

    /// <summary>
    /// Respuesta que corta la charla: número equivocado, no le interesa, o ya tiene sistema. Sin IA: palabras.
    /// Si en el mismo mensaje pide algo (info, precio, una llamada) no es un no ("ya tenemos sistema pero pasame
    /// la info"). <paramref name="afterQuestion"/>: ya le salió el segundo mensaje, que pregunta "tenes sistema
    /// para…?": ahí un "no" o "no, lo manejamos por whatsapp" quiere decir que NO tiene sistema, o sea que es
    /// justo a quien buscamos, y pasa a la persona.
    /// </summary>
    internal static bool IsNegativeReply(string? text, bool afterQuestion = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = CopyStyle.Clean(text).ToLowerInvariant().Trim();
        if (ShowsInterest(t, afterQuestion)) return false;
        if (afterQuestion && (BareNoRx.IsMatch(t) || NoSystemRx.IsMatch(t)) && !ExplicitRejectRx.IsMatch(t)) return false;
        return BareNoRx.IsMatch(t) || NegativeRx.IsMatch(t);
    }

    /// <summary>
    /// Pide algo concreto: info, precio, una demo, que lo llamen. Con esto nunca se cierra solo. "Contame" solo vale
    /// después de la propuesta (<paramref name="afterQuestion"/>): antes es la respuesta de cortesía a "te queria
    /// hacer una consulta".
    /// </summary>
    internal static bool ShowsInterest(string? text, bool afterQuestion = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = CopyStyle.Clean(text).ToLowerInvariant();
        return InterestRx.IsMatch(t) || (afterQuestion && TellMeRx.IsMatch(t));
    }

    /// <summary>Repreguntas de GymHero a quien dice que ya tiene sistema (textos de Eric, 30/12/2026).</summary>
    public const string CounterReminders = "pero el tuyo envia recordatorios de cuota por whatsapp?";
    public const string CounterApp = "y tu sistema tiene app para tus alumnos para iphone y android?";

    /// <summary>
    /// Qué repreguntarle a quien contestó que ya tiene sistema, o null si no corresponde: otra app, número equivocado,
    /// dijo que no le interesa o que no le escriban, o ya es cliente nuestro. Mitad y mitad, fijo por lead, para poder
    /// comparar cuál rinde; al que nombró su app no se le pregunta si tiene app.
    /// </summary>
    internal static string? CounterQuestionFor(Lead lead, IReadOnlyList<string?> said)
    {
        if (lead.ProductKey != ProspectScorer.GymHero) return null;
        var texts = said.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => CopyStyle.Clean(t!).ToLowerInvariant().Trim()).ToList();
        if (texts.Any(t => WrongNumberRx.IsMatch(t) || LeaveAloneRx.IsMatch(t))) return null;
        var platforms = texts.Select(t => SaidPlatform(t, lead.ProductKey)).Where(p => p is not null).ToList();
        if (platforms.Count == 0 || platforms.Any(p => p!.EndsWith(ProspectScorer.OwnClientMark, StringComparison.Ordinal))) return null;
        if (texts.Any(t => MentionsAppRx.IsMatch(t))) return CounterReminders;
        return lead.Id.ToByteArray()[0] % 2 == 0 ? CounterReminders : CounterApp;
    }

    /// <summary>Contestó la repregunta diciendo que su sistema ya lo hace, o que no quiere. Un "no" pelado es que no lo tiene.</summary>
    internal static bool KeepsOwnSystem(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = CopyStyle.Clean(text).ToLowerInvariant().Trim();
        if (LeaveAloneRx.IsMatch(t)) return true;
        if (t.Contains("pero")) return false;
        return ItDoesRx.IsMatch(t) || IsNegativeReply(t, afterQuestion: true);
    }

    private static readonly Regex LeaveAloneRx = new(
        @"no me interesa|no nos interesa|no estoy interesad|no estamos interesad|no necesit|no molest|no (me |nos )?escrib|dar de baja|\bspam\b|bloque",
        RegexOptions.Compiled);

    private static readonly Regex MentionsAppRx = new(@"\b(app|apps|aplicacion)\b", RegexOptions.Compiled);

    private static readonly Regex ItDoesRx = new(
        @"^(si+|sisi|sip|sep|claro|obvio|exacto|correcto|tal cual|tambien|todo)\b|\bya (lo |los |la )?(hace|tiene|envia|manda|incluye)\b",
        RegexOptions.Compiled);

    /// <summary>El número (o la cuenta) no es de ese negocio.</summary>
    internal static bool IsWrongNumberReply(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return WrongNumberRx.IsMatch(CopyStyle.Clean(text).ToLowerInvariant());
    }

    /// <summary>
    /// El sistema que dijo que usa ("usamos alquila tu cancha" → ATC Sports), "otro sistema" si dijo que tiene
    /// uno sin nombrarlo, o null. Va a <see cref="Lead.BookingPlatform"/> con "(lo dijo)".
    /// </summary>
    internal static string? SaidPlatform(string? text, string? productKey)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = CopyStyle.Clean(text).ToLowerInvariant();
        if (SaysAtcRx.IsMatch(t)) return "ATC Sports (lo dijo)";
        var named = ProspectScorer.BookingPlatformIn(t, productKey) ?? ProspectScorer.BookingPlatformIn(t.Replace(" ", ""), productKey);
        if (named is not null) return named.EndsWith(ProspectScorer.OwnClientMark, StringComparison.Ordinal) ? named : $"{named} (lo dijo)";
        return HasSystemRx.IsMatch(t) ? "otro sistema (lo dijo)" : null;
    }

    private static readonly Regex BareNoRx = new(@"^\s*(no+|nop|nope)[\s.!,]*$", RegexOptions.Compiled);

    private static readonly Regex ExplicitRejectRx = new(
        @"no,? (muchas )?gracias|no,? te agradezco|no me interesa|no nos interesa|no estoy interesad|no estamos interesad|no necesit",
        RegexOptions.Compiled);

    /// <summary>"No tengo sistema", dicho de las formas en que lo dicen (después de la pregunta del segundo mensaje).</summary>
    private static readonly Regex NoSystemRx = new(
        @"\bno (la tengo|lo tengo|la tenemos|lo tenemos)\b|" +
        @"\bno (tenemos|tengo|usamos|uso|contamos con|cuento con|estamos usando)( (ningun[oa]?|nada|un|una|sistema|app|aplicacion|reservas?|todavia|aun)\b|[\s.,!]*$)|" +
        @"\blo (manejamos|llevamos|hacemos) (con|por|a|en)\b|todo a mano|\ben (un |una )?(cuaderno|excel|planilla)\b",
        RegexOptions.Compiled);

    private static readonly Regex NegativeRx = new(
        @"equivocad|confundiste|no es aca|no es este|no soy yo|no somos|no me interesa|no nos interesa|no estoy interesad|no estamos interesad|" +
        @"no,? (muchas )?gracias|no,? te agradezco|no necesit|por el momento no|por ahora no|estamos bien asi|" +
        @"ya tenemos|ya tengo|ya usamos|ya uso|ya trabajamos|ya contamos|ya manejamos|ya contratad|estamos con|" +
        @"tenemos (un |nuestro |el )?(propio )?sistema|tenemos uno|contamos con (un|uno|nuestro|sistema|una app|app)\b|sistema propio|propio sistema|nos manejamos con|" +
        @"^(si+|sisi|sip)[\s,.!]+(ya )?(tenemos|tengo|contamos|usamos)\b|" +
        @"usamos atc|con atc|\bel atc\b|alquilar? tu cancha|easycancha|playtomic|crossfy|accesogym|glofox|virtuagym|trainingym|wodify|wodbuster|aimharder|boxmagic|" +
        @"fitco|mindbody|agendapro|" +
        @"no soy (el |la )?due|no (soy|somos|es) (un |una |de (ese|este) )?(club|gimnasio|gym|complejo)|no tengo (alumnos|socios|canchas|un club|un gimnasio)|" +
        @"gracias igual|igual gracias|gracias de tod[ao]s (formas|modos|maneras)|agradecemos (la|tu|su) propuesta|gracias por la propuesta igual|" +
        @"no molest|no escrib|dar de baja|\bspam\b|bloque", RegexOptions.Compiled);

    private static readonly Regex WrongNumberRx = new(
        @"equivocad|confundiste|no es aca|no es este|no soy yo|no soy (el |la )?due|" +
        @"no (soy|somos|es) (un |una |de (ese|este) )?(club|gimnasio|gym|complejo)|no tengo (alumnos|socios|canchas|un club|un gimnasio)",
        RegexOptions.Compiled);

    private static readonly Regex InterestRx = new(
        @"pasame|pasanos|pasa(me|nos)? (la |mas |toda la )?info|mandame|mandanos|enviame|envianos|mostrame|mostranos|" +
        @"\bdemo\b|precio|\bcosto|cuanto (sale|cuesta|vale|es|cobran)|que (sale|cuesta|incluye)|(?<!no )(?<!no me )(?<!no nos )\b(me|nos) interesa|" +
        @"llamame|llamanos|una llamada|coordin|\bagend(ar|amos|emos)\b|como funciona|de que se trata|\bver (un |una |el |la )?(ejemplo|demo|sistema|app)|probarl[oa]",
        RegexOptions.Compiled);

    private static readonly Regex TellMeRx = new(@"\bcontame\b|\bcontanos\b|\bcontame mas\b", RegexOptions.Compiled);

    private static readonly Regex SaysAtcRx = new(@"\batc\b|alquilar? tu cancha", RegexOptions.Compiled);

    private static readonly Regex HasSystemRx = new(
        @"ya tenemos|ya tengo|ya usamos|ya uso|ya contamos|ya manejamos|ya contratad|tenemos (un |nuestro |el )?(propio )?sistema|tenemos uno|" +
        @"contamos con (un|uno|nuestro|sistema|una app|app)\b|sistema propio|propio sistema|nos manejamos con|tenemos una app|" +
        @"^(si+|sisi|sip)[\s,.!]+(ya )?(tenemos|tengo|contamos|usamos)\b", RegexOptions.Compiled);

    /// <summary>Hasta acá después de nuestro mensaje, lo que llega es el saludo automático del negocio.</summary>
    internal static readonly TimeSpan AutoGreetingWindow = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Saludo automático de WhatsApp Business (o respuesta instantánea de Instagram), no una persona: llega a
    /// los 1-6 s de nuestro mensaje ("Gracias por comunicarte con…", "Bienvenida a…"), mientras que una persona
    /// tarda minutos (outbound 19-20/11: 11 automáticos entre 1 y 6 s, las 2 personas a los 11 y 17 min). No
    /// cuenta como respuesta: el contacto sigue sin contestar y el pase sale con lo primero que escriba alguien.
    /// </summary>
    internal static bool IsAutoGreeting(string? text, DateTimeOffset at, DateTimeOffset? sentAt)
        => (sentAt is { } s && at - s <= AutoGreetingWindow) || AiSuggestionService.IsAutoResponder(text);
}
