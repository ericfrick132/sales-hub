using System.Text.RegularExpressions;

namespace SalesHub.Infrastructure.Arca;

/// <summary>
/// Qué escribir en Google Maps para encontrar negocios de un rubro ARCA (CLAE F.883), y a qué app
/// de efcloud le sirven. Lo usa el userscript de captura (SalesHub Maps Capture): el vendedor elige
/// un rubro del nomenclador, el panel muestra estos términos y cada uno abre una búsqueda en Maps.
/// Para los códigos sin términos cargados a mano se arma uno desde la descripción oficial.
/// </summary>
public static partial class ArcaSearchTerms
{
    private static readonly Dictionary<string, string[]> Curated = new()
    {
        // Deporte y fitness
        ["931050"] = new[] { "gimnasio", "pilates", "yoga", "crossfit", "entrenamiento funcional", "box de crossfit", "spinning" },
        ["854950"] = new[] { "escuela de natación", "artes marciales", "taekwondo", "karate", "boxeo", "escuela de fútbol", "gimnasia artística" },
        ["854960"] = new[] { "escuela de danza", "estudio de danza", "escuela de música", "academia de baile" },
        ["931010"] = new[] { "club deportivo", "club de pádel", "club de tenis", "club de fútbol" },
        ["931020"] = new[] { "cancha de pádel", "cancha de fútbol 5", "complejo deportivo", "cancha de tenis", "cancha de squash" },
        ["931042"] = new[] { "personal trainer", "entrenador personal" },
        ["931090"] = new[] { "escuela de surf", "escalada", "centro deportivo" },

        // Belleza y cuidado personal
        ["960201"] = new[] { "peluquería", "barbería", "peluquería unisex" },
        ["960202"] = new[] { "salón de belleza", "manicuría", "uñas", "pestañas", "depilación", "cosmetología" },
        ["960910"] = new[] { "centro de estética", "spa", "masajes", "estética corporal" },
        ["960990"] = new[] { "estudio de tatuajes", "piercing" },

        // Salud
        ["862200"] = new[] { "odontólogo", "consultorio odontológico", "clínica dental", "ortodoncia" },
        ["869010"] = new[] { "kinesiólogo", "kinesiología", "fisioterapia", "rehabilitación" },
        ["869090"] = new[] { "psicólogo", "nutricionista", "fonoaudiólogo", "podólogo", "psicopedagoga" },
        ["862110"] = new[] { "consultorio médico", "centro médico", "dermatólogo", "pediatra" },
        ["750000"] = new[] { "veterinaria" },

        // Construcción y profesionales
        ["711001"] = new[] { "estudio de arquitectura", "arquitecto", "ingeniero civil" },
        ["711009"] = new[] { "estudio de ingeniería" },
        ["410011"] = new[] { "constructora", "empresa constructora", "reformas" },
        ["410021"] = new[] { "constructora de obras comerciales" },
        ["682091"] = new[] { "inmobiliaria" },
        ["691001"] = new[] { "estudio jurídico", "abogado" },
        ["692000"] = new[] { "estudio contable", "contador" },

        // Comercio
        ["469090"] = new[] { "distribuidora", "mayorista", "importadora" },
        ["479101"] = new[] { "tienda online" },
        ["477190"] = new[] { "tienda de ropa", "indumentaria", "boutique" },
        ["477140"] = new[] { "indumentaria deportiva" },
        ["477220"] = new[] { "zapatería" },
        ["475230"] = new[] { "ferretería" },
        ["477310"] = new[] { "farmacia" },
        ["477410"] = new[] { "óptica" },
        ["477470"] = new[] { "pet shop", "forrajería" },
        ["472120"] = new[] { "dietética" },
        ["472171"] = new[] { "panadería" },
        ["472130"] = new[] { "carnicería" },
        ["472160"] = new[] { "verdulería" },
        ["471120"] = new[] { "supermercado" },
        ["471130"] = new[] { "almacén", "autoservicio", "minimercado" },
        ["471190"] = new[] { "kiosco", "polirrubro" },

        // Gastronomía y alojamiento
        ["561011"] = new[] { "restaurante", "parrilla", "bodegón" },
        ["561013"] = new[] { "hamburguesería", "comida rápida" },
        ["561014"] = new[] { "bar", "cafetería", "cervecería" },
        ["561020"] = new[] { "pizzería", "rotisería", "casa de empanadas" },
        ["561030"] = new[] { "heladería" },
        ["551022"] = new[] { "hotel", "hostería", "apart hotel" },

        // Educación
        ["854910"] = new[] { "instituto de inglés", "escuela de idiomas" },
        ["854990"] = new[] { "apoyo escolar", "academia" },

        // Agro (los primeros clientes de EFCloud por anuncio: feedlot, cría con caravanas)
        ["014115"] = new[] { "feedlot" },
        ["014113"] = new[] { "establecimiento ganadero" },
        ["014121"] = new[] { "cabaña bovina" },
        ["014114"] = new[] { "invernada" },
        ["014610"] = new[] { "tambo" },
        ["016111"] = new[] { "contratista rural" },
        ["016112"] = new[] { "fumigación terrestre" },
        ["016120"] = new[] { "contratista de cosecha" },

        // Ideas fuertes de EFCloud (ArcaEfcloudIdeas): cómo los busca la gente en Maps
        ["101030"] = new[] { "fábrica de fiambres" },
        ["107410"] = new[] { "fábrica de pastas" },
        ["107500"] = new[] { "comidas congeladas" },
        ["110300"] = new[] { "fábrica de cerveza artesanal" },
        ["110411"] = new[] { "agua en bidones" },
        ["110412"] = new[] { "sodería" },
        ["181109"] = new[] { "imprenta", "gráfica" },
        ["239600"] = new[] { "marmolería" },
        ["251101"] = new[] { "carpintería metálica", "herrería" },
        ["259993"] = new[] { "tornería" },
        ["310010"] = new[] { "fábrica de muebles", "carpintería" },
        ["331220"] = new[] { "taller de maquinaria agrícola" },
        ["432190"] = new[] { "electricista", "instalaciones eléctricas" },
        ["432200"] = new[] { "gasista", "instalaciones sanitarias", "climatización" },
        ["433010"] = new[] { "herrería de obra", "aberturas" },
        ["433020"] = new[] { "durlock" },
        ["433040"] = new[] { "empresa de pintura" },
        ["451210"] = new[] { "agencia de autos usados" },
        ["452210"] = new[] { "gomería" },
        ["452600"] = new[] { "chapa y pintura" },
        ["452910"] = new[] { "taller de gnc" },
        ["452990"] = new[] { "taller mecánico" },
        ["453100"] = new[] { "distribuidora de repuestos" },
        ["453291"] = new[] { "repuestos de autos" },
        ["492120"] = new[] { "remisería" },
        ["492130"] = new[] { "transporte escolar" },
        ["492210"] = new[] { "mudanzas" },
        ["492221"] = new[] { "transporte de cereales" },
        ["492230"] = new[] { "transporte de hacienda" },
        ["492280"] = new[] { "fletes" },
        ["492290"] = new[] { "transporte de cargas" },
        ["523011"] = new[] { "despachante de aduana" },
        ["523039"] = new[] { "operador logístico" },
        ["530090"] = new[] { "mensajería", "cadetería" },
        ["562010"] = new[] { "catering", "viandas para empresas" },
        ["562099"] = new[] { "viandas" },
        ["614010"] = new[] { "proveedor de internet" },
        ["649290"] = new[] { "préstamos personales", "financiera" },
        ["662020"] = new[] { "productor de seguros", "broker de seguros" },
        ["681010"] = new[] { "salón de fiestas" },
        ["682010"] = new[] { "administración de consorcios" },
        ["771110"] = new[] { "alquiler de autos" },
        ["771190"] = new[] { "alquiler de camionetas" },
        ["772099"] = new[] { "alquiler de vajilla" },
        ["773010"] = new[] { "alquiler de maquinaria agrícola" },
        ["773030"] = new[] { "alquiler de maquinaria", "alquiler de andamios" },
        ["780000"] = new[] { "agencia de personal" },
        ["801020"] = new[] { "alarmas y monitoreo" },
        ["801090"] = new[] { "seguridad privada" },
        ["812010"] = new[] { "empresa de limpieza" },
        ["812020"] = new[] { "control de plagas", "fumigación" },
        ["813000"] = new[] { "jardinería y parques" },
        ["823000"] = new[] { "organización de eventos" },
        ["851010"] = new[] { "jardín maternal" },
        ["851020"] = new[] { "colegio privado", "jardín de infantes" },
        ["852100"] = new[] { "colegio secundario privado" },
        ["863110"] = new[] { "laboratorio de análisis clínicos" },
        ["863120"] = new[] { "diagnóstico por imágenes" },
        ["864000"] = new[] { "emergencias médicas", "ambulancias" },
        ["870210"] = new[] { "geriátrico", "residencia para adultos mayores" },
        ["951100"] = new[] { "servicio técnico de computadoras" },
        ["951200"] = new[] { "servicio técnico de celulares" },
        ["952100"] = new[] { "service de electrodomésticos" },
        ["960101"] = new[] { "lavandería" },
        ["960102"] = new[] { "tintorería" },
        ["960300"] = new[] { "casa velatoria", "cochería" },
        ["382010"] = new[] { "chatarrería" },
        ["811000"] = new[] { "mantenimiento de edificios" },
    };

    /// <summary>App de efcloud que le sirve a cada rubro (por código exacto o por prefijo de grupo/división).</summary>
    private static readonly (string Prefix, string Product)[] ProductByPrefix =
    {
        ("931050", "gymhero"), ("931041", "gymhero"), ("931042", "gymhero"), ("854950", "gymhero"), ("854960", "gymhero"),
        ("931010", "playcrew"), ("931020", "playcrew"), ("931090", "playcrew"),
        ("9602", "turnospro"), ("9609", "turnospro"), ("862", "turnospro"), ("869", "turnospro"), ("750000", "turnospro"),
        ("7110", "construction"), ("410", "construction"),
        ("46", "unistock"), ("47", "unistock"),
    };

    public static string? SuggestedProduct(string code) =>
        ProductByPrefix.Where(p => code.StartsWith(p.Prefix, StringComparison.Ordinal))
            .OrderByDescending(p => p.Prefix.Length)
            .Select(p => p.Product)
            .FirstOrDefault();

    /// <summary>
    /// El rubro tiene términos de Maps escritos a mano (no derivados de la descripción): el piloto automático los
    /// prefiere al arrancar, porque los derivados muchas veces no son como busca la gente.
    /// </summary>
    public static bool IsCurated(string code) => Curated.ContainsKey(code);

    public static IReadOnlyList<string> For(string code, string description)
    {
        if (Curated.TryGetValue(code, out var terms)) return terms;
        var derived = FromDescription(description);
        return string.IsNullOrWhiteSpace(derived) ? Array.Empty<string>() : new[] { derived };
    }

    /// <summary>
    /// Lo que se escribe en Maps, armado desde la descripción oficial:
    ///   "Venta al por menor de artículos de librería y papelería (Incluye ...)" → "artículos de librería y papelería"
    ///   "Venta al por mayor de productos lácteos" → "distribuidora de productos lácteos"
    ///   "Fabricación de muebles y partes de muebles, principalmente de madera" → "fábrica de muebles y partes de muebles"
    ///   "Cría de ganado bovino, excepto la realizada en cabañas..." → "cría de ganado bovino"
    /// Saca el paréntesis, los "n.c.p.", las aclaraciones ("excepto…", "principalmente…") y los encabezados
    /// genéricos ("Servicios de", "Venta al por menor de", …). No siempre queda como lo busca la gente: en
    /// Leads → Buscar se puede reescribir antes de buscar.
    /// </summary>
    internal static string FromDescription(string description)
    {
        var s = description;
        var paren = s.IndexOf('(');
        if (paren > 0) s = s[..paren];
        s = NcpRegex().Replace(s, " ");
        s = TailRegex().Replace(s, "");
        s = WhitespaceRegex().Replace(s, " ").Trim().TrimEnd(',', '.', ';', '-', ' ');
        Match m;
        if ((m = WholesaleRegex().Match(s)).Success) s = "distribuidora de " + m.Groups["rest"].Value;
        else if ((m = FactoryRegex().Match(s)).Success) s = "fábrica de " + m.Groups["rest"].Value;
        else s = PrefixRegex().Replace(s, "");
        s = WhitespaceRegex().Replace(s, " ").Trim().TrimEnd(',', '.', ';');
        // Listas largas ("equipos, periféricos, accesorios y …"): Maps busca mejor con la primera parte.
        var comma = s.IndexOf(',');
        if (s.Length > 45 && comma >= 15) s = s[..comma];
        return s.Length == 0 ? s : char.ToLowerInvariant(s[0]) + s[1..];
    }

    [GeneratedRegex(@"\bn\.\s*c\.\s*p\.?", RegexOptions.IgnoreCase)]
    private static partial Regex NcpRegex();

    /// <summary>Aclaraciones del nomenclador que no sirven para buscar: desde "excepto", "principalmente", etc. hasta el final.</summary>
    [GeneratedRegex(@"\s*,?\s*\b(excepto|excepción|principalmente|realizad[oa]s?|sin\s+predominio|incluso|y\s+otr[oa]s?)\b.*$", RegexOptions.IgnoreCase)]
    private static partial Regex TailRegex();

    [GeneratedRegex(@"^venta\s+al\s+por\s+mayor\s+(en\s+comisión\s+o\s+consignación\s+)?(de\s+|en\s+)?(?<rest>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex WholesaleRegex();

    [GeneratedRegex(@"^(fabricación|elaboración(\s+industrial)?)\s+de\s+(?<rest>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex FactoryRegex();

    [GeneratedRegex(@"^(servicios?\s+(de\s+|para\s+(la\s+)?|relacionados\s+con\s+(la\s+|el\s+)?)?|venta\s+al\s+por\s+(menor|mayor)\s+(de\s+|en\s+)?|enseñanza\s+(de\s+)?|explotación\s+de\s+|fabricación\s+de\s+)", RegexOptions.IgnoreCase)]
    private static partial Regex PrefixRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
