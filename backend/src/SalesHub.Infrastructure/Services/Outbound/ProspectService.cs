using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SalesHub.Core.Abstractions;
using SalesHub.Core.Domain.Entities;
using SalesHub.Core.Domain.Enums;
using SalesHub.Infrastructure.Apify;
using SalesHub.Infrastructure.Arca;
using SalesHub.Infrastructure.Persistence;

namespace SalesHub.Infrastructure.Services.Outbound;

/// <summary>
/// Arma la lista para el outbound: busca negocios en Google Places por rubro × zona, los da de alta
/// reservados para el outbound (etiqueta <see cref="OutboundService.ReservedTag"/>: el reparto automático
/// no los toca y no les sale cadencia), y los va nutriendo y puntuando.
/// </summary>
public class ProspectService
{
    private readonly ApplicationDbContext _db;
    private readonly GooglePlacesSource _places;
    private readonly ProspectEnricher _enricher;
    private readonly IPhoneNormalizer _phone;
    private readonly ILogger<ProspectService> _log;

    public ProspectService(ApplicationDbContext db, GooglePlacesSource places, ProspectEnricher enricher,
        IPhoneNormalizer phone, ILogger<ProspectService> log)
    {
        _db = db; _places = places; _enricher = enricher; _phone = phone; _log = log;
    }

    public sealed record SearchResult(int Queries, int Found, int Created, int Duplicates, int Discarded);

    /// <summary>
    /// Una búsqueda de Places por cada término del rubro en la zona (máx <paramref name="perQuery"/>
    /// resultados cada una, cada resultado es una llamada de detalle). Los nuevos entran con puntaje
    /// provisorio; la web se lee después en el worker.
    /// El rubro es uno de los de la app (<see cref="ProspectScorer.Rubros"/>) o, con <paramref name="arcaCode"/>,
    /// una actividad del nomenclador de ARCA: se busca con <see cref="ArcaSearchTerms"/> y cada lead entra con
    /// ese código (regla "captura:", el clasificador automático no lo pisa). <paramref name="customTerms"/>
    /// reemplaza lo que se escribe en Maps para ese código (solo con <paramref name="arcaCode"/>).
    /// Cada término queda anotado en <see cref="ProspectSearch"/> (lo que aprende el piloto automático);
    /// <paramref name="auto"/> = la lanzó el piloto.
    /// </summary>
    public async Task<SearchResult> SearchAsync(string productKey, string? rubroKey, string zoneKey, int perQuery,
        string? arcaCode, IReadOnlyList<string>? customTerms, CancellationToken ct, bool auto = false)
    {
        var product = await _db.Products.FirstOrDefaultAsync(p => p.ProductKey == productKey, ct)
            ?? throw new ArgumentException("Esa app no existe.");
        IReadOnlyList<string> searchTerms;
        string rubroLog;
        ArcaActivity? arca = null;
        if (!string.IsNullOrWhiteSpace(arcaCode))
        {
            var code = arcaCode.Trim().PadLeft(6, '0');
            arca = await _db.ArcaActivities.AsNoTracking().FirstOrDefaultAsync(a => a.Code == code, ct)
                ?? throw new ArgumentException($"El rubro ARCA {code} no está en el nomenclador.");
            // Lo que se escribe en Maps: el que armamos del nomenclador, o el que reescribió Eric al buscar.
            var custom = (customTerms ?? Array.Empty<string>())
                .Select(t => t.Trim()).Where(t => t.Length is > 1 and <= 80)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToList();
            searchTerms = custom.Count > 0 ? custom : ArcaSearchTerms.For(arca.Code, arca.Description);
            if (searchTerms.Count == 0) throw new ArgumentException($"El rubro ARCA {code} no tiene qué buscar en Maps.");
            rubroLog = $"ARCA {arca.Code}";
        }
        else
        {
            var rubro = ProspectScorer.RubroByKey(rubroKey) ?? throw new ArgumentException("Rubro desconocido.");
            if (rubro.ProductKey != product.ProductKey) throw new ArgumentException($"El rubro {rubro.Label} no es de {product.DisplayName}.");
            searchTerms = rubro.SearchTerms;
            rubroLog = rubro.Key;
        }
        var zone = ProspectScorer.ZoneByKey(zoneKey) ?? throw new ArgumentException("Zona desconocida.");
        perQuery = Math.Clamp(perQuery, 1, 20);
        var batch = await _enricher.LoadBatchAsync(product.ProductKey, ct);
        int queries = 0, found = 0, created = 0, dup = 0, discarded = 0;
        var seen = new Seen();

        foreach (var term in searchTerms)
        {
            queries++;
            var log = new ProspectSearch
            {
                ProductKey = product.ProductKey, ArcaCode = arca?.Code, RubroKey = arca is null ? rubroKey : null,
                ZoneKey = zone.Key, Term = term.Length <= 120 ? term : term[..120], PerQuery = perQuery, Auto = auto,
                Source = ProspectSearch.SourcePlaces, Status = ProspectSearch.StatusDone,
            };
            _db.ProspectSearches.Add(log);
            var res = await _places.RunAsync(new SourceRunRequest(product, zone.SearchCity, zone.SearchProvince, term, perQuery), ct);
            foreach (var lead in res.Leads)
            {
                lead.Types = TypesFrom(lead.RawDataJson);
                lead.Source = LeadSource.GooglePlaces;
                await IngestAsync(lead, product, zone, arca, log, batch, seen, ct);
            }
            found += log.Found; created += log.Created; dup += log.Duplicates; discarded += log.Discarded;
        }
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Prospectos {Rubro} en {Zona}: {Found} encontrados, {Created} nuevos, {Dup} repetidos, {Disc} descartados",
            rubroLog, zone.Key, found, created, dup, discarded);
        return new SearchResult(queries, found, created, dup, discarded);
    }

    /// <summary>Lo ya visto en una tanda (para no cargar dos veces el mismo negocio que aparece en dos términos).</summary>
    private sealed class Seen
    {
        public HashSet<string> Phones { get; } = new();
        public HashSet<string> Places { get; } = new();
        public HashSet<string> Websites { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Un negocio encontrado (por Places o por la extensión en Maps) → lead reservado para el outbound, o descartado /
    /// repetido. Para EFCloud un negocio que ya está en cualquier app cuenta como repetido. Anota en <paramref name="log"/>.
    /// </summary>
    private async Task IngestAsync(Lead lead, Product product, ProspectScorer.Zone zone, ArcaActivity? arca,
        ProspectSearch log, ProspectEnricher.Batch batch, Seen seen, CancellationToken ct)
    {
        log.Found++;
        lead.WhatsappPhone = _phone.NormalizeBusiness(lead.RawPhone, product.PhonePrefix);
        if (!Usable(lead)) { log.Discarded++; return; }

        // EFCloud es la empresa de todas las apps: un negocio que ya está en otra app no recibe un segundo
        // mensaje en frío con otra propuesta.
        var anyApp = product.ProductKey == ProspectScorer.EfCloud;
        var phone = lead.WhatsappPhone;
        var placeId = lead.PlaceId;
        var site = string.IsNullOrWhiteSpace(phone) ? NormalizeSite(lead.Website) : null;
        var exists = (phone is not null && !seen.Phones.Add(phone))
                  || (placeId is not null && !seen.Places.Add(placeId))
                  || (site is not null && !seen.Websites.Add(site))
                  || (phone is not null && await _db.Leads.AnyAsync(l => (anyApp || l.ProductKey == product.ProductKey) && l.WhatsappPhone == phone, ct))
                  || (placeId is not null && await _db.Leads.AnyAsync(l => (anyApp || l.ProductKey == product.ProductKey) && l.PlaceId == placeId, ct))
                  || (site is not null && await _db.Leads.AnyAsync(l => (anyApp || l.ProductKey == product.ProductKey)
                        && l.Website != null && l.Website.ToLower().Contains(site), ct));
        if (exists) { log.Duplicates++; return; }

        lead.Id = Guid.NewGuid();
        lead.Product = product;
        lead.ProductKey = product.ProductKey;
        lead.Status = LeadStatus.New;
        lead.SellerId = null;
        lead.Country ??= product.Country;
        lead.City = ProspectScorer.ZoneFor(lead.Latitude, lead.Longitude)?.Label ?? zone.Label;
        lead.Province = zone.SearchProvince;
        lead.Tags = new List<string> { OutboundService.ReservedTag };
        if (arca is not null)
        {
            lead.ArcaActivityCode = arca.Code;
            lead.ArcaActivityRule = $"{ArcaLeadClassifier.CaptureRulePrefix}{arca.Code}";
            lead.ArcaRulesVersion = ArcaLeadClassifier.RulesVersion;
        }
        lead.CreatedAt = DateTimeOffset.UtcNow;
        lead.UpdatedAt = lead.CreatedAt;
        ProspectEnricher.Rescore(lead, batch);
        _db.Leads.Add(lead);
        log.Created++;
    }

    /// <summary>"https://www.Taller.com.ar/inicio" → "taller.com.ar" (para no cargar dos veces la misma web sin teléfono).</summary>
    private static string? NormalizeSite(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!Uri.TryCreate(url.Contains("://") ? url : $"https://{url}", UriKind.Absolute, out var u)) return null;
        var host = u.Host.ToLowerInvariant();
        if (host.StartsWith("www.")) host = host[4..];
        // Redes y links genéricos no identifican al negocio.
        return host is "instagram.com" or "facebook.com" or "wa.me" or "linktr.ee" or "google.com" ? null : host;
    }

    /// <summary>Un negocio leído de Google Maps por la extensión de Chrome.</summary>
    public sealed record CapturedPlace(string Name, string? Phone, string? Website, string? Address, string? Category,
        double? Rating, int? Reviews, double? Latitude, double? Longitude, bool Closed, string? MapsUrl, string? InstagramHandle);

    /// <summary>
    /// Lo que la extensión leyó en Google Maps para una búsqueda del piloto (<paramref name="search"/>, pendiente):
    /// carga los negocios como si vinieran de Places, completa los números de la búsqueda y la cierra.
    /// </summary>
    public async Task<SearchResult> IngestCapturedAsync(ProspectSearch search, IReadOnlyList<CapturedPlace> items, CancellationToken ct)
    {
        var product = await _db.Products.FirstOrDefaultAsync(p => p.ProductKey == search.ProductKey, ct)
            ?? throw new ArgumentException("Esa app no existe.");
        var zone = ProspectScorer.ZoneByKey(search.ZoneKey) ?? throw new ArgumentException("Zona desconocida.");
        ArcaActivity? arca = search.ArcaCode is null ? null
            : await _db.ArcaActivities.AsNoTracking().FirstOrDefaultAsync(a => a.Code == search.ArcaCode, ct);
        var batch = await _enricher.LoadBatchAsync(product.ProductKey, ct);
        var seen = new Seen();
        search.Found = search.Created = search.Duplicates = search.Discarded = 0;
        foreach (var it in items.Where(i => !string.IsNullOrWhiteSpace(i.Name)).Take(60))
        {
            var lead = new Lead
            {
                Name = Clip(it.Name.Trim(), 250)!,
                RawPhone = Clip(it.Phone, 64),
                Website = Clip(it.Website, 500),
                Address = Clip(it.Address, 500),
                Rating = it.Rating,
                TotalReviews = it.Reviews,
                Latitude = it.Latitude,
                Longitude = it.Longitude,
                BusinessStatus = it.Closed ? "CLOSED_PERMANENTLY" : "OPERATIONAL",
                InstagramHandle = Clip(it.InstagramHandle?.Trim().TrimStart('@'), 100),
                Types = string.IsNullOrWhiteSpace(it.Category) ? new List<string>() : new List<string> { it.Category.Trim() },
                Source = LeadSource.BrowserCapture,
                SearchQuery = Clip(search.Query, 500),
                SearchCategory = search.Term,
                RawDataJson = JsonSerializer.Serialize(new { source = "maps-extension", mapsUrl = it.MapsUrl, category = it.Category }),
            };
            await IngestAsync(lead, product, zone, arca, search, batch, seen, ct);
        }
        search.Status = ProspectSearch.StatusDone;
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Maps (extensión) \"{Term}\" en {Zona}: {Found} leídos, {Created} nuevos, {Dup} repetidos, {Disc} descartados",
            search.Term, zone.Key, search.Found, search.Created, search.Duplicates, search.Discarded);
        return new SearchResult(1, search.Found, search.Created, search.Duplicates, search.Discarded);
    }

    private static string? Clip(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];

    /// <summary>Sin WhatsApp posible (ni teléfono ni web donde buscarlo), cerrado o mal puntuado no sirve.</summary>
    private static bool Usable(Lead lead)
    {
        if (string.IsNullOrWhiteSpace(lead.WhatsappPhone) && string.IsNullOrWhiteSpace(lead.Website)) return false;
        if (lead.BusinessStatus is "CLOSED_PERMANENTLY" or "CLOSED_TEMPORARILY") return false;
        if (lead.Rating is < 2.5 && lead.TotalReviews is >= 10) return false;
        return true;
    }

    private static List<string> TypesFrom(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new();
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.TryGetProperty("types", out var t) && t.ValueKind == JsonValueKind.Array
                ? t.EnumerateArray().Select(x => x.GetString()).Where(x => x is not null).Select(x => x!).ToList()
                : new();
        }
        catch (JsonException) { return new(); }
    }

    /// <summary>
    /// Productos cuyos leads se nutren: los de las líneas outbound, más los que tienen leads traídos para el
    /// outbound aunque la línea todavía no exista (así el ranking está listo antes de escanear).
    /// </summary>
    public async Task<List<string>> ProductsToScoreAsync(CancellationToken ct)
    {
        var fromLines = await _db.EvolutionInstances.AsNoTracking()
            .Where(i => i.OutboundCap > 0 && i.ProductKey != null)
            .Select(i => i.ProductKey!)
            .ToListAsync(ct);
        var fromTags = await _db.Leads.AsNoTracking()
            .Where(l => l.Tags.Contains(OutboundService.ReservedTag))
            .Select(l => l.ProductKey)
            .Distinct()
            .ToListAsync(ct);
        return fromLines.Concat(fromTags).Distinct().ToList();
    }

    /// <summary>
    /// Una tanda de enriquecimiento: los leads fríos sin contactar que todavía no se nutrieron (la web se
    /// lee una sola vez). Devuelve cuántos procesó.
    /// </summary>
    public async Task<int> EnrichPendingAsync(string productKey, int take, CancellationToken ct)
    {
        var leads = await _db.Leads
            .Where(l => l.ProductKey == productKey && (int)l.Source < 400
                     && l.ProspectEnrichedAt == null
                     && (l.Status == LeadStatus.New || l.Status == LeadStatus.Assigned)
                     && l.SentAt == null)
            .OrderByDescending(l => l.Tags.Contains(OutboundService.ReservedTag))
            .ThenByDescending(l => l.CreatedAt)
            .Take(take)
            .ToListAsync(ct);
        if (leads.Count == 0) return 0;

        var batch = await _enricher.LoadBatchAsync(productKey, ct);
        foreach (var lead in leads)
        {
            ct.ThrowIfCancellationRequested();
            await _enricher.EnrichAsync(lead, batch, ct);
            lead.UpdatedAt = DateTimeOffset.UtcNow;
        }
        await _db.SaveChangesAsync(ct);
        return leads.Count;
    }

    /// <summary>Recalcula el puntaje de todos los fríos sin contactar del producto (sin leer las webs de nuevo).</summary>
    public async Task<int> RescoreAllAsync(string productKey, CancellationToken ct)
    {
        var batch = await _enricher.LoadBatchAsync(productKey, ct);
        var leads = await _db.Leads
            .Where(l => l.ProductKey == productKey && (int)l.Source < 400
                     && (l.Status == LeadStatus.New || l.Status == LeadStatus.Assigned)
                     && l.SentAt == null)
            .ToListAsync(ct);
        foreach (var lead in leads)
        {
            if (lead.Types is not { Count: > 0 }) lead.Types = TypesFrom(lead.RawDataJson);
            ProspectEnricher.Rescore(lead, batch);
        }
        await _db.SaveChangesAsync(ct);
        return leads.Count;
    }
}
