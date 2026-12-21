using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SalesHub.Core.Domain.Entities;
using SalesHub.Infrastructure.Persistence;

namespace SalesHub.Infrastructure.Services;

/// <summary>
/// Ritmo de cada número de WhatsApp, sumando todo lo que le escribe por primera vez a alguien desde esa línea: la línea
/// outbound (<see cref="Outbound.OutboundService"/>) y las campañas (<see cref="VideoCampaignService"/>). Antes cada uno
/// contaba solo lo suyo y la misma línea podía abrir 10 charlas del outbound y otras 10 de una campaña el mismo día, con
/// mensajes pegados. Regla de Eric (24/11/2026: "son 10 por día por cuenta"; 21/12/2026: "recordá el pacing para que no
/// nos baneen"): un tope de primeros contactos por día por línea y un espacio mínimo entre uno y otro.
/// </summary>
public static class LinePacing
{
    /// <summary>Tope por día de una línea sin tope propio de outbound. Config: Lines:DailyFirstContactCap.</summary>
    public const int DefaultDailyCap = 10;

    /// <summary>Espacio mínimo entre dos primeros contactos de la misma línea, vengan de donde vengan. Config: Lines:MinGapMinutes.</summary>
    public const int DefaultMinGapMinutes = 20;

    /// <summary>Tope del día de la línea: el del outbound si lo tiene; si no, el general.</summary>
    public static int DailyCap(EvolutionInstance? line, IConfiguration config) =>
        line is { OutboundCap: > 0 } ? line.OutboundCap : config.GetValue("Lines:DailyFirstContactCap", DefaultDailyCap);

    public static TimeSpan MinGap(IConfiguration config) =>
        TimeSpan.FromMinutes(Math.Max(1, config.GetValue("Lines:MinGapMinutes", DefaultMinGapMinutes)));

    /// <summary>Primeros contactos de HOY (día de Argentina) desde la línea: outbound + campañas.</summary>
    public static async Task<int> FirstContactsTodayAsync(ApplicationDbContext db, string instanceName, CancellationToken ct)
    {
        var dayStart = LeadEntryService.ArDayStartUtc(LeadEntryService.TodayAr());
        var outbound = await db.OutboundContacts.CountAsync(c => c.InstanceName == instanceName && c.CreatedAt >= dayStart, ct);
        var campaigns = await db.VideoCampaignRecipients.CountAsync(r => r.Campaign!.InstanceName == instanceName && r.SentAt >= dayStart, ct);
        return outbound + campaigns;
    }

    /// <summary>Último primer contacto de la línea, del outbound o de una campaña.</summary>
    public static async Task<DateTimeOffset?> LastFirstContactAsync(ApplicationDbContext db, string instanceName, CancellationToken ct)
    {
        var outbound = await db.OutboundContacts.Where(c => c.InstanceName == instanceName).MaxAsync(c => (DateTimeOffset?)c.CreatedAt, ct);
        var campaign = await db.VideoCampaigns.Where(c => c.InstanceName == instanceName).MaxAsync(c => c.LastSentAt, ct);
        return outbound > campaign || campaign is null ? outbound : campaign;
    }
}
