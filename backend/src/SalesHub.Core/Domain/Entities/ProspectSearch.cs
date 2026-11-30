namespace SalesHub.Core.Domain.Entities;

/// <summary>
/// Una búsqueda en Google Places para el outbound (un término en una zona): la de Leads → Buscar o la del piloto
/// automático. Es la memoria del piloto: qué rubro y qué ciudad ya se buscaron, cuánto rindió cada uno, y así no
/// repite y le da más búsquedas a lo que trae leads que contestan.
/// </summary>
public class ProspectSearch
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ProductKey { get; set; } = string.Empty;

    /// <summary>Código ARCA buscado (EFCloud) o null si fue un rubro propio de la app.</summary>
    public string? ArcaCode { get; set; }
    /// <summary>Rubro propio de la app (ProspectScorer.Rubros) cuando no fue por código ARCA.</summary>
    public string? RubroKey { get; set; }

    /// <summary>Zona o ciudad (ProspectScorer.Zones / Cities).</summary>
    public string ZoneKey { get; set; } = string.Empty;
    /// <summary>Lo que se escribió en Maps.</summary>
    public string Term { get; set; } = string.Empty;
    public int PerQuery { get; set; }

    /// <summary>Resultados de Places (cada uno es una ficha de detalle paga).</summary>
    public int Found { get; set; }
    public int Created { get; set; }
    public int Duplicates { get; set; }
    public int Discarded { get; set; }

    /// <summary>La lanzó el piloto automático (si no, alguien desde Leads → Buscar).</summary>
    public bool Auto { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
