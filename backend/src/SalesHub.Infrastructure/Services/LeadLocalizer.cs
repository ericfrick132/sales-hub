using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SalesHub.Core.Domain.Entities;

namespace SalesHub.Infrastructure.Services;

/// <summary>
/// País del contacto. Primero el prefijo del teléfono (598 Uruguay, 52 México, 56 Chile, 34 España, 54 Argentina); si el
/// número no se conoce (JID @lid), una mención clara en su primer mensaje ("tengo un gimnasio en Uruguay").
/// Si el teléfono dice Argentina, manda el teléfono: en Buenos Aires hay calles Uruguay, México, Chile y España.
/// </summary>
public static class LeadCountry
{
    public sealed record Info(string Code, string Name, bool Voseo, string TimeZoneId);

    public static readonly IReadOnlyDictionary<string, Info> Known = new Dictionary<string, Info>
    {
        ["AR"] = new("AR", "Argentina", true, "America/Argentina/Buenos_Aires"),
        ["UY"] = new("UY", "Uruguay", true, "America/Montevideo"),
        ["MX"] = new("MX", "México", false, "America/Mexico_City"),
        ["CL"] = new("CL", "Chile", false, "America/Santiago"),
        ["ES"] = new("ES", "España", false, "Europe/Madrid"),
    };

    private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly (string Code, Regex Rx)[] Mentions =
    {
        ("UY", new Regex(@"\b(en|de|desde)\s+(uruguay|montevideo|punta del este)\b(?!\s*\d)", Opt)),
        ("MX", new Regex(@"\b(en|de|desde)\s+(m[eé]xico|cdmx|guadalajara|monterrey)\b(?!\s*\d)", Opt)),
        ("CL", new Regex(@"\b(en|de|desde)\s+(chile|santiago de chile|valpara[ií]so|vi[nñ]a del mar)\b(?!\s*\d)", Opt)),
        ("ES", new Regex(@"\b(en|de|desde)\s+(espa[nñ]a|madrid|barcelona)\b(?!\s*\d)", Opt)),
    };

    /// <summary>País por el teléfono (null si no hay número o el prefijo no se conoce).</summary>
    public static string? FromPhone(Lead lead)
    {
        foreach (var p in new[] { lead.WhatsappPhone, lead.RawPhone, JidPhone(lead.WhatsappJid) })
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            var c = ArAreaCodes.Resolve(p).Country;
            if (c is not null) return c;
        }
        return null;
    }

    private static string? JidPhone(string? jid) =>
        jid is not null && jid.EndsWith("@s.whatsapp.net", StringComparison.OrdinalIgnoreCase) ? jid.Split('@')[0] : null;

    public static string? FromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var (code, rx) in Mentions)
            if (rx.IsMatch(text)) return code;
        return null;
    }

    /// <summary>Corrige lead.Country con el teléfono o, sin teléfono, con su primer mensaje. True si cambió.</summary>
    public static bool Refresh(Lead lead, string? firstInbound)
    {
        var detected = FromPhone(lead) ?? FromText(firstInbound);
        if (detected is null || !Known.ContainsKey(detected) || lead.Country == detected) return false;
        lead.Country = detected;
        return true;
    }
}

/// <summary>
/// Adapta lo que manda el bot a un contacto de otro país: precios de GymHero en su moneda (de la API pública
/// de GymHero, la misma de las páginas /uy, /mx, /cl y /es), "tú" en vez de vos para México, Chile y España, y "hora de
/// Argentina" en los horarios si su huso es otro. Para Argentina no cambia nada.
/// </summary>
public sealed class LeadLocalizer
{
    private readonly IHttpClientFactory _http;
    private readonly IMemoryCache _cache;
    private readonly ILogger<LeadLocalizer> _log;
    private readonly string _apiBase;

    public LeadLocalizer(IHttpClientFactory http, IMemoryCache cache, IConfiguration config, ILogger<LeadLocalizer> log)
    {
        _http = http; _cache = cache; _log = log;
        _apiBase = (config["GymHero:PublicApiBase"] ?? "https://api.gymhero.fitness").TrimEnd('/');
    }

    private sealed record Plan(string Code, decimal Monthly, string Currency, decimal? WhatsAppAddon);

    // Respaldo si la API de GymHero no contesta (precios publicados al 22/12/2026).
    private static readonly Dictionary<string, Plan[]> Fallback = new()
    {
        ["AR"] = new Plan[] { new("starter", 50000, "ARS", 10000), new("coaching-pro", 69000, "ARS", 10000), new("multi-sede", 99000, "ARS", 10000),
                              new("whatsapp-cap", 8000, "ARS", null), new("whatsapp-ilimitado", 18000, "ARS", null) },
        ["UY"] = new Plan[] { new("starter", 35, "USD", 8), new("coaching-pro", 59, "USD", 8), new("multi-sede", 79, "USD", 8),
                              new("whatsapp-cap", 7, "USD", null), new("whatsapp-ilimitado", 14, "USD", null) },
        ["CL"] = new Plan[] { new("starter", 29999, "CLP", 7400), new("coaching-pro", 59, "USD", 8), new("multi-sede", 79, "USD", 8),
                              new("whatsapp-cap", 7, "USD", null), new("whatsapp-ilimitado", 14, "USD", null) },
        ["MX"] = new Plan[] { new("starter", 599, "MXN", 140), new("coaching-pro", 990, "MXN", 140), new("multi-sede", 1390, "MXN", 140),
                              new("whatsapp-cap", 110, "MXN", null), new("whatsapp-ilimitado", 250, "MXN", null) },
        ["ES"] = new Plan[] { new("starter", 29, "EUR", 8), new("coaching-pro", 49, "EUR", 8), new("multi-sede", 79, "EUR", 8),
                              new("whatsapp-cap", 6, "EUR", null), new("whatsapp-ilimitado", 13, "EUR", null) },
    };

    public static bool IsForeign(Lead lead, out LeadCountry.Info info)
    {
        info = default!;
        return lead.Country is { Length: > 0 } c && c != "AR" && LeadCountry.Known.TryGetValue(c, out info!);
    }

    private static bool IsGymHero(Lead lead) => string.Equals(lead.ProductKey, "gymhero", StringComparison.OrdinalIgnoreCase);

    /// <summary>El texto tal como lo tiene que leer ese contacto.</summary>
    public async Task<string> ApplyAsync(Lead lead, string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text) || !IsForeign(lead, out var info)) return text;
        if (IsGymHero(lead)) text = await LocalPricesAsync(info.Code, text, ct);
        if (!info.Voseo) text = Tuteo.Apply(text);
        if (OtherTimeZone(info)) text = HoraArgentina(text);
        return text;
    }

    /// <summary>Línea para el prompt de la IA: país, vos o tú, y cómo escribir precios y horarios. Vacío en Argentina.</summary>
    public static string Prompt(Lead lead)
    {
        if (!IsForeign(lead, out var info)) return string.Empty;
        var sb = new StringBuilder($"\n\nPAÍS DEL CONTACTO: {info.Name}. ");
        sb.Append(info.Voseo
            ? "Hablale de vos, como en Argentina."
            : "Háblale de tú, nunca de vos: \"tienes\", \"quieres\", \"puedes\", \"cuéntame\"; nada de \"tenés\", \"querés\", \"podés\" ni \"contame\". Sin modismos argentinos (\"che\", \"re\", \"laburo\").");
        if (IsGymHero(lead))
            sb.Append(" Precios: con el signo $ tal cual figuran en el producto, sin decir \"pesos\" ni \"ARS\" (el sistema los pasa solo a la moneda de " + info.Name + ").");
        if (OtherTimeZone(info))
            sb.Append(" Los horarios de llamada son hora de Argentina.");
        return sb.ToString();
    }

    private async Task<Plan[]> PlansAsync(string country, CancellationToken ct)
    {
        var plans = await _cache.GetOrCreateAsync($"gymhero-plans-{country}", async e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(6);
            try
            {
                var client = _http.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(8);
                var json = await client.GetStringAsync($"{_apiBase}/api/subscription/plans?country={country}", ct);
                using var doc = JsonDocument.Parse(json);
                var list = doc.RootElement.GetProperty("data").EnumerateArray()
                    .Select(p => new Plan(
                        p.GetProperty("code").GetString() ?? "",
                        p.GetProperty("monthlyPrice").GetDecimal(),
                        p.GetProperty("currency").GetString() ?? "",
                        p.TryGetProperty("whatsAppAddonPriceMonthly", out var w) && w.ValueKind == JsonValueKind.Number ? w.GetDecimal() : null))
                    .Where(p => p.Code.Length > 0)
                    .ToArray();
                if (list.Length > 0) return list;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "No pude leer los planes de GymHero para {Country}; uso los de respaldo", country);
                e.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10);
            }
            return Fallback.TryGetValue(country, out var f) ? f : Array.Empty<Plan>();
        });
        return plans ?? Array.Empty<Plan>();
    }

    // "$50.000", "$ 50.000", "$50000", "ARS 50.000", "50.000 pesos"; también "50 mil".
    private static readonly Regex PriceRx = new(
        @"(?:\$\s?|ARS\s?)(?<n>\d{1,3}(?:\.\d{3})+|\d{4,6})(?:\s?(?:ARS|pesos(?: argentinos)?))?" +
        @"|(?<m>\d{1,3})\s?mil(?:\s?pesos(?: argentinos)?)?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private async Task<string> LocalPricesAsync(string country, string text, CancellationToken ct)
    {
        if (!PriceRx.IsMatch(text)) return text;
        var ar = await PlansAsync("AR", ct);
        var local = (await PlansAsync(country, ct)).ToDictionary(p => p.Code, StringComparer.OrdinalIgnoreCase);
        var map = new Dictionary<decimal, string>();
        foreach (var p in ar)
        {
            if (!local.TryGetValue(p.Code, out var l)) continue;
            map.TryAdd(p.Monthly, Money(l.Monthly, l.Currency));
            if (p.WhatsAppAddon is { } wa && l.WhatsAppAddon is { } lwa) map.TryAdd(wa, Money(lwa, l.Currency));
        }
        if (map.Count == 0) return text;
        return PriceRx.Replace(text, m =>
        {
            var value = m.Groups["n"].Success
                ? decimal.Parse(m.Groups["n"].Value.Replace(".", ""), CultureInfo.InvariantCulture)
                : decimal.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture) * 1000;
            return map.TryGetValue(value, out var shown) ? shown : m.Value;
        });
    }

    public static string Money(decimal value, string currency) => currency.ToUpperInvariant() switch
    {
        "USD" => "USD " + value.ToString("0.##", CultureInfo.InvariantCulture),
        "MXN" => "$" + value.ToString("#,0.##", CultureInfo.GetCultureInfo("en-US")) + " MXN",
        "EUR" => value.ToString("#,0.##", CultureInfo.GetCultureInfo("es-AR")) + " €",
        "ARS" => "$" + value.ToString("#,0", CultureInfo.GetCultureInfo("es-AR")),
        var c => c + " " + value.ToString("#,0.##", CultureInfo.GetCultureInfo("es-AR")),
    };

    private static bool OtherTimeZone(LeadCountry.Info info)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var ar = TimeZoneInfo.FindSystemTimeZoneById(LeadCountry.Known["AR"].TimeZoneId).GetUtcOffset(now);
            return TimeZoneInfo.FindSystemTimeZoneById(info.TimeZoneId).GetUtcOffset(now) != ar;
        }
        catch (TimeZoneNotFoundException) { return info.Code == "MX"; }
    }

    private static readonly Regex HoraRx = new(@"\ba las \d{1,2}(?:[:.]\d{2})?(?:\s?(?:hs|h))?\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>En cada mensaje con un horario, "(hora de Argentina)" después del último.</summary>
    public static string HoraArgentina(string text)
    {
        var parts = text.Split("[NUEVO_MENSAJE]");
        for (var i = 0; i < parts.Length; i++)
        {
            var ms = HoraRx.Matches(parts[i]);
            if (ms.Count == 0 || parts[i].Contains("hora de argentina", StringComparison.OrdinalIgnoreCase)) continue;
            var last = ms[^1];
            parts[i] = parts[i].Insert(last.Index + last.Length, " (hora de Argentina)");
        }
        return string.Join("[NUEVO_MENSAJE]", parts);
    }
}

/// <summary>
/// Pasa el voseo del bot a tú para México, Chile y España. Solo cambia lo que se escribe distinto: los verbos regulares
/// sin tilde ("usas", "cobras", "avisame") ya son iguales en las dos formas.
/// </summary>
public static class Tuteo
{
    private static readonly Dictionary<string, string> Words = Build();

    private static Dictionary<string, string> Build()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Pair(string vos, string tu) { d[vos] = tu; var plano = SinTilde(vos); if (plano != vos) d[plano] = tu; }
        // Presente con cambio de raíz o irregular.
        Pair("tenés", "tienes"); Pair("querés", "quieres"); Pair("podés", "puedes"); Pair("decís", "dices");
        Pair("venís", "vienes"); Pair("preferís", "prefieres"); Pair("contás", "cuentas"); Pair("empezás", "empiezas");
        Pair("pensás", "piensas"); Pair("encontrás", "encuentras"); Pair("probás", "pruebas"); Pair("volvés", "vuelves");
        Pair("entendés", "entiendes"); Pair("atendés", "atiendes"); Pair("sentís", "sientes"); Pair("pedís", "pides");
        Pair("seguís", "sigues"); Pair("elegís", "eliges"); Pair("mostrás", "muestras"); Pair("recordás", "recuerdas");
        Pair("cerrás", "cierras"); Pair("vivís", "vives"); Pair("abrís", "abres"); Pair("escribís", "escribes");
        Pair("recibís", "recibes"); Pair("decidís", "decides"); Pair("compartís", "compartes"); Pair("subís", "subes");
        d["sos"] = "eres";
        // Presente regular con tilde (sin tilde ya es igual).
        foreach (var v in new[] { "hacés", "sabés", "usás", "cobrás", "llevás", "manejás", "trabajás", "arrancás", "pagás",
                     "anotás", "mandás", "buscás", "necesitás", "tomás", "registrás" })
            d[v] = SinTilde(v);
        // Imperativos.
        Pair("probá", "prueba"); d["probalo"] = "pruébalo"; d["probala"] = "pruébala"; d["probálo"] = "pruébalo";
        d["contame"] = "cuéntame"; Pair("contá", "cuenta"); d["contanos"] = "cuéntanos"; d["contale"] = "cuéntale";
        d["decime"] = "dime"; d["decinos"] = "dinos"; d["decí"] = "di"; d["decile"] = "dile";
        d["escribime"] = "escríbeme"; d["escribinos"] = "escríbenos"; d["escribí"] = "escribe";
        d["elegí"] = "elige"; d["elegilo"] = "elígelo"; d["vení"] = "ven"; d["tené"] = "ten"; d["tenelo"] = "tenlo";
        d["hacé"] = "haz"; d["hacelo"] = "hazlo"; d["poné"] = "pon"; d["ponelo"] = "ponlo";
        d["mostrame"] = "muéstrame"; d["mostranos"] = "muéstranos"; d["acordate"] = "acuérdate";
        Pair("empezá", "empieza");
        foreach (var v in new[] { "arrancá", "mirá", "avisá", "mandá", "pasá", "llamá", "agendá", "anotá", "esperá", "dejá",
                     "tomá", "entrá", "descargá", "bajá", "completá", "respondé", "contestá", "fijá", "cargá", "registrá" })
            d[v] = SinTilde(v);
        // Modismos argentinos.
        d["laburo"] = "trabajo"; d["laburos"] = "trabajos"; d["laburar"] = "trabajar"; d["laburando"] = "trabajando";
        d["copado"] = "genial"; d["copada"] = "genial"; d["bárbaro"] = "genial"; d["barbaro"] = "genial";
        d["posta"] = "en serio"; d["celu"] = "celular";
        return d;
    }

    private static string SinTilde(string s) => s.Replace('á', 'a').Replace('é', 'e').Replace('í', 'i').Replace('ó', 'o').Replace('ú', 'u');

    private const RegexOptions Opt = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly (Regex Rx, string To)[] Phrases =
    {
        (new Regex(@"\b(a|para|de|por|sin)\s+vos\b", Opt), "$1 ti"),
        (new Regex(@"\bcon\s+vos\b", Opt), "contigo"),
        (new Regex(@"\bvos\b", Opt), "tú"),
        (new Regex(@"\bche\b,?\s*", Opt), ""),
        (new Regex(@"\bre\s+(?=\p{L})", Opt), ""),   // "re fácil", "te re sirve": se saca
    };
    private static readonly Regex Word = new(@"\p{L}+", RegexOptions.CultureInvariant);

    public static string Apply(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        foreach (var (rx, to) in Phrases)
            text = rx.Replace(text, m => SameCase(m.Value, m.Result(to)));
        return Word.Replace(text, m => Words.TryGetValue(m.Value, out var t) ? SameCase(m.Value, t) : m.Value);
    }

    private static string SameCase(string original, string replacement) =>
        replacement.Length > 0 && original.Length > 0 && char.IsUpper(original[0])
            ? char.ToUpper(replacement[0], CultureInfo.InvariantCulture) + replacement[1..]
            : replacement;
}
