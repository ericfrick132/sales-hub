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
            .Where(s => s.ProductKey == p && s.Auto && s.CreatedAt >= dayStart)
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
            .Where(s => s.ProductKey == p && s.ArcaCode != null)
            .Select(s => new { Code = s.ArcaCode!, s.ZoneKey, s.Term, s.CreatedAt })
            .ToListAsync(ct);
        var recent = history.Where(h => h.CreatedAt >= now - RepeatAfter)
            .Select(h => (h.Code, h.ZoneKey, h.Term.ToLowerInvariant())).ToHashSet();
        var settled = history.Where(h => h.CreatedAt < now - Settle)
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
