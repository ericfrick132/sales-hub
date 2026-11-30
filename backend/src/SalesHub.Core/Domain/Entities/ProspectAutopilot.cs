namespace SalesHub.Core.Domain.Entities;

/// <summary>
/// Piloto automático del outbound de una app (Eric 30/11/2026, para EFCloud: "que corra en automático, que se
/// auto-mejore y que empiece a enviar"). Mientras la reserva de leads listos para la línea no alcance para
/// <see cref="ReserveDays"/> días de envíos, busca solo en Places: elige el rubro del nomenclador de ARCA y la
/// ciudad según lo que vino rindiendo (leads alcanzables y respuestas) y sigue probando ideas nuevas. Una fila
/// por app. Se edita en Leads → Buscar.
/// </summary>
public class ProspectAutopilot
{
    public string ProductKey { get; set; } = string.Empty;

    public bool Enabled { get; set; }

    /// <summary>Tope de búsquedas por día (cada una trae hasta <see cref="PerQuery"/> fichas pagas de Places).</summary>
    public int DailySearches { get; set; } = 10;
    public int PerQuery { get; set; } = 10;

    /// <summary>Busca hasta tener leads para estos días de envíos de la línea (tope diario × días).</summary>
    public int ReserveDays { get; set; } = 5;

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
    /// <summary>Qué hizo o por qué no buscó en la última pasada ("reserva llena", "tope del día"...).</summary>
    public string? LastNote { get; set; }

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
