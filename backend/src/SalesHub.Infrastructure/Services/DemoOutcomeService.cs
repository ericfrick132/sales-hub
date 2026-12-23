using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SalesHub.Core.Domain.Entities;
using SalesHub.Core.Domain.Enums;
using SalesHub.Infrastructure.Persistence;

namespace SalesHub.Infrastructure.Services;

/// <summary>
/// Cierra el circuito anuncio → demo → cuenta → pago (Eric, 16/12/2026):
///  1. Le busca a cada cuenta de las apps su contacto en sales-hub, por teléfono o mail. Las apps casi nunca guardan el
///     anuncio en el alta (GymHero: 3 de 55), y el contacto sí lo tiene.
///  2. Deduce cómo terminó cada demo con lo que ya está registrado: quién entró al Meet, si abrió la cuenta, si le
///     mandaron la invitación después de la llamada, o si pidió cambiar el horario. Lo que no se puede saber queda sin clasificar para que lo marque una persona
///     en CRM → Demos. Lo que marcó una persona no se pisa nunca.
///  3. Le avisa a Meta quién abrió la cuenta gratis fuera de la web y el primer pago de los que vinieron de un anuncio.
/// </summary>
public class DemoOutcomeService
{
    public const string Came = "vino", NoShow = "no_vino", Moved = "reprogramo";
    public static readonly string[] Outcomes = { Came, NoShow, Moved };

    /// <summary>Por qué no compró el que vino a la demo.</summary>
    public static readonly Dictionary<string, string> Objections = new(StringComparer.Ordinal)
    {
        ["precio"] = "Precio", ["pensarlo"] = "Lo tiene que pensar", ["socio"] = "Lo decide con un socio",
        ["funcion"] = "Le falta una función", ["otro-sistema"] = "Ya usa otro sistema",
        ["todavia-no"] = "Arranca más adelante", ["no-califica"] = "No era para él", ["otro"] = "Otro motivo",
    };

    private static readonly RegexOptions Rx = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;
    /// <summary>Lo que escribe el contacto cuando no puede a esa hora.</summary>
    private static readonly Regex MovedRx = new(
        @"no (voy a |iba a )?pod(er|ía|ia)|no p(ude|uedo|uede)\b|pospon|reprogram|otro (momento|d[ií]a|horario)|imprevisto|inconveniente|complic(a|o|ó|ado|ada)\b|m[aá]s tarde\b|me qued(a|ar[ií]a) mejor", Rx);
    /// <summary>Lo que le escribe el vendedor al terminar la llamada: los datos para abrirle la cuenta o para pagar.</summary>
    private static readonly Regex ClosedCallRx = new(
        @"te mand[eé] (a tu correo |al mail )?la invitaci[oó]n|mand[eé] la invitaci[oó]n|habilitarte la prueba|nombre del gimnasio|nuestro alias|el alias nuestro|ah[ií] te mand[eé]", Rx);

    private readonly ApplicationDbContext _db;
    private readonly MetaConversionQueue _meta;
    private readonly GoogleCalendarClient _calendar;
    private readonly ILogger<DemoOutcomeService> _log;

    public DemoOutcomeService(ApplicationDbContext db, MetaConversionQueue meta, GoogleCalendarClient calendar, ILogger<DemoOutcomeService> log)
    {
        _db = db; _meta = meta; _calendar = calendar; _log = log;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var linked = await LinkTenantsAsync(ct);
        var inferred = await InferAsync(ct);
        var opened = await QueueNewAccountsAsync(ct);
        var paid = await QueueFirstPaymentsAsync(ct);
        _log.LogInformation("Demos: {Linked} cuentas con su contacto, {Inferred} demos clasificadas solas, {Opened} cuentas nuevas y {Paid} primeros pagos para Meta",
            linked, inferred, opened, paid);
    }

    /// <summary>Las cuentas anteriores a esta fecha se mandaron a mano el 23/12/2026: no se repiten.</summary>
    private static readonly DateTimeOffset AccountsFrom = new(2026, 12, 23, 0, 0, 0, TimeSpan.FromHours(-3));

    /// <summary>
    /// Cuentas gratis o de prueba de menos de 7 días, de contactos de un anuncio o de la landing, que la app no le avisó
    /// a Meta porque no se abrieron en la web (ver <see cref="MetaFunnel.UnreportedSignups"/>). Una por contacto.
    /// </summary>
    public async Task<int> QueueNewAccountsAsync(CancellationToken ct)
    {
        var since = DateTimeOffset.UtcNow - MetaConversionService.MaxEventAge;
        if (since < AccountsFrom) since = AccountsFrom.ToUniversalTime();
        var via = MetaFunnel.UnreportedSignups;
        var leads = await (
            from l in _db.Leads.AsNoTracking()
            where _db.AppTenants.Any(t => t.LeadId == l.Id && t.Status != "deleted" && t.CreatedAt >= since
                                          && t.SignupVia != null && via.Contains(t.SignupVia))
                  // Con otra cuenta ya avisada por la web, o de antes, no es un interesado nuevo.
                  && !_db.AppTenants.Any(t => t.LeadId == l.Id && (t.CreatedAt < since || t.SignupVia == "web"))
                  && !_db.MetaConversionEvents.Any(e => e.LeadId == l.Id && e.Stage == MetaFunnel.AccountCreated && !e.IsTest)
            select l).ToListAsync(ct);
        var report = leads.Where(l => MetaFunnel.Reportable(l, MetaFunnel.AccountCreated)).ToList();
        foreach (var l in report) _meta.Enqueue(l.Id, new[] { MetaFunnel.AccountCreated }, "cuenta");
        return report.Count;
    }

    /// <summary>
    /// Primeros pagos que Meta todavía acepta (menos de 7 días) de contactos que vinieron de un anuncio y que no se
    /// avisaron. Los clientes de antes quedan afuera, así que prenderlo no manda ventas viejas.
    /// </summary>
    public async Task<int> QueueFirstPaymentsAsync(CancellationToken ct)
    {
        var since = DateTimeOffset.UtcNow - MetaConversionService.MaxEventAge;
        var leads = await (
            from l in _db.Leads.AsNoTracking()
            where _db.AppTenants.Any(t => t.LeadId == l.Id && t.TotalPaid > 0 && t.Status != "deleted" && t.FirstPaidAt > since)
                  // Si otra cuenta suya ya pagaba de antes, no es un cliente nuevo.
                  && !_db.AppTenants.Any(t => t.LeadId == l.Id && t.TotalPaid > 0 && t.FirstPaidAt <= since)
                  && !_db.MetaConversionEvents.Any(e => e.LeadId == l.Id && e.Stage == MetaFunnel.FirstPaid && !e.IsTest)
            select l).ToListAsync(ct);
        var fromAds = leads.Where(MetaFunnel.CameFromAd).ToList();
        foreach (var l in fromAds) _meta.Enqueue(l.Id, new[] { MetaFunnel.FirstPaid }, "pago");
        return fromAds.Count;
    }

    /// <summary>
    /// Cuenta → contacto por los últimos 8 dígitos del teléfono o por el mail (el de la reserva, el del guion o uno que
    /// haya escrito en el chat). El contacto tiene que ser anterior al alta (hasta un día después, por las altas que hace
    /// el vendedor en la llamada): al que ya era cliente y después tocó un anuncio no lo trajo el anuncio. Entre varios,
    /// primero el que vino de un anuncio y después el más viejo.
    /// </summary>
    public async Task<int> LinkTenantsAsync(CancellationToken ct)
    {
        const string sql = """
            WITH t AS (
                SELECT id, product_key, created_at, lower(email) AS email, string_to_array(phones, ',') AS phones
                FROM app_tenants WHERE status <> 'deleted' AND created_at IS NOT NULL AND (phones IS NOT NULL OR email IS NOT NULL)
            ), lp AS (
                SELECT l.id, l.product_key, l.ad_id, l.created_at,
                       right(regexp_replace(coalesce(nullif(l.whatsapp_phone, ''), l.raw_phone, ''), '\D', '', 'g'), 8) AS p8
                FROM leads l WHERE l.product_key IN (SELECT DISTINCT product_key FROM t)
            ), le AS (
                SELECT l.id, l.product_key, l.ad_id, l.created_at, lower(x.email) AS email
                FROM leads l CROSS JOIN LATERAL (
                    SELECT o.email FROM lead_onboardings o WHERE o.lead_id = l.id AND o.email LIKE '%@%'
                    UNION SELECT substring(l.web_request_json::text FROM '[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z][A-Za-z]+')
                    UNION SELECT (regexp_matches(m.text, '[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z][A-Za-z]+', 'g'))[1]
                          FROM conversation_messages m WHERE m.lead_id = l.id AND m.direction = 1 AND m.text LIKE '%@%'
                ) x
                WHERE x.email IS NOT NULL AND (l.ad_id IS NOT NULL OR l.demo_scheduled_at IS NOT NULL)
                  AND l.product_key IN (SELECT DISTINCT product_key FROM t)
            ), by_mail AS (
                SELECT t.id AS tenant_id, le.id AS lead_id, le.ad_id, le.created_at, t.email
                FROM t JOIN le ON le.product_key = t.product_key AND le.email = t.email
                WHERE le.created_at <= t.created_at + interval '1 day'
            ), cand AS (
                SELECT t.id AS tenant_id, lp.id AS lead_id, 'tel' AS how, lp.ad_id, lp.created_at
                FROM t JOIN lp ON lp.product_key = t.product_key AND length(lp.p8) = 8 AND lp.p8 = ANY (t.phones)
                WHERE lp.created_at <= t.created_at + interval '1 day'
                UNION ALL
                -- Un contacto con los mails de varias cuentas distintas es un número nuestro cargando datos ajenos.
                SELECT tenant_id, lead_id, 'mail', ad_id, created_at FROM by_mail
                WHERE lead_id NOT IN (SELECT lead_id FROM by_mail GROUP BY lead_id HAVING count(DISTINCT email) > 1)
            ), best AS (
                SELECT DISTINCT ON (tenant_id) tenant_id, lead_id, how FROM cand
                ORDER BY tenant_id, (ad_id IS NULL), created_at
            )
            UPDATE app_tenants a SET lead_id = x.lead_id, lead_match = x.how
            FROM (SELECT t.id, best.lead_id, best.how FROM t LEFT JOIN best ON best.tenant_id = t.id) x
            WHERE a.id = x.id AND (a.lead_id IS DISTINCT FROM x.lead_id OR a.lead_match IS DISTINCT FROM x.how)
            """;
        _db.Database.SetCommandTimeout(120);
        await _db.Database.ExecuteSqlRawAsync(sql, ct);

        // El formulario de la demo no pide el nombre: cuando abre la cuenta, el contacto pasa a llamarse como el gimnasio.
        await _db.Database.ExecuteSqlRawAsync("""
            UPDATE leads l SET name = left(a.name, 256), updated_at = now()
            FROM app_tenants a WHERE a.lead_id = l.id AND a.name IS NOT NULL AND a.name <> ''
              AND lower(trim(coalesce(l.name, ''))) IN ('', 'lead', 'contacto whatsapp')
            """, ct);
        return await _db.AppTenants.CountAsync(t => t.LeadId != null && t.Status != "deleted", ct);
    }

    /// <summary>Clasifica las demos que ya pasaron (últimos 60 días) y que nadie marcó.</summary>
    public async Task<int> InferAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var since = now.AddDays(-60);
        var ended = now.AddHours(-1);
        // También se revisan las que el sistema ya había puesto: "pidió otro horario" pasa a "vino" si después se hizo.
        var leads = await _db.Leads
            .Where(l => l.DemoScheduledAt != null && l.DemoScheduledAt > since && l.DemoScheduledAt < ended
                        && (l.DemoOutcome == null || (l.DemoOutcomeBy == "auto" && l.DemoOutcome != Came))
                        && !l.Tags.Contains("sandbox"))
            .ToListAsync(ct);
        if (leads.Count == 0) return 0;
        var ids = leads.Select(l => l.Id).ToList();
        var tenants = (await _db.AppTenants.AsNoTracking().Where(t => t.LeadId != null && ids.Contains(t.LeadId.Value)).ToListAsync(ct))
            .ToLookup(t => t.LeadId!.Value);
        var messages = (await _db.ConversationMessages.AsNoTracking()
                .Where(m => ids.Contains(m.LeadId) && m.Timestamp > since)
                .Select(m => new { m.LeadId, m.Direction, m.Text, m.Timestamp }).ToListAsync(ct))
            .ToLookup(m => m.LeadId);
        var meets = await MeetsAsync(leads, now, ct);

        var n = 0;
        foreach (var l in leads)
        {
            var at = l.DemoScheduledAt!.Value;
            var msgs = messages[l.Id].Select(m => (Inbound: m.Direction == MessageDirection.Inbound, Text: m.Text ?? "", At: m.Timestamp)).ToList();
            var (outcome, note) = Infer(at, tenants[l.Id].ToList(), msgs, meets.GetValueOrDefault(l.Id));
            if (outcome is null || outcome == l.DemoOutcome) continue;
            l.DemoOutcome = outcome; l.DemoOutcomeNote = note; l.DemoOutcomeBy = "auto"; l.DemoOutcomeAt = now;
            n++;
            if (outcome == Came) _meta.Enqueue(l.Id, new[] { MetaFunnel.DemoAttended }, "auto");
        }
        if (n > 0) await _db.SaveChangesAsync(ct);
        return n;
    }

    /// <summary>Minutos en el Meet: del contacto, de los nuestros, y de los dos a la vez.</summary>
    public record Meet(int Guest, int Team, int Together);

    private static readonly Regex TeamNameRx = new(@"^(eric( n\w*)? frick|mateo zanone)\b", Rx);

    /// <summary>
    /// Asistencia real de las demos con Meet. El link es uno por contacto, así que quien aparece en las salas de varios
    /// contactos es del equipo (Mateo entra con otra cuenta de Google, no con la invitada). Para reconocerlo se leen todas
    /// las demos del último mes, que es lo que guarda Google, y solo si queda alguna sin clasificar.
    /// </summary>
    private async Task<Dictionary<Guid, Meet>> MeetsAsync(IReadOnlyList<Lead> open, DateTimeOffset now, CancellationToken ct)
    {
        var none = new Dictionary<Guid, Meet>();
        var since = now.AddDays(-30);
        if (!open.Any(l => l.DemoMeetUrl != null && l.DemoScheduledAt > since) || !await _calendar.IsConnectedAsync(ct)) return none;
        var settings = await _calendar.GetSettingsAsync(ct);
        var demos = await _db.Leads.AsNoTracking()
            .Where(l => l.DemoMeetUrl != null && l.DemoScheduledAt > since && l.DemoScheduledAt < now.AddHours(-1))
            .Select(l => new { l.Id, Url = l.DemoMeetUrl!, At = l.DemoScheduledAt!.Value }).ToListAsync(ct);
        var byLead = new Dictionary<Guid, List<GoogleCalendarClient.MeetGuest>>();
        foreach (var d in demos)
        {
            var (allowed, guests) = await _calendar.AttendanceAsync(settings, d.Url, d.At.AddHours(-1), d.At.AddHours(30), ct);
            if (!allowed)
            {
                _log.LogInformation("Demos: falta el permiso de asistencia del Meet (Onboarding de apps → Reconectar)");
                return none;
            }
            if (guests is { Count: > 0 }) byLead[d.Id] = guests;
        }
        return Attendance(byLead);
    }

    /// <summary>Separa a los nuestros de los contactos y suma minutos, sin base de datos ni red.</summary>
    public static Dictionary<Guid, Meet> Attendance(IReadOnlyDictionary<Guid, List<GoogleCalendarClient.MeetGuest>> byLead)
    {
        // Sin sesión de Google solo hay un nombre escrito a mano: dos "Juan" pueden ser dos contactos, tres ya no.
        var team = byLead.SelectMany(kv => kv.Value.Select(g => (g.Key, g.SignedIn, Lead: kv.Key))).Distinct()
            .GroupBy(x => (x.Key, x.SignedIn)).Where(g => g.Count() >= (g.Key.SignedIn ? 2 : 3)).Select(g => g.Key).ToHashSet();
        bool Ours(GoogleCalendarClient.MeetGuest g) => team.Contains((g.Key, g.SignedIn)) || TeamNameRx.IsMatch(g.Name.Trim());
        return byLead.ToDictionary(kv => kv.Key, kv =>
        {
            var ours = kv.Value.Where(Ours).ToList();
            var theirs = kv.Value.Where(g => !Ours(g)).ToList();
            return new Meet(Minutes(theirs, null), Minutes(ours, null), Minutes(theirs, ours));
        });

        // Minutos con al menos uno de "a" adentro (y, si se pasa "b", también uno de "b"), sin contar dos veces.
        static int Minutes(List<GoogleCalendarClient.MeetGuest> a, List<GoogleCalendarClient.MeetGuest>? b)
        {
            var cuts = a.Concat(b ?? new()).SelectMany(g => new[] { g.From, g.To }).Distinct().OrderBy(x => x).ToList();
            var total = TimeSpan.Zero;
            for (var i = 1; i < cuts.Count; i++)
            {
                bool In(List<GoogleCalendarClient.MeetGuest> l) => l.Any(g => g.From <= cuts[i - 1] && g.To >= cuts[i]);
                if (In(a) && (b is null || In(b))) total += cuts[i] - cuts[i - 1];
            }
            return (int)Math.Round(total.TotalMinutes);
        }
    }

    /// <summary>La regla, sin base de datos. Primero lo que prueba que la demo se hizo; pedir otro horario, al final.</summary>
    public static (string? Outcome, string? Note) Infer(DateTimeOffset demoAt, IReadOnlyList<AppTenant> tenants,
        IReadOnlyList<(bool Inbound, string Text, DateTimeOffset At)> messages, Meet? meet = null)
    {
        static string Day(DateTimeOffset d) => d.ToOffset(TimeSpan.FromHours(-3)).ToString("dd/MM");
        if (meet is { Together: >= 2 }) return (Came, $"Estuvo {meet.Together} min en la llamada");
        if (meet is { Guest: >= 2 }) return (Came, $"Entró {meet.Guest} min a la llamada y no se cruzó con nadie nuestro");
        var opened = tenants.Where(t => t.CreatedAt >= demoAt.AddHours(-1)).OrderBy(t => t.CreatedAt).FirstOrDefault();
        if (opened is not null) return (Came, $"Abrió su cuenta el {Day(opened.CreatedAt!.Value)}");
        var after = messages.FirstOrDefault(m => !m.Inbound && m.At > demoAt.AddMinutes(10) && m.At < demoAt.AddHours(6) && ClosedCallRx.IsMatch(m.Text));
        if (after.Text is not null) return (Came, "Después de la llamada le mandaron los datos para empezar");
        var moved = messages.FirstOrDefault(m => m.Inbound && m.At > demoAt.AddHours(-24) && m.At < demoAt.AddHours(30) && MovedRx.IsMatch(m.Text));
        if (moved.Text is not null) return (Moved, "Avisó que no podía a esa hora");
        // Solo si lo esperamos adentro: sin nadie en la sala, pudo ser una llamada por WhatsApp.
        if (meet is { Guest: < 2, Team: >= 5 }) return (NoShow, $"Lo esperamos {meet.Team} min en el Meet y no entró");
        return (null, null);
    }

    /// <summary>Lo marca una persona.</summary>
    public async Task<Lead?> SetAsync(Guid leadId, string? outcome, string? objection, string? note, CancellationToken ct)
    {
        var l = await _db.Leads.FirstOrDefaultAsync(x => x.Id == leadId && x.DemoScheduledAt != null, ct);
        if (l is null) return null;
        var before = l.DemoOutcome;
        l.DemoOutcome = outcome;
        l.DemoObjection = outcome == Came ? objection : null;
        l.DemoOutcomeNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim()[..Math.Min(note.Trim().Length, 256)];
        l.DemoOutcomeBy = outcome is null ? null : "persona";
        l.DemoOutcomeAt = outcome is null ? null : DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        if (outcome == Came && before != Came) _meta.Enqueue(l.Id, new[] { MetaFunnel.DemoAttended }, "persona");
        return l;
    }
}
