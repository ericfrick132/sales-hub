namespace SalesHub.Core.Domain.Entities;

/// <summary>
/// Anotado en la lista de espera de un producto que todavía no abrió (Rootia). No es un lead:
/// no tiene vendedor, cadencia ni bot, así que nadie le escribe solo. Cuando el producto abre,
/// la lista se trabaja a mano.
/// </summary>
public class WaitlistSignup
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string ProductKey { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Business { get; set; }

    /// <summary>Solo dígitos, normalizado como los leads (AR estricto; otro país, tal cual).</summary>
    public string Phone { get; set; } = string.Empty;
    public string? Email { get; set; }

    /// <summary>Página desde la que se anotó.</summary>
    public string? Page { get; set; }

    /// <summary>Pedido tal como llegó (sin el honeypot), por si después hace falta algún dato más.</summary>
    public string? RawJson { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Última vez que el mismo número volvió a anotarse.</summary>
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
