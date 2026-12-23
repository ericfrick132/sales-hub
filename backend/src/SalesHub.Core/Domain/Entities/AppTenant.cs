namespace SalesHub.Core.Domain.Entities;

/// <summary>
/// Último estado conocido de un tenant (cliente) de una de nuestras apps, tal como lo
/// reporta la app en GET {app}/api/hub/tenant-metrics. Lo upsertea TenantMetricsWorker.
/// De acá salen MRR, pagos, trials, altas, bajas y churn del Dashboard (tab Negocio).
/// </summary>
public class AppTenant
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>App (gymhero, turnospro, …).</summary>
    public string ProductKey { get; set; } = string.Empty;

    /// <summary>Id del tenant en la app.</summary>
    public string ExternalId { get; set; } = string.Empty;

    public string? Name { get; set; }

    /// <summary>"trial" | "trial_expired" | "free" | "active" | "past_due" | "cancelled". "free" = plan Gratis: no es pago, ni trial, ni baja.</summary>
    public string Status { get; set; } = string.Empty;

    public string? Plan { get; set; }

    /// <summary>Lo que paga por mes (normalizado si paga trimestral/anual), en <see cref="Currency"/>.</summary>
    public decimal MonthlyAmount { get; set; }

    /// <summary>"ARS" | "USD".</summary>
    public string Currency { get; set; } = "ARS";

    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? FirstPaidAt { get; set; }
    public DateTimeOffset? CancelledAt { get; set; }

    /// <summary>Todo lo que pagó hasta hoy, en <see cref="Currency"/>.</summary>
    public decimal TotalPaid { get; set; }

    /// <summary>Últimos 8 dígitos de sus teléfonos, separados por coma: con eso se lo cruza con su lead.</summary>
    public string? Phones { get; set; }
    public string? Email { get; set; }

    /// <summary>
    /// Teléfono completo del dueño (o del admin), tal como lo cargó en la app: con esto se le escribe en las
    /// campañas a los que probaron y no pagan (Marketing → Campaña). Solo lo mandan las apps que lo reportan.
    /// </summary>
    public string? ContactPhone { get; set; }
    /// <summary>Nombre del dueño, para el saludo ("hola juan").</summary>
    public string? ContactName { get; set; }
    /// <summary>País de la cuenta (AR, CL, UY…), para leer el teléfono.</summary>
    public string? Country { get; set; }

    /// <summary>Anuncio de Meta que la app guardó en el alta (suele faltar: por eso el cruce con el lead).</summary>
    public string? AdId { get; set; }

    /// <summary>
    /// Por dónde se abrió la cuenta: "web" | "app" | "bot" | "manual". null = la app no lo reporta. Las de la web ya
    /// las avisa la app a Meta (CompleteRegistration): por eso hace falta saberlo antes de avisarlas de nuevo.
    /// </summary>
    public string? SignupVia { get; set; }

    /// <summary>Su contacto en sales-hub (ver <c>TenantLeadLinker</c>): de ahí sale de qué anuncio vino.</summary>
    public Guid? LeadId { get; set; }
    /// <summary>Cómo se lo reconoció: "tel" / "mail".</summary>
    public string? LeadMatch { get; set; }

    /// <summary>Última vez que la app lo reportó.</summary>
    public DateTimeOffset LastSeenAt { get; set; } = DateTimeOffset.UtcNow;
}
