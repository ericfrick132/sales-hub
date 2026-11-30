using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SalesHub.Core.Domain.Entities;
using SalesHub.Core.Domain.Enums;
using SalesHub.Infrastructure.Arca;
using SalesHub.Infrastructure.Instagram;
using SalesHub.Infrastructure.Persistence;

namespace SalesHub.Infrastructure.Services.Outbound;

/// <summary>
/// Piloto automático del outbound (<see cref="ProspectAutopilot"/>, hoy EFCloud). En cada pasada:
///   1. Si está en horario y quedan búsquedas en el día, hace UNA búsqueda (primero busca, después califica: Eric
///      30/11/2026). No espera a que falten leads: cuantos más hay, mejor elige la línea a quién escribirle.
///   2. Elige el rubro del nomenclador por muestreo de Thompson: valor = tasa de respuesta del rubro (lo aprendido
///      de la línea, <see cref="ProspectLearning"/>, arrancando por lo esperado para su nivel de idea) × leads
///      alcanzables que trae cada búsqueda en ese rubro. Los rubros con pocos datos salen a veces igual: así prueba
///      ideas nuevas sin dejar de darle más a lo que funciona.
///   3. Elige la ciudad (también por cómo contestan) y el término, sin repetir una combinación ya buscada en
///      <see cref="RepeatAfter"/> (Places traería lo mismo).
/// Los leads que trae se nutren y puntúan solos (OutboundWorker) y la línea outbound les escribe a los mejores.
///
/// Quién busca (<see cref="ProspectAutopilot.Source"/>): "extension" (por defecto, gratis) = la extensión de Chrome
/// de la Mac pide la próxima búsqueda (<see cref="NextExtensionTaskAsync"/>), la hace en Google Maps y devuelve los
/// negocios (<see cref="CompleteExtensionTaskAsync"/>); "places" = el servidor busca solo con la API de Places (paga).
/// </summary>
public class ProspectAutopilotService
{
    private readonly ApplicationDbContext _db;
    private readonly ProspectService _prospects;
    private readonly ILogger<ProspectAutopilotService> _log;

    /// <summary>Una combinación rubro × zona × término no se repite antes de esto.</summary>
    public static readonly TimeSpan RepeatAfter = TimeSpan.FromDays(120);
    /// <summary>Mínimo entre dos búsquedas automáticas de la misma app (que no queme las del día de golpe).</summary>
    public static readonly TimeSpan MinGap = TimeSpan.FromMinutes(12);
    /// <summary>
    /// Lo que se espera que rinda una búsqueda antes de tener datos (leads alcanzables por búsqueda): más si el rubro
    /// tiene términos de Maps escritos a mano, menos si el término sale de la descripción del nomenclador (suele no
    /// ser como busca la gente). Los datos lo corrigen en las dos direcciones.
    /// </summary>
    private const double PriorYieldCurated = 1.5, PriorYieldDerived = 0.4, PriorYieldWeight = 2;
    /// <summary>Recién al día una búsqueda cuenta para el rendimiento (antes sus leads todavía no se analizaron).</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromDays(1);
    /// <summary>Sin línea outbound todavía, se informa como si mandara esto por día.</summary>
    private const int DefaultDailyCap = 10;
    /// <summary>
    /// Cada cuánto se recalcula el puntaje de los leads pendientes de la app: así lo aprendido de las respuestas
    /// (parte "cómo responde el rubro") reordena también a los que ya estaban cargados, no solo a los nuevos.
    /// </summary>
    private static readonly TimeSpan RescoreEvery = TimeSpan.FromHours(1);
    private static readonly ConcurrentDictionary<string, DateTimeOffset> LastRescore = new();

    public ProspectAutopilotService(ApplicationDbContext db, ProspectService prospects, ILogger<ProspectAutopilotService> log)
    {
        _db = db; _prospects = prospects; _log = log;
    }

    public static IEnumerable<ProspectScorer.Zone> AllZones => ProspectScorer.Zones.Concat(ProspectScorer.Cities);

    /// <summary>Waiting = leads esperando a la línea (analizados o analizándose, con puntaje suficiente).</summary>
    public sealed record Status(int SearchesToday, int FoundToday, int Waiting, int DailyCap, int MinScore,
        bool RequireWhatsapp, int Lines);

    public sealed record Pick(string Code, string Description, int Fit, string ZoneKey, string ZoneLabel, string Term);

    /// <summary>Una búsqueda para la extensión: qué escribir en Maps y cuántos negocios leer.</summary>
    public sealed record ExtensionTask(Guid TaskId, string ProductKey, string Query, string Term, string ZoneLabel,
        string? ArcaCode, string? Description, int Max);

    /// <summary>La extensión tiene este tiempo para devolver una búsqueda; después queda fallida y se puede repetir.</summary>
    public static readonly TimeSpan ExtensionTaskTimeout = TimeSpan.FromMinutes(30);

    public async Task TickAsync(CancellationToken ct)
    {
        var pilots = await _db.ProspectAutopilots.Where(p => p.Enabled).ToListAsync(ct);
        foreach (var pilot in pilots)
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                if (!LastRescore.TryGetValue(pilot.ProductKey, out var lastRescore) || lastRescore < now - RescoreEvery)
                {
                    var n = await _prospects.RescoreAllAsync(pilot.ProductKey, ct);
                    LastRescore[pilot.ProductKey] = now;
                    _log.LogInformation("Piloto {Product}: {N} leads recalculados con lo aprendido", pilot.ProductKey, n);
                }
                await ExpireStaleAsync(pilot.ProductKey, ct);
                // Con la extensión, busca ella cuando pide (NextExtensionTaskAsync); el servidor solo busca con Places.
                if (pilot.Source != ProspectSearch.SourcePlaces) continue;
                var note = await RunAsync(pilot, force: false, ct);
                if (note is not null) pilot.LastNote = note.Length <= 300 ? note : note[..300];
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogError(ex, "Piloto automático de {Product} falló", pilot.ProductKey);
                var msg = $"falló la búsqueda: {ex.Message}";
                pilot.LastNote = msg.Length <= 300 ? msg : msg[..300];
            }
            pilot.LastRunAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// Una pasada del piloto. Devuelve la nota de lo que hizo (null = nada que contar, ej. esperando el espaciado).
    /// <paramref name="force"/> ("buscar ahora" desde Leads → Buscar): busca aunque esté fuera de horario o la
    /// última búsqueda sea reciente; el tope de búsquedas del día se respeta igual.
    /// </summary>
    public async Task<string?> RunAsync(ProspectAutopilot pilot, bool force, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var hour = IgOutreachPlan.ArLocal(now).Hour;
        if (!force && (hour < pilot.FromHour || hour >= pilot.ToHour)) return $"fuera de horario (busca de {pilot.FromHour} a {pilot.ToHour} h)";

        var st = await StatusAsync(pilot, ct);
        if (st.SearchesToday >= pilot.DailySearches) return $"ya hizo las {pilot.DailySearches} búsquedas de hoy";

        if (!force)
        {
            var last = await _db.ProspectSearches.Where(s => s.ProductKey == pilot.ProductKey && s.Auto)
                .MaxAsync(s => (DateTimeOffset?)s.CreatedAt, ct);
            if (last > now - MinGap) return null;
        }

        var pick = await PickAsync(pilot, st.RequireWhatsapp, ct);
        if (pick is null) return "no quedan rubros × ciudades sin buscar con esta configuración (bajá el nivel mínimo o sumá ciudades)";

        var res = await _prospects.SearchAsync(pilot.ProductKey, null, pick.ZoneKey, pilot.PerQuery, pick.Code,
            new[] { pick.Term }, ct, auto: true);
        _log.LogInformation("Piloto {Product}: \"{Term}\" en {Zone} (ARCA {Code}) → {Created} nuevos de {Found}",
            pilot.ProductKey, pick.Term, pick.ZoneKey, pick.Code, res.Created, res.Found);
        return $"buscó \"{pick.Term}\" en {pick.ZoneLabel} (ARCA {pick.Code}): {res.Created} nuevos de {res.Found} " +
               $"({res.Duplicates} repetidos, {res.Discarded} descartados)";
    }

    /// <summary>Búsquedas que la extensión tomó y nunca devolvió: quedan fallidas (y se pueden repetir).</summary>
    private async Task ExpireStaleAsync(string productKey, CancellationToken ct)
    {
        var cut = DateTimeOffset.UtcNow - ExtensionTaskTimeout;
        await _db.ProspectSearches
            .Where(s => s.ProductKey == productKey && s.Status == ProspectSearch.StatusPending && s.CreatedAt < cut)
            .ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, ProspectSearch.StatusFailed)
                .SetProperty(s => s.Note, "la extensión no la devolvió a tiempo"), ct);
    }

    /// <summary>
    /// La próxima búsqueda para la extensión de Chrome (null = nada por ahora: fuera de horario, tope del día, o ya
    /// tiene una en curso). De a una por app: la deja pendiente hasta que vuelvan los resultados.
    /// </summary>
    public async Task<ExtensionTask?> NextExtensionTaskAsync(string? account, CancellationToken ct)
    {
        var pilots = await _db.ProspectAutopilots
            .Where(p => p.Enabled && p.Source == ProspectSearch.SourceExtension)
            .OrderBy(p => p.ProductKey)
            .ToListAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var hour = IgOutreachPlan.ArLocal(now).Hour;
        foreach (var pilot in pilots)
        {
            await ExpireStaleAsync(pilot.ProductKey, ct);
            if (hour < pilot.FromHour || hour >= pilot.ToHour) continue;
            if (await _db.ProspectSearches.AnyAsync(s => s.ProductKey == pilot.ProductKey && s.Status == ProspectSearch.StatusPending, ct))
                return null;

            var st = await StatusAsync(pilot, ct);
            if (st.SearchesToday >= pilot.DailySearches)
            {
                pilot.LastNote = $"ya hizo las {pilot.DailySearches} búsquedas de hoy";
                await _db.SaveChangesAsync(ct);
                continue;
            }
            var pick = await PickAsync(pilot, st.RequireWhatsapp, ct);
            if (pick is null)
            {
                pilot.LastNote = "no quedan rubros × ciudades sin buscar con esta configuración (bajá el nivel mínimo o sumá ciudades)";
                await _db.SaveChangesAsync(ct);
                continue;
            }
            var zone = ProspectScorer.ZoneByKey(pick.ZoneKey)!;
            var query = $"{pick.Term} en {zone.SearchCity}, {(zone.SearchProvince == "CABA" ? "Buenos Aires" : zone.SearchProvince)}, Argentina";
            var search = new ProspectSearch
            {
                ProductKey = pilot.ProductKey, ArcaCode = pick.Code, ZoneKey = pick.ZoneKey,
                Term = pick.Term.Length <= 120 ? pick.Term : pick.Term[..120], PerQuery = pilot.PerQuery, Auto = true,
                Source = ProspectSearch.SourceExtension, Status = ProspectSearch.StatusPending,
                Query = query.Length <= 240 ? query : query[..240],
                Note = account is null ? null : (account.Length <= 300 ? account : account[..300]),
            };
            _db.ProspectSearches.Add(search);
            pilot.LastNote = $"la extensión está buscando \"{pick.Term}\" en {pick.ZoneLabel} (ARCA {pick.Code})";
            pilot.LastRunAt = now;
            await _db.SaveChangesAsync(ct);
            return new ExtensionTask(search.Id, pilot.ProductKey, query, pick.Term, pick.ZoneLabel, pick.Code, pick.Description,
                Math.Clamp(pilot.PerQuery, 1, 60));
        }
        return null;
    }

    /// <summary>
    /// Lo que devolvió la extensión para una búsqueda: "ok" con los negocios leídos, o el motivo por el que no pudo
    /// (captcha, no cargó...), que la deja fallida para repetirla otro día. Null si la búsqueda no existe.
    /// </summary>
    public async Task<ProspectService.SearchResult?> CompleteExtensionTaskAsync(Guid taskId, string status, string? detail,
        IReadOnlyList<ProspectService.CapturedPlace> items, CancellationToken ct)
    {
        var search = await _db.ProspectSearches.FirstOrDefaultAsync(s => s.Id == taskId, ct);
        if (search is null) return null;
        if (search.Status == ProspectSearch.StatusDone)
            return new ProspectService.SearchResult(1, search.Found, search.Created, search.Duplicates, search.Discarded);
        var pilot = await _db.ProspectAutopilots.FirstOrDefaultAsync(p => p.ProductKey == search.ProductKey, ct);
        var zoneLabel = ProspectScorer.ZoneByKey(search.ZoneKey)?.Label ?? search.ZoneKey;
        string note;
        ProspectService.SearchResult res;
        if (!string.Equals(status, "ok", StringComparison.OrdinalIgnoreCase))
        {
            search.Status = ProspectSearch.StatusFailed;
            var why = string.IsNullOrWhiteSpace(detail) ? status : $"{status}: {detail}";
            search.Note = why.Length <= 300 ? why : why[..300];
            note = $"la extensión no pudo buscar \"{search.Term}\" en {zoneLabel}: {why}";
            res = new ProspectService.SearchResult(1, 0, 0, 0, 0);
        }
        else
        {
            res = await _prospects.IngestCapturedAsync(search, items, ct);
            note = $"la extensión buscó \"{search.Term}\" en {zoneLabel} (ARCA {search.ArcaCode}): {res.Created} nuevos de {res.Found} " +
                   $"({res.Duplicates} repetidos, {res.Discarded} descartados)";
        }
        if (pilot is not null)
        {
            pilot.LastNote = note.Length <= 300 ? note : note[..300];
            pilot.LastRunAt = DateTimeOffset.UtcNow;
        }
        await _db.SaveChangesAsync(ct);
        return res;
    }

    public async Task<Status> StatusAsync(ProspectAutopilot pilot, CancellationToken ct)
    {
        var p = pilot.ProductKey;
        var lines = await _db.EvolutionInstances.AsNoTracking()
            .Where(i => i.ProductKey == p && i.SellerId == null && i.OutboundCap > 0)
            .Select(i => new { i.OutboundCap, i.OutboundMinScore, i.OutboundRequireWhatsapp, i.OutboundPausedAt })
            .ToListAsync(ct);
        var cap = lines.Where(l => l.OutboundPausedAt == null).Sum(l => l.OutboundCap);
        if (cap <= 0) cap = DefaultDailyCap;
        var minScore = lines.Count > 0 ? lines.Min(l => l.OutboundMinScore) : 50;
        var requireWa = lines.Count == 0 || lines.Any(l => l.OutboundRequireWhatsapp);

        var dayStart = IgOutreachPlan.ArDayStart(DateTimeOffset.UtcNow);
        var today = await _db.ProspectSearches.AsNoTracking()
            .Where(s => s.ProductKey == p && s.Auto && s.CreatedAt >= dayStart && s.Status != ProspectSearch.StatusFailed)
            .GroupBy(_ => 1).Select(g => new { N = g.Count(), Found = g.Sum(s => s.Found) })
            .FirstOrDefaultAsync(ct);

        // Esperando: los que la línea podría contactar (o que todavía se están analizando) con puntaje suficiente.
        var waiting = await OutboundService.EligibleQuery(_db)
            .Where(l => l.ProductKey == p && l.Tags.Contains(OutboundService.ReservedTag) && l.ProspectScore >= minScore
                && (!requireWa || l.PhoneOrigin == "whatsapp-publicado" || l.PhoneOrigin == "whatsapp-instagram"
                    || l.ProspectEnrichedAt == null || l.InstagramCheckedAt == null))
            .CountAsync(ct);

        return new Status(today?.N ?? 0, today?.Found ?? 0, waiting, cap, minScore,
            requireWa, lines.Count);
    }

    /// <summary>Elige rubro × zona × término para la próxima búsqueda (null si no queda nada sin buscar).</summary>
    public async Task<Pick?> PickAsync(ProspectAutopilot pilot, bool requireWhatsapp, CancellationToken ct, Random? rng = null)
    {
        rng ??= Random.Shared;
        var p = pilot.ProductKey;
        var now = DateTimeOffset.UtcNow;

        var acts = await _db.ArcaActivities.AsNoTracking().Select(a => new { a.Code, a.Description }).ToListAsync(ct);
        var candidates = acts
            .Select(a => (a.Code, a.Description, Idea: ArcaEfcloudIdeas.For(a.Code), Terms: ArcaSearchTerms.For(a.Code, a.Description)))
            .Where(x => x.Idea.Fit >= pilot.MinFit && x.Terms.Count > 0
                && (!pilot.SkipOtherApps || ArcaSearchTerms.SuggestedProduct(x.Code) is null))
            .ToList();
        var zones = (pilot.Zones.Count > 0 ? pilot.Zones.Select(ProspectScorer.ZoneByKey).OfType<ProspectScorer.Zone>() : AllZones)
            .ToList();
        if (candidates.Count == 0 || zones.Count == 0) return null;

        var history = await _db.ProspectSearches.AsNoTracking()
            .Where(s => s.ProductKey == p && s.ArcaCode != null && s.Status != ProspectSearch.StatusFailed)
            .Select(s => new { Code = s.ArcaCode!, s.ZoneKey, s.Term, s.CreatedAt, s.Status })
            .ToListAsync(ct);
        var recent = history.Where(h => h.CreatedAt >= now - RepeatAfter)
            .Select(h => (h.Code, h.ZoneKey, h.Term.ToLowerInvariant())).ToHashSet();
        var settled = history.Where(h => h.CreatedAt < now - Settle && h.Status == ProspectSearch.StatusDone)
            .GroupBy(h => h.Code).ToDictionary(g => g.Key, g => g.Count());

        // Leads alcanzables que trajo cada rubro (los de búsquedas ya asentadas).
        var settledCut = now - Settle;
        var reachQuery = _db.Leads.AsNoTracking().Where(l => l.ProductKey == p && l.ArcaActivityCode != null
            && l.Tags.Contains(OutboundService.ReservedTag) && l.CreatedAt < settledCut);
        reachQuery = requireWhatsapp
            ? reachQuery.Where(l => l.PhoneOrigin == "whatsapp-publicado" || l.PhoneOrigin == "whatsapp-instagram")
            : reachQuery.Where(l => l.WhatsappPhone != null && l.WhatsappPhone != "" && l.Status != LeadStatus.NoWhatsApp);
        var reach = await reachQuery.GroupBy(l => l.ArcaActivityCode!)
            .Select(g => new { g.Key, N = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.N, ct);

        var learning = await ProspectLearning.LoadAsync(_db, p, ct);

        // ── Rubro: Thompson sobre (tasa de respuesta × rendimiento por búsqueda) ────────
        (string Code, string Description, int Fit, List<(ProspectScorer.Zone Zone, string Term)> Free)? best = null;
        var bestValue = double.MinValue;
        foreach (var c in candidates)
        {
            var free = zones.SelectMany(z => c.Terms.Select(t => (Zone: z, Term: t)))
                .Where(x => !recent.Contains((c.Code, x.Zone.Key, x.Term.ToLowerInvariant())))
                .ToList();
            if (free.Count == 0) continue;
            var (a, b) = learning.Posterior(c.Code, c.Idea.Fit);
            var rate = ProspectLearning.SampleBeta(a, b, rng);
            var priorYield = ArcaSearchTerms.IsCurated(c.Code) ? PriorYieldCurated : PriorYieldDerived;
            var yield = ProspectLearning.SampleGamma(reach.GetValueOrDefault(c.Code) + priorYield * PriorYieldWeight, rng)
                        / (settled.GetValueOrDefault(c.Code) + PriorYieldWeight);
            var value = rate * yield;
            if (value > bestValue) { bestValue = value; best = (c.Code, c.Description, c.Idea.Fit, free); }
        }
        if (best is null) return null;

        // ── Ciudad: la que mejor contesta (Thompson), entre las que faltan para ese rubro ─
        var labelToKey = AllZones.ToDictionary(z => z.Label, z => z.Key);
        var byCity = await _db.OutboundContacts.AsNoTracking()
            .Where(c => c.SentAt != null && c.Lead!.ProductKey == p && c.Lead.City != null)
            .GroupBy(c => c.Lead!.City!)
            .Select(g => new { City = g.Key, N = g.Count(), R = g.Count(c => c.RepliedAt != null) })
            .ToListAsync(ct);
        var zoneStats = byCity.Where(x => labelToKey.ContainsKey(x.City))
            .GroupBy(x => labelToKey[x.City])
            .ToDictionary(g => g.Key, g => (N: g.Sum(x => x.N), R: g.Sum(x => x.R)));
        var zone = best.Value.Free.Select(f => f.Zone).DistinctBy(z => z.Key)
            .MaxBy(z =>
            {
                var s = zoneStats.GetValueOrDefault(z.Key);
                return ProspectLearning.SampleBeta(1 + s.R, 9 + s.N - s.R, rng);
            })!;
        // Término: el primero de la lista que falta en esa zona (el principal antes que las variantes).
        var term = best.Value.Free.First(f => f.Zone.Key == zone.Key).Term;
        return new Pick(best.Value.Code, best.Value.Description, best.Value.Fit, zone.Key, zone.Label, term);
    }
}
