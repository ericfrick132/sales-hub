namespace SalesHub.Core.Domain.Entities;

/// <summary>
/// Piloto automático del outbound de una app (Eric 30/11/2026, para EFCloud: "que corra en automático, que se
/// auto-mejore y que empiece a enviar"; "primero busca y después califica"). Busca todos los días en Places hasta
/// <see cref="DailySearches"/>, sin esperar a que falten leads: elige el rubro del nomenclador de ARCA y la ciudad
/// según lo que vino rindiendo (leads alcanzables y respuestas) y sigue probando ideas nuevas. Después el puntaje
/// ordena y la línea les escribe a los mejores. Una fila por app. Se edita en Leads → Buscar.
/// </summary>
public class ProspectAutopilot
{
    public string ProductKey { get; set; } = string.Empty;

    public bool Enabled { get; set; }

    /// <summary>
    /// Quién busca: "extension" (Eric 30/11: "tenés la extensión, tenemos que usar eso") = la extensión de Chrome de
    /// la Mac lee Google Maps, gratis; "places" = el servidor usa la API de Google Places (paga por ficha).
    /// </summary>
    public string Source { get; set; } = ProspectSearch.SourceExtension;

    /// <summary>Tope de búsquedas por día.</summary>
    public int DailySearches { get; set; } = 60;
    /// <summary>Negocios que lee cada búsqueda.</summary>
    public int PerQuery { get; set; } = 20;

    /// <summary>Nivel mínimo de idea del rubro (ArcaEfcloudIdeas: 3 fuerte, 2 buena, 1 posible).</summary>
    public int MinFit { get; set; } = 2;

    /// <summary>No busca rubros que ya cubre otra app de efcloud (gimnasios, peluquerías, distribuidoras...).</summary>
    public bool SkipOtherApps { get; set; } = true;

    /// <summary>Zonas/ciudades donde busca (claves de ProspectScorer.Zones/Cities). Vacío = todas.</summary>
    public List<string> Zones { get; set; } = new();

    /// <summary>Franja en la que busca, hora Argentina: [desde, hasta).</summary>
    public int FromHour { get; set; } = 9;
    public int ToHour { get; set; } = 21;

    public DateTimeOffset? LastRunAt { get; set; }
    /// <summary>Qué hizo o por qué no buscó en la última pasada ("fuera de horario", "tope del día"...).</summary>
    public string? LastNote { get; set; }

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
