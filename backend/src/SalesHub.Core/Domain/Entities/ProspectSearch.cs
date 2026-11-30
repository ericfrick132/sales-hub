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

    public const string SourcePlaces = "places";
    public const string SourceExtension = "extension";
    /// <summary>places = Google Places API (paga, la hace el servidor); extension = la extensión de Chrome de la Mac
    /// lee Google Maps (gratis).</summary>
    public string Source { get; set; } = SourcePlaces;

    public const string StatusDone = "done";
    public const string StatusPending = "pending";
    public const string StatusFailed = "failed";
    /// <summary>done / pending (la extensión la está haciendo) / failed (captcha, no volvió): las fallidas se pueden repetir.</summary>
    public string Status { get; set; } = StatusDone;

    /// <summary>Lo que se buscó en Maps completo ("taller mecánico en Rosario, Santa Fe, Argentina").</summary>
    public string? Query { get; set; }
    /// <summary>Por qué falló, o qué cuenta de la extensión la hizo.</summary>
    public string? Note { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
