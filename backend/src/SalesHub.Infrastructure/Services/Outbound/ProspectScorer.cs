using System.Globalization;
using System.Text;
using System.Text.Json;
using SalesHub.Core.Domain.Entities;
using SalesHub.Core.Domain.Enums;
using SalesHub.Infrastructure.Arca;

namespace SalesHub.Infrastructure.Services.Outbound;

/// <summary>
/// Puntaje de PROSPECTO (0-100): qué tan buen cliente de la app es o puede llegar a ser un negocio,
/// ANTES de hablarle. Nació para TurnosPro; desde el 24/11/2026 califica igual a GymHero (mismos criterios y
/// pesos, pedido de Eric: "calificarlos como hacemos con turnos-pro"): lo que cambia por app son los rubros
/// (<see cref="Rubros"/>), los sistemas de la competencia (<see cref="PlatformsFor"/>) y el texto del mensaje. Existe para la línea outbound, que tiene pocos envíos por día (10): hay que
/// gastarlos en los mejores. Es una función pura sobre los datos del lead (lo que trae Google Maps + lo que
/// se le sacó de la web); el enriquecimiento lo hace <see cref="ProspectEnricher"/>.
///
/// Criterios (decididos con Eric el 19/11/2026):
///   Ubicación 25       zonas de plata de AMBA (CABA norte + zona norte) arriba de todo.
///   Reseñas Maps 25     un negocio activo con clientela (20-150 reseñas) y buena nota. Desde 150 baja: son los que
///                       ya tienen sistema (outbound GymHero 02-11/12/2026: lo dijeron 2 de 18 con menos de 50
///                       reseñas, 4 de 20 con 50-149 y 7 de 15 con 150 o más).
///   WhatsApp 20         el número lo publica como WhatsApp (wa.me en su web o su Instagram).
///   Presencia web 15    web propia, Instagram, Facebook.
///   Rubro 15            uno de los rubros que buscamos, confirmado por el nombre.
///   Competencia −20     ya usa otro sistema (AgendaPro/Fresha/Booksy; en gimnasios Crossfy/AccesoGym/Mindbody): resta y
///                       además el outbound no le escribe (OutboundService.EligibleQuery).
///   Cadena −10          el mismo nombre o la misma cuenta de Instagram en 3+ leads. Marca conocida
///                       (<see cref="KnownChains"/>) o la misma cuenta de Instagram en 5+: puntaje 0, la sucursal no
///                       decide el sistema ("sport club tiene su propio sistema"). El nombre parecido solo resta: no
///                       alcanza para descartar ("Club Tenis San Miguel" y "Club Tenis Quilmes" no son una cadena).
///   Comercio            una tienda deportiva no es un gimnasio ni un club: puntaje 0.
/// Los negocios de un listado de la competencia (<see cref="LeadSource.Listado"/>, 01/12/2026) no tienen
/// reseñas de Maps: en su lugar suman 25 por venir del listado (el teléfono lo publicó el negocio en su ficha).
/// </summary>
public static class ProspectScorer
{
    public const string TurnosPro = "turnospro";
    public const string GymHero = "gymhero";
    /// <summary>PlayCrew (clubes de pádel y tenis): outbound desde el 01/12/2026 con los clubes de ATC.</summary>
    public const string PlayCrew = "playcrew";
    /// <summary>
    /// EFCloud (sistemas a medida) no tiene rubros propios: le sirve cualquier negocio que se maneje con Excel.
    /// Se busca por rubro del nomenclador de ARCA (Eric 30/11/2026) y el rubro del puntaje es ese código.
    /// </summary>
    public const string EfCloud = "efcloud";

    public sealed record Rubro(string ProductKey, string Key, string Label, string[] SearchTerms, string[] Keywords,
        string Plural, string Clientes, string Cobro, string Toman);

    /// <summary>
    /// Los rubros de cada app. Keywords van sin tildes y con ñ→n (se compara normalizado). Plural/Clientes/Cobro/
    /// Toman completan el mensaje de apertura según el rubro. Las claves no se repiten entre apps (se guardan en
    /// Lead.ProspectRubro). El orden importa: gana el primero que coincide, así que lo específico va antes que lo
    /// general ("crossfit" antes que "gimnasio").
    /// </summary>
    public static readonly IReadOnlyList<Rubro> Rubros = new[]
    {
        // TurnosPro (lista de Eric 19/11/2026).
        new Rubro(TurnosPro, "estetica", "Centro de estética", new[] { "centro de estética" },
            new[] { "estetic", "cosmetolog", "spa facial", "medicina estetica", "beauty", "skin" },
            "centros de estetica", "tus clientas", "cobras la seña si queres", "toman"),
        new Rubro(TurnosPro, "unas", "Uñas", new[] { "salón de uñas", "manicuría" },
            new[] { "unas", "manicur", "nail", "kapping", "esmaltado", "semipermanente", "pedicur" },
            "salones de uñas", "tus clientas", "cobras la seña si queres", "toman"),
        new Rubro(TurnosPro, "pestanas", "Pestañas", new[] { "extensiones de pestañas" },
            new[] { "pestan", "lash", "cejas", "brow", "lifting" },
            "estudios de pestañas", "tus clientas", "cobras la seña si queres", "toman"),
        new Rubro(TurnosPro, "depilacion", "Depilación", new[] { "depilación definitiva", "depilación" },
            new[] { "depila", "laser", "descartable", "wax" },
            "centros de depilacion", "tus clientas", "cobras la seña si queres", "toman"),
        new Rubro(TurnosPro, "psicologia", "Psicólogos", new[] { "psicólogo" },
            new[] { "psicolog", "psicoterap", "psicoanal", "terapia", "terapeuta" },
            "psicologos", "tus pacientes", "cobras la sesion por adelantado si queres", "das"),
        new Rubro(TurnosPro, "peluqueria", "Peluquería", new[] { "peluquería" },
            new[] { "peluquer", "hair", "estilista", "colorista", "salon de belleza", "peinado" },
            "peluquerias", "tus clientes", "cobras la seña si queres", "toman"),

        // GymHero (24/11/2026): las categorías del producto. El mensaje no usa Cobro ni Toman.
        new Rubro(GymHero, "crossfit", "CrossFit", new[] { "crossfit" },
            new[] { "crossfit", "cross fit", "cross training" },
            "boxes de crossfit", "tus alumnos", "", ""),
        new Rubro(GymHero, "funcional", "Funcional", new[] { "entrenamiento funcional" },
            new[] { "funcional", "functional", "hiit" },
            "centros de entrenamiento funcional", "tus alumnos", "", ""),
        new Rubro(GymHero, "pilates", "Pilates", new[] { "pilates" },
            new[] { "pilates", "reformer" },
            "estudios de pilates", "tus alumnos", "", ""),
        new Rubro(GymHero, "yoga", "Yoga", new[] { "yoga" },
            new[] { "yoga" },
            "estudios de yoga", "tus alumnos", "", ""),
        new Rubro(GymHero, "artes-marciales", "Artes marciales", new[] { "artes marciales", "taekwondo" },
            new[] { "taekwondo", "karate", "jiu jitsu", "jiujitsu", "judo", "boxeo", "kickbox", "muay thai", "artes marciales", "dojo" },
            "academias de artes marciales", "tus alumnos", "", ""),
        new Rubro(GymHero, "danza", "Danza", new[] { "escuela de danza" },
            new[] { "danza", "dance", "baile", "ballet" },
            "escuelas de danza", "tus alumnos", "", ""),
        new Rubro(GymHero, "natacion", "Natación", new[] { "natatorio" },
            new[] { "natacion", "natatorio", "pileta", "swim" },
            "natatorios", "tus alumnos", "", ""),
        new Rubro(GymHero, "running", "Running", new[] { "running team" },
            new[] { "running", "runners", "run team" },
            "grupos de running", "tus alumnos", "", ""),
        new Rubro(GymHero, "gimnasio", "Gimnasio", new[] { "gimnasio" },
            new[] { "gimnasio", "gym", "fitness", "musculacion", "entrenamiento" },
            "gimnasios", "tus socios", "", ""),

        // PlayCrew (01/12/2026): solo pádel y tenis. Los dos dicen "clubes de padel y tenis" en el mensaje.
        new Rubro(PlayCrew, "padel", "Pádel", new[] { "pádel" },
            new[] { "padel", "paddle" },
            "clubes de padel y tenis", "los jugadores", "pagan la seña por mercado pago", "reservan"),
        new Rubro(PlayCrew, "tenis", "Tenis", new[] { "tenis" },
            new[] { "tenis", "tennis" },
            "clubes de padel y tenis", "los jugadores", "pagan la seña por mercado pago", "reservan"),
    };

    public static Rubro? RubroByKey(string? key) => Rubros.FirstOrDefault(r => r.Key == key);

    /// <summary>Los rubros con los que se califica a los leads de esa app (vacío = la app no tiene outbound armado).</summary>
    public static IEnumerable<Rubro> RubrosFor(string? productKey) => Rubros.Where(r => r.ProductKey == productKey);

    /// <summary>Lo que dice el mensaje cuando el lead no tiene rubro detectado.</summary>
    public sealed record Copy(string Rubros, string Clientes, string Cobro, string Toman);

    public static Copy CopyFor(string? productKey) => productKey switch
    {
        GymHero => new Copy("gimnasios", "tus socios", "", ""),
        PlayCrew => new Copy("clubes de padel y tenis", "los jugadores", "pagan la seña por mercado pago", "reservan"),
        EfCloud => new Copy("negocios como el tuyo", "tus clientes", "", ""),
        _ => new Copy("negocios como el tuyo", "tus clientes", "cobras la seña si queres", "toman"),
    };

    public sealed record Zone(string Key, string Label, string SearchCity, string SearchProvince,
        double Lat, double Lng, double RadiusKm);

    /// <summary>
    /// Zonas de plata de AMBA (Eric 19/11/2026: CABA norte + zona norte). Son las que se buscan en Places
    /// y las que dan el máximo de ubicación. Centro + radio aproximado de cada barrio/partido.
    /// </summary>
    public static readonly IReadOnlyList<Zone> Zones = new[]
    {
        new Zone("palermo", "Palermo", "Palermo", "CABA", -34.5820, -58.4250, 2.4),
        new Zone("belgrano", "Belgrano", "Belgrano", "CABA", -34.5620, -58.4570, 1.9),
        new Zone("recoleta", "Recoleta", "Recoleta", "CABA", -34.5880, -58.3970, 1.4),
        new Zone("nunez", "Núñez", "Núñez", "CABA", -34.5450, -58.4610, 1.4),
        new Zone("caballito", "Caballito", "Caballito", "CABA", -34.6190, -58.4410, 1.8),
        new Zone("villa-urquiza", "Villa Urquiza", "Villa Urquiza", "CABA", -34.5730, -58.4870, 1.6),
        new Zone("vicente-lopez", "Vicente López", "Vicente López", "Buenos Aires", -34.5270, -58.4900, 3.2),
        new Zone("san-isidro", "San Isidro", "San Isidro", "Buenos Aires", -34.4790, -58.5230, 4.0),
        new Zone("nordelta", "Nordelta / Tigre", "Nordelta, Tigre", "Buenos Aires", -34.4100, -58.6300, 4.5),
        new Zone("pilar", "Pilar", "Pilar", "Buenos Aires", -34.4500, -58.9000, 7.0),
    };

    /// <summary>
    /// Otras ciudades donde se puede buscar (Eric 30/11/2026, para EFCloud: le sirven pymes de todo el país, no
    /// solo las zonas de plata). Solo sirven para buscar: no suman ubicación en el puntaje de TurnosPro/GymHero.
    /// </summary>
    public static readonly IReadOnlyList<Zone> Cities = new[]
    {
        new Zone("caba", "CABA (toda)", "Ciudad Autónoma de Buenos Aires", "CABA", -34.6037, -58.3816, 10),
        new Zone("avellaneda", "Avellaneda", "Avellaneda", "Buenos Aires", -34.6625, -58.3653, 5),
        new Zone("lanus", "Lanús", "Lanús", "Buenos Aires", -34.7006, -58.3936, 5),
        new Zone("quilmes", "Quilmes", "Quilmes", "Buenos Aires", -34.7206, -58.2546, 6),
        new Zone("la-matanza", "La Matanza", "San Justo, La Matanza", "Buenos Aires", -34.6833, -58.5600, 10),
        new Zone("moron", "Morón", "Morón", "Buenos Aires", -34.6534, -58.6198, 5),
        new Zone("san-martin", "San Martín", "San Martín", "Buenos Aires", -34.5750, -58.5370, 5),
        new Zone("la-plata", "La Plata", "La Plata", "Buenos Aires", -34.9214, -57.9545, 10),
        new Zone("mar-del-plata", "Mar del Plata", "Mar del Plata", "Buenos Aires", -38.0055, -57.5426, 10),
        new Zone("bahia-blanca", "Bahía Blanca", "Bahía Blanca", "Buenos Aires", -38.7183, -62.2663, 8),
        new Zone("rosario", "Rosario", "Rosario", "Santa Fe", -32.9442, -60.6505, 10),
        new Zone("santa-fe", "Santa Fe", "Santa Fe", "Santa Fe", -31.6107, -60.6973, 8),
        new Zone("cordoba", "Córdoba", "Córdoba", "Córdoba", -31.4201, -64.1888, 12),
        new Zone("mendoza", "Mendoza", "Mendoza", "Mendoza", -32.8895, -68.8458, 10),
        new Zone("tucuman", "Tucumán", "San Miguel de Tucumán", "Tucumán", -26.8083, -65.2176, 8),
        new Zone("salta", "Salta", "Salta", "Salta", -24.7821, -65.4232, 8),
        new Zone("neuquen", "Neuquén", "Neuquén", "Neuquén", -38.9516, -68.0591, 8),
    };

    public static Zone? ZoneByKey(string? key) => Zones.FirstOrDefault(z => z.Key == key) ?? Cities.FirstOrDefault(z => z.Key == key);

    private const double ObeliscoLat = -34.6037, ObeliscoLng = -58.3816;

    public sealed record Part(string Key, string Label, int Points, int Max, string Why);

    public sealed record Result(int Score, string? RubroKey, string? ZoneLabel, IReadOnlyList<Part> Parts);

    /// <summary>
    /// Lo que el puntaje necesita saber del resto de la base (no sale del lead solo). <paramref name="Learned"/>:
    /// cómo vienen contestando los rubros a la línea outbound (solo EFCloud). <paramref name="SameInstagramCount"/>:
    /// cuántos leads de la app tienen la misma cuenta de Instagram (sucursales de verdad).
    /// </summary>
    public sealed record Context(int SameNameCount, ProspectLearning? Learned = null, int SameInstagramCount = 0);

    public static Result Score(Lead lead, Context ctx)
    {
        if (lead.ProductKey == EfCloud) return ScoreEfcloud(lead, ctx);
        var parts = new List<Part>();

        // ── Ubicación (25) ─────────────────────────────────────────────────────────────
        var zone = ZoneFor(lead.Latitude, lead.Longitude) ?? ZoneByText(lead);
        if (zone is not null)
            parts.Add(new Part("ubicacion", "Ubicación", 25, 25, zone.Label));
        else if (IsCaba(lead))
            parts.Add(new Part("ubicacion", "Ubicación", 12, 25, "CABA (fuera de las zonas de plata)"));
        else if (lead.Latitude is { } la && lead.Longitude is { } lo && DistanceKm(la, lo, ObeliscoLat, ObeliscoLng) <= 45)
            parts.Add(new Part("ubicacion", "Ubicación", 5, 25, "AMBA"));
        else
            parts.Add(new Part("ubicacion", "Ubicación", 0, 25, string.IsNullOrWhiteSpace(lead.City) ? "sin ubicación" : lead.City!));

        // ── Reseñas de Google Maps (18 cantidad + 7 nota) ───────────────────────────────
        // Un negocio de un listado de la competencia no tiene ficha de Maps: suma por venir del listado.
        if (lead.Source == LeadSource.Listado && lead.TotalReviews is null)
            parts.Add(new Part("listado", "Listado de la competencia", 25, 25, string.IsNullOrWhiteSpace(lead.BookingPlatform)
                ? "dejó de usar el sistema de la competencia (el teléfono lo publicó en su ficha)"
                : "está en el listado de la competencia (el teléfono lo publicó en su ficha)"));
        else
            parts.Add(ReviewsPart(lead));

        parts.Add(WhatsappPart(lead));
        parts.Add(DigitalPart(lead));

        // ── Rubro (15) ─────────────────────────────────────────────────────────────────
        var (rubro, rubroPts, rubroWhy) = DetectRubro(lead);
        parts.Add(new Part("rubro", "Rubro", rubroPts, 15, rubroWhy));

        // ── Restas ─────────────────────────────────────────────────────────────────────
        if (!string.IsNullOrWhiteSpace(lead.BookingPlatform))
            parts.Add(new Part("competencia", "Usa otro sistema", -20, 0, $"ya usa {lead.BookingPlatform}"));
        if (KnownChainIn(lead.Name, lead.ProductKey) is { } brand)
            parts.Add(new Part("cadena", "Cadena", -100, 0, $"es de la cadena {brand}: el sistema no lo decide la sucursal"));
        else if (ctx.SameInstagramCount >= ChainExcludeCount)
            parts.Add(new Part("cadena", "Cadena", -100, 0, $"misma cuenta de Instagram en {ctx.SameInstagramCount} leads: el sistema no lo decide la sucursal"));
        else if (ctx.SameNameCount >= 3)
            parts.Add(new Part("cadena", "Cadena", -10, 0, $"misma marca o cuenta de Instagram en {ctx.SameNameCount} leads"));
        if (IsShop(lead.Name, lead.ProductKey))
            parts.Add(new Part("comercio", "Comercio", -100, 0, "es una tienda, no un cliente de la app"));

        var score = Math.Clamp(parts.Sum(p => p.Points), 0, 100);
        return new Result(score, rubro?.Key, zone?.Label, parts);
    }

    private static Part ReviewsPart(Lead lead)
    {
        var n = lead.TotalReviews ?? 0;
        var (revPts, revWhy) = n switch
        {
            0 => (0, "sin reseñas"),
            < 5 => (3, $"{n} reseñas (muy nuevo o chico)"),
            < 20 => (12, $"{n} reseñas"),
            < 150 => (18, $"{n} reseñas (activo, con clientela)"),
            < 300 => (10, $"{n} reseñas (grande: suele tener sistema)"),
            < 800 => (4, $"{n} reseñas (muy grande: suele tener sistema)"),
            _ => (0, $"{n} reseñas (cadena o muy grande)"),
        };
        var r = lead.Rating;
        var ratePts = r switch { >= 4.7 => 7, >= 4.4 => 5, >= 4.0 => 2, _ => 0 };
        var rateWhy = r is null ? "sin nota" : $"nota {r.Value.ToString("0.0", CultureInfo.InvariantCulture)}";
        return new Part("resenas", "Reseñas Maps", revPts + ratePts, 25, $"{revWhy}, {rateWhy}");
    }

    // ── WhatsApp / de dónde salió el número (20) ───────────────────────────────────────
    private static Part WhatsappPart(Lead lead)
    {
        var (waPts, waWhy) = lead.PhoneOrigin switch
        {
            _ when string.IsNullOrWhiteSpace(lead.WhatsappPhone) => (0, "sin teléfono"),
            "whatsapp-publicado" => (20, "lo publica como WhatsApp en su web (wa.me)"),
            "whatsapp-instagram" => (20, "publica su WhatsApp en su Instagram"),
            "maps-celular" => (14, "celular de Google Maps"),
            "instagram" => (12, "número del Instagram"),
            "web" => (8, "número de su web"),
            "maps-fijo" => (4, "fijo de Google Maps"),
            "listado" => (14, "celular que publicó en su ficha de la competencia"),
            _ => (6, "número sin origen claro"),
        };
        if (lead.WhatsappValidated && waPts < 12) { waPts = 12; waWhy += " (verificado en WhatsApp)"; }
        return new Part("whatsapp", "WhatsApp", waPts, 20, waWhy);
    }

    // ── Presencia digital (15) ─────────────────────────────────────────────────────────
    private static Part DigitalPart(Lead lead)
    {
        var kind = WebsiteKind(lead.Website, lead.ProductKey);
        var digital = 0;
        var why = new List<string>();
        if (kind == "propia") { digital += 7; why.Add("web propia"); }
        else if (kind == "link-en-bio") { digital += 3; why.Add("link en bio"); }
        if (!string.IsNullOrWhiteSpace(lead.InstagramHandle) || kind == "instagram")
        {
            digital += 5;
            var f = lead.InstagramFollowers;
            if (f is >= 1000) { digital += 3; why.Add($"Instagram ({Followers(f.Value)} seguidores)"); }
            else why.Add(f is null ? "Instagram" : $"Instagram ({f} seguidores)");
        }
        if (!string.IsNullOrWhiteSpace(lead.FacebookUrl) || kind == "facebook") { digital += 3; why.Add("Facebook"); }
        digital = Math.Min(15, digital);
        return new Part("digital", "Presencia web", digital, 15, why.Count == 0 ? "nada" : string.Join(", ", why));
    }

    /// <summary>
    /// Puntaje de EFCloud (sistemas a medida, 30/11/2026: "calificarlos por muchos criterios" y que se auto-mejore).
    ///   Rubro 15            qué tan buena idea es el rubro ARCA (ArcaEfcloudIdeas) y si el nombre lo confirma.
    ///   Cómo responde 20    lo aprendido: cuántos del rubro (y de su grupo) le contestaron a la línea outbound,
    ///                       contra lo esperado para su nivel. Sin envíos todavía = 10 (neutral).
    ///   Tamaño 20           reseñas de Maps: una pyme activa (50-300) es el cliente; cadenas enormes no.
    ///   Nota 10             nota de Maps.
    ///   WhatsApp 20         el número es WhatsApp publicado.
    ///   Presencia web 15    web propia, Instagram, Facebook.
    ///   Ya usa sistema −15  su web muestra un sistema de gestión (Tango, Odoo, Contabilium...).
    ///   Cadena −10          el mismo nombre en 3+ leads.
    /// La zona no suma: se vende por llamada y la ciudad la elige el piloto al buscar.
    /// Rubro con nivel menor a <see cref="EfcloudMinFitToWrite"/> = puntaje 0, sin importar lo demás: el outbound
    /// (WhatsApp y DMs) nunca le escribe (Eric 02/12/2026: "hay rubros de mierda que no necesitan aplicaciones").
    /// </summary>
    private static Result ScoreEfcloud(Lead lead, Context ctx)
    {
        var parts = new List<Part>();
        var code = lead.ArcaActivityCode;
        var fit = code is null ? 1 : ArcaEfcloudIdeas.For(code).Fit;

        // ── Rubro (15) ─────────────────────────────────────────────────────────────────
        if (code is null)
            parts.Add(new Part("rubro", "Rubro", 0, 15, "sin rubro ARCA"));
        else
        {
            var (_, confirmPts, confirmWhy) = DetectArcaRubro(lead);
            var basePts = fit switch { >= 3 => 15, 2 => 10, 1 => 5, 0 => 2, _ => 0 };
            // 15 = el nombre lo confirma, 12 = mismo grupo, 10 = solo buscado así.
            var pts = Math.Max(0, basePts - (confirmPts == 15 ? 0 : confirmPts == 12 ? 1 : 2));
            parts.Add(new Part("rubro", "Rubro", pts, 15, $"{confirmWhy} · {FitLabel(fit)}"));
        }

        // ── Cómo responde el rubro (20), aprendido de los envíos ───────────────────────
        var learned = ctx.Learned ?? ProspectLearning.Empty;
        if (code is null)
            parts.Add(new Part("aprendido", "Cómo responde el rubro", 10, 20, "sin rubro (neutral)"));
        else
        {
            var own = learned.ByCode.GetValueOrDefault(code);
            var group = code.Length >= 3 ? learned.ByGroup.GetValueOrDefault(code[..3]) : null;
            if ((own?.Contacted ?? 0) == 0 && (group?.Contacted ?? 0) == 0)
                parts.Add(new Part("aprendido", "Cómo responde el rubro", 10, 20, "todavía no se le escribió a nadie del rubro (neutral)"));
            else
            {
                var rate = learned.ReplyRate(code, fit);
                var pts = (int)Math.Clamp(Math.Round(10 * rate / ProspectLearning.PriorMean(fit)), 0, 20);
                var seen = own is { Contacted: > 0 }
                    ? $"contestaron {own.Replied} de {own.Contacted} del rubro"
                    : $"en el grupo contestaron {group!.Replied} de {group.Contacted}";
                parts.Add(new Part("aprendido", "Cómo responde el rubro", pts, 20,
                    $"{seen} (estimado {Math.Round(rate * 100)}%, esperado {Math.Round(ProspectLearning.PriorMean(fit) * 100)}%)"));
            }
        }

        // ── Tamaño por reseñas (20) y nota (10) ────────────────────────────────────────
        var n = lead.TotalReviews ?? 0;
        var (sizePts, sizeWhy) = n switch
        {
            0 => (0, "sin reseñas"),
            < 5 => (4, $"{n} reseñas (muy nuevo o chico)"),
            < 20 => (10, $"{n} reseñas"),
            < 50 => (15, $"{n} reseñas"),
            < 300 => (20, $"{n} reseñas (pyme activa)"),
            < 800 => (14, $"{n} reseñas (grande)"),
            _ => (6, $"{n} reseñas (cadena o muy grande)"),
        };
        parts.Add(new Part("tamano", "Tamaño (reseñas)", sizePts, 20, sizeWhy));
        var r = lead.Rating;
        var (ratePts, rateWhy) = r switch
        {
            null => (4, "sin nota"),
            >= 4.7 => (10, ""),
            >= 4.4 => (8, ""),
            >= 4.0 => (5, ""),
            _ => (1, ""),
        };
        parts.Add(new Part("nota", "Nota Maps", ratePts, 10,
            r is null ? rateWhy : $"nota {r.Value.ToString("0.0", CultureInfo.InvariantCulture)}"));

        parts.Add(WhatsappPart(lead));
        parts.Add(DigitalPart(lead));

        // ── Restas ─────────────────────────────────────────────────────────────────────
        if (!string.IsNullOrWhiteSpace(lead.BookingPlatform))
            parts.Add(new Part("competencia", "Ya usa un sistema", -15, 0, $"su web muestra {lead.BookingPlatform}"));
        if (ctx.SameNameCount >= 3)
            parts.Add(new Part("cadena", "Cadena", -10, 0, $"misma marca o cuenta de Instagram en {ctx.SameNameCount} leads"));
        if (code is not null && fit < EfcloudMinFitToWrite)
            parts.Add(new Part("descartado", "Rubro que no paga un sistema", -100, 0,
                ArcaEfcloudIdeas.For(code).Why ?? FitLabel(fit)));

        var score = Math.Clamp(parts.Sum(p => p.Points), 0, 100);
        return new Result(score, code, lead.City, parts);
    }

    /// <summary>Nivel mínimo del rubro ARCA para que el outbound de EFCloud le escriba a un lead.</summary>
    public const int EfcloudMinFitToWrite = 2;

    private static string FitLabel(int fit) => fit switch
    {
        >= 3 => "idea fuerte para EFCloud",
        2 => "buena idea para EFCloud",
        1 => "idea posible",
        0 => "poco probable",
        _ => "rubro que no va",
    };

    /// <summary>
    /// Rubro de un lead de EFCloud: el código ARCA con el que se lo buscó. Vale más si el nombre o la ficha de
    /// Google lo confirman (el clasificador de ARCA llega al mismo código, o al menos al mismo grupo).
    /// </summary>
    public static (string? Code, int Points, string Why) DetectArcaRubro(Lead lead)
    {
        var code = lead.ArcaActivityCode;
        if (string.IsNullOrWhiteSpace(code)) return (null, 0, "sin rubro ARCA");
        var searched = string.IsNullOrWhiteSpace(lead.SearchCategory) ? $"ARCA {code}" : $"{lead.SearchCategory} (ARCA {code})";
        var byName = ArcaLeadClassifier.Classify(new ArcaLeadClassifier.Input(lead.ProductKey, null, lead.Types, lead.Name, null)).Code;
        if (byName == code) return (code, 15, $"{searched}, el nombre lo confirma");
        if (byName is not null && code.Length >= 3 && byName.StartsWith(code[..3], StringComparison.Ordinal))
            return (code, 12, $"{searched}, el nombre es del mismo grupo");
        return (code, 10, searched);
    }

    private static string Followers(int n) => n >= 1000
        ? (n / 1000.0).ToString(n >= 10_000 ? "0" : "0.#", CultureInfo.InvariantCulture) + "k"
        : n.ToString(CultureInfo.InvariantCulture);

    /// <summary>Los orígenes donde "toman turnos por WhatsApp" está verificado.</summary>
    public static readonly string[] VerifiedWhatsappOrigins = { "whatsapp-publicado", "whatsapp-instagram" };

    public static string DetailJson(Result r) => JsonSerializer.Serialize(new
    {
        rubro = r.RubroKey,
        zona = r.ZoneLabel,
        parts = r.Parts.Select(p => new { key = p.Key, label = p.Label, points = p.Points, max = p.Max, why = p.Why }),
    });

    /// <summary>Rubro del lead: primero la categoría con la que se buscó, después el nombre, al final los tipos de Google.</summary>
    public static (Rubro? Rubro, int Points, string Why) DetectRubro(Lead lead)
    {
        var cat = Norm(lead.SearchCategory);
        var name = Norm(lead.Name);
        var rubros = RubrosFor(lead.ProductKey).ToList();
        var fromCat = rubros.FirstOrDefault(r => Matches(cat, r));
        var fromName = rubros.FirstOrDefault(r => Matches(name, r));
        // Buscado como "gimnasio" (el rubro general) pero el nombre dice algo más preciso ("CrossFit Tuluka",
        // "Shanti Yoga"): vale el del nombre, que es con el que se le habla en el mensaje.
        if (fromCat?.Key == "gimnasio" && fromName is not null && fromName != fromCat)
            return (fromName, 15, $"{fromName.Label} (por el nombre; buscado como gimnasio)");
        if (fromCat is not null)
        {
            var confirmed = Matches(name, fromCat);
            return (fromCat, confirmed ? 15 : 10, confirmed ? $"{fromCat.Label} (el nombre lo confirma)" : fromCat.Label);
        }
        if (fromName is not null) return (fromName, 10, $"{fromName.Label} (por el nombre)");

        var types = lead.Types ?? new List<string>();
        Rubro? fromTypes = lead.ProductKey == GymHero
            ? (types.Contains("gym") ? RubroByKey("gimnasio") : null)
            : lead.ProductKey != TurnosPro ? null
            : types.Contains("hair_care") ? RubroByKey("peluqueria")
            : types.Contains("spa") ? RubroByKey("estetica")
            : types.Contains("beauty_salon") ? RubroByKey("estetica")
            : null;
        if (fromTypes is not null) return (fromTypes, 6, $"{fromTypes.Label} (por la ficha de Google)");
        return (null, 0, string.IsNullOrWhiteSpace(lead.SearchCategory) ? "sin rubro" : $"{lead.SearchCategory} (no es de la tanda)");
    }

    private static bool Matches(string text, Rubro r) =>
        text.Length > 0 && (r.Keywords.Any(k => text.Contains(k, StringComparison.Ordinal))
                            || r.SearchTerms.Any(t => text.Contains(Norm(t), StringComparison.Ordinal)));

    /// <summary>"propia", "instagram", "facebook", "link-en-bio", "reservas" (un sistema de la competencia) o null.</summary>
    public static string? WebsiteKind(string? url, string? productKey = TurnosPro)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        var u = url.ToLowerInvariant();
        if (u.Contains("instagram.com")) return "instagram";
        if (u.Contains("facebook.com") || u.Contains("fb.com")) return "facebook";
        if (BookingPlatformIn(u, productKey) is not null) return "reservas";
        string[] bio = { "linktr.ee", "linktree", "beacons.ai", "taplink", "bio.link", "wa.link", "wa.me", "api.whatsapp", "linkin.bio", "lnk.bio", "campsite.bio", "agora.red", "canva.site" };
        if (bio.Any(u.Contains)) return "link-en-bio";
        return "propia";
    }

    /// <summary>Así termina el nombre del sistema cuando es la propia app: ese negocio ya es cliente y no se le escribe.</summary>
    public const string OwnClientMark = "(ya es cliente)";

    /// <summary>
    /// Sistemas de gestión de gimnasios que se reconocen por su dominio. GymHero también está: si su web ya usa
    /// nuestro link, es cliente. Wellhub/Gympass/TotalPass no van: son beneficios, no el sistema del gimnasio.
    /// </summary>
    public static readonly IReadOnlyList<(string Host, string Name)> GymPlatforms = new[]
    {
        ("gymhero.fitness", "GymHero (ya es cliente)"),
        ("crossfy", "Crossfy"), ("accesogym", "AccesoGym"), ("myfitnessapp", "My Fitness"), ("mindbody", "Mindbody"),
        ("glofox", "Glofox"), ("virtuagym", "Virtuagym"), ("trainingym", "Trainingym"), ("wodify", "Wodify"),
        ("wodbuster", "WodBuster"), ("aimharder", "AimHarder"), ("zenplanner", "Zen Planner"), ("pushpress", "PushPress"),
        ("boxmagic", "BoxMagic"), ("fitcolatam", "Fitco"), ("resawod", "Resawod"), ("agendapro", "AgendaPro"),
    };

    /// <summary>Sistemas de reserva de canchas (PlayCrew). Un club que ya reserva con PlayCrew es cliente.</summary>
    public static readonly IReadOnlyList<(string Host, string Name)> CourtPlatforms = new[]
    {
        ("playcrew", "PlayCrew (ya es cliente)"),
        ("atcsports", "ATC Sports"), ("alquilatucancha", "ATC Sports"), ("playtomic", "Playtomic"),
        ("matchpoint", "Matchpoint"), ("easycancha", "EasyCancha"), ("reservatucancha", "Reservá tu cancha"),
    };

    /// <summary>Los sistemas de la competencia de esa app (los de turnos para todo lo que no sea GymHero).</summary>
    public static IReadOnlyList<(string Host, string Name)> PlatformsFor(string? productKey) =>
        productKey switch
        {
            GymHero => GymPlatforms,
            PlayCrew => CourtPlatforms,
            // Un sistema de turnos no compite con un sistema a medida; un sistema de gestión sí.
            EfCloud => ManagementSystems,
            _ => BookingPlatforms,
        };

    /// <summary>
    /// Sistemas de turnos/reservas que se reconocen por su dominio (en la web del negocio o en sus links).
    /// TurnosPro también está: si su web ya usa nuestro link, es cliente.
    /// </summary>
    public static readonly IReadOnlyList<(string Host, string Name)> BookingPlatforms = new[]
    {
        ("turnos-pro.com", "TurnosPro (ya es cliente)"),
        ("agendapro", "AgendaPro"), ("fresha.com", "Fresha"), ("booksy.com", "Booksy"),
        ("reservio", "Reservio"), ("calendly.com", "Calendly"), ("simplybook", "SimplyBook"),
        ("setmore.com", "Setmore"), ("weibook", "Weibook"), ("turnito", "Turnito"),
        ("doctoralia", "Doctoralia"), ("topdoctors", "TopDoctors"), ("vagaro.com", "Vagaro"),
        ("treatwell", "Treatwell"), ("koibox", "Koibox"), ("bewe.", "Bewe"), ("appointy", "Appointy"),
        ("turnonet", "Turnonet"), ("sacarturno", "SacarTurno"), ("miturno", "MiTurno"), ("turnosweb", "TurnosWeb"),
        ("squareup.com/appointments", "Square"), ("mindbody", "Mindbody"), ("wonoma", "Wonoma"),
        ("turnau.app", "Turnau"), ("tuturno", "TuTurno"), ("agendaonline", "AgendaOnline"),
    };

    /// <summary>
    /// Sistemas de gestión que se reconocen en la web del negocio (EFCloud): si ya usa uno, le cuesta más cambiar.
    /// EFCloud también está: si la web es nuestra o linkea a efcloud.tech, ya es cliente y no se le escribe.
    /// </summary>
    public static readonly IReadOnlyList<(string Host, string Name)> ManagementSystems = new[]
    {
        ("efcloud.tech", "EFCloud (ya es cliente)"),
        ("odoo.com", "Odoo"), ("contabilium", "Contabilium"), ("xubio", "Xubio"), ("colppy", "Colppy"),
        ("alegra.com", "Alegra"), ("bejerman", "Bejerman"), ("axoft", "Tango"), ("tangogestion", "Tango"),
        ("tango gestion", "Tango"), ("tango gestión", "Tango"), ("sistemasdux", "Dux"), ("duxsoftware", "Dux"),
        ("holded.com", "Holded"), ("zoho.com", "Zoho"), ("finnegans", "Finnegans"), ("flexxus", "Flexxus"),
    };

    public static string? BookingPlatformIn(string? text, string? productKey = TurnosPro)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.ToLowerInvariant();
        foreach (var (host, name) in PlatformsFor(productKey))
            if (t.Contains(host, StringComparison.Ordinal)) return name;
        return null;
    }

    public static Zone? ZoneFor(double? lat, double? lng)
    {
        if (lat is null || lng is null) return null;
        return Zones
            .Select(z => (z, d: DistanceKm(lat.Value, lng.Value, z.Lat, z.Lng)))
            .Where(x => x.d <= x.z.RadiusKm)
            .OrderBy(x => x.d)
            .Select(x => x.z)
            .FirstOrDefault();
    }

    /// <summary>Sin coordenadas: el barrio/partido nombrado en la dirección (Places a veces no trae lat/lng).</summary>
    private static Zone? ZoneByText(Lead lead)
    {
        if (lead.Latitude is not null) return null; // con coordenadas manda la distancia
        var text = Norm($"{lead.Address} {lead.City}");
        return Zones.FirstOrDefault(z => text.Contains(Norm(z.Label.Split('/')[0].Trim()), StringComparison.Ordinal));
    }

    private static bool IsCaba(Lead lead)
    {
        var a = Norm($"{lead.Address} {lead.City} {lead.Province}");
        if (a.Contains("caba") || a.Contains("autonoma de buenos aires") || a.Contains("capital federal")) return true;
        if (System.Text.RegularExpressions.Regex.IsMatch(lead.Address ?? "", @"\bC1\d{3}")) return true;
        // Caja aproximada de la Ciudad.
        return lead.Latitude is >= -34.705 and <= -34.527 && lead.Longitude is >= -58.531 and <= -58.335;
    }

    public static double DistanceKm(double lat1, double lng1, double lat2, double lng2)
    {
        const double R = 6371;
        double Rad(double d) => d * Math.PI / 180;
        var dLat = Rad(lat2 - lat1);
        var dLng = Rad(lng2 - lng1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
              + Math.Cos(Rad(lat1)) * Math.Cos(Rad(lat2)) * Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
        return 2 * R * Math.Asin(Math.Sqrt(a));
    }

    /// <summary>Minúsculas, sin tildes y ñ→n: como se compara en todo el puntaje.</summary>
    public static string Norm(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var d = s.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        return new string(d.Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark).ToArray());
    }

    /// <summary>Desde cuántos leads con la misma cuenta de Instagram es una cadena a la que no se le escribe.</summary>
    public const int ChainExcludeCount = 5;

    /// <summary>
    /// Cadenas que el conteo de nombres no agarra (la marca es una sola palabra o muy corta: "SportClub Belgrano" y
    /// "SportClub La Barraca" no comparten las dos primeras). Van normalizadas; se compara el comienzo del nombre.
    /// </summary>
    private static readonly (string Start, string Brand)[] KnownChains =
    {
        ("sportclub", "SportClub"), ("sport club ", "SportClub"), ("on fit", "ON FIT"), ("onfit", "ON FIT"),
        ("megatlon", "Megatlon"), ("smart fit", "Smart Fit"), ("smartfit", "Smart Fit"), ("open sports", "Open Sports"),
        ("fitness ways", "Fitness Ways"), ("fwa - fitness ways", "Fitness Ways"),
    };

    public static string? KnownChainIn(string? name, string? productKey)
    {
        if (productKey != GymHero) return null;
        var n = Norm(name);
        foreach (var (start, brand) in KnownChains)
            if (n.StartsWith(start, StringComparison.Ordinal)) return brand;
        return null;
    }

    private static readonly System.Text.RegularExpressions.Regex ShopRx = new(
        @"\b(tienda|articulos deportivos|store|shop|compras|outlet|indumentaria|ropa|zapatillas?|zapatilleria|suplementos|equipamientos?|bicicleteria)\b",
        System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex GymOrClubRx = new(
        @"\b(gimnasio|gym|crossfit|box|pilates|yoga|club|complejo|escuela|academia|canchas?)\b",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Un comercio que entró por el término de búsqueda ("running team" trajo tiendas de zapatillas). "Gimnasio e
    /// indumentaria" sigue siendo un gimnasio. Solo GymHero y PlayCrew: en TurnosPro una "barber shop" es cliente.
    /// </summary>
    public static bool IsShop(string? name, string? productKey)
    {
        if (productKey is not (GymHero or PlayCrew)) return false;
        var n = Norm(name);
        return ShopRx.IsMatch(n) && !GymOrClubRx.IsMatch(n);
    }

    /// <summary>
    /// El perfil de Instagram (cuenta + cabecera) es de un negocio del rubro de la app. Se usa con los del listado de
    /// la competencia, que se buscan en Instagram por nombre: "Los Almendros" encontró una dietética.
    /// </summary>
    public static bool ProfileMatchesApp(string? handle, string? header, string? productKey)
    {
        var rubros = RubrosFor(productKey).ToList();
        if (rubros.Count == 0) return true;
        var text = Norm($"{handle} {header}");
        if (rubros.Any(r => Matches(text, r))) return true;
        return productKey == PlayCrew && System.Text.RegularExpressions.Regex.IsMatch(text, @"cancha|futbol|\bclub\b|complejo deportivo|polideportivo");
    }

    /// <summary>
    /// Nombre completo normalizado, para reconocer a quien ya tiene cuenta en la app (los tenants llegan sin teléfono).
    /// Vacío con una sola palabra: "Pilates" o "Barber" no identifican a nadie.
    /// </summary>
    public static string NameKey(string? name)
    {
        var words = System.Text.RegularExpressions.Regex.Replace(Norm(name), @"[^a-z0-9]+", " ")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length < 2 ? "" : string.Join(' ', words);
    }

    /// <summary>Lo que se guarda en Lead.BookingPlatform cuando el negocio ya tiene cuenta (termina en <see cref="OwnClientMark"/>).</summary>
    public static string OwnClientLabel(string appName) => $"cuenta en {appName} {OwnClientMark}";

    /// <summary>Palabras que en un gimnasio no distinguen una marca de otra ("Gimnasio Fitness X" no es cadena de "Gimnasio Fitness Y").</summary>
    private static readonly HashSet<string> GymGenericWords = new()
        { "gym", "gimnasio", "fitness", "club", "crossfit", "box", "training", "entrenamiento", "funcional", "pilates", "yoga", "academia", "escuela",
          "taekwondo", "taekwon", "itf", "karate", "danza", "danzas", "dance", "ballet", "natatorio", "polideportivo", "municipal", "municipalidad",
          "internacional", "integral", "instituto", "asociacion", "deportivo", "atletico", "social", "espacio", "reformer", "clases" };

    private static readonly HashSet<string> NoWords = new();

    /// <summary>Ídem clubes: "Club Tenis San Miguel" no es la misma marca que "Club Tenis Quilmes".</summary>
    private static readonly HashSet<string> CourtGenericWords = new()
        { "club", "padel", "paddle", "tenis", "tennis", "futbol", "complejo", "deportivo", "deportiva", "deportes", "polideportivo", "atletico", "atletica",
          "social", "cancha", "canchas", "municipal", "center", "indoor", "punto", "escuela", "asociacion", "sport", "sports", "casa", "biblioteca", "cultural" };

    /// <summary>Ídem TurnosPro: "Psicóloga Lic. Ana" no es la misma marca que "Psicóloga Lic. Laura".</summary>
    private static readonly HashSet<string> SalonGenericWords = new()
        { "psicologa", "psicologo", "psicologas", "psicologos", "psicologia", "psicoterapia", "psicoanalista", "lic", "licenciada", "licenciado", "dra", "doctora",
          "terapia", "peluqueria", "peluquerias", "barberia", "barber", "shop", "hair", "nails", "nail", "unas", "lash", "lashes", "pestanas", "cejas",
          "depilacion", "definitiva", "laser", "belleza", "beauty", "bar", "estilista", "manicuria", "salon", "cosmetologia", "consultorio" };

    /// <summary>Clave para detectar cadenas: las 2 primeras palabras significativas del nombre.</summary>
    public static string ChainKey(string? name, string? productKey = TurnosPro)
    {
        var words = Norm(name).Split(new[] { ' ', '-', '|', '·', ',', '.', '(', ')' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length > 2 && w is not ("los" or "las" or "del" or "the" or "spa" or "salon" or "centro" or "estetica" or "studio" or "estudio"))
            .Where(w => w is not ("contacto" or "whatsapp"))
            .Where(w => !(productKey switch { GymHero => GymGenericWords, PlayCrew => CourtGenericWords, TurnosPro => SalonGenericWords, _ => NoWords }).Contains(w))
            .Take(2)
            .ToList();
        // Con una sola palabra ("nails", "lash") no se puede decir que sea la misma marca.
        return words.Count < 2 ? "" : string.Join(' ', words);
    }
}
