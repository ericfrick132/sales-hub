using Microsoft.EntityFrameworkCore;
using SalesHub.Core.Abstractions;
using SalesHub.Core.Domain.Entities;
using SalesHub.Core.Domain.Enums;
using SalesHub.Infrastructure.Persistence;

namespace SalesHub.Infrastructure.Services;

/// <summary>
/// Lógica única de ingest de leads, extraída del LeadImportWorker para que el pull (reengage)
/// y el push (Hub: anuncios / OTP-setup) creen leads exactamente igual.
/// </summary>
public class LeadIngestService : ILeadIngestService
{
    private readonly ApplicationDbContext _db;
    private readonly ILeadAssigner _assigner;
    private readonly IMessageRenderer _renderer;
    private readonly OnboardingService _onboarding;

    public LeadIngestService(ApplicationDbContext db, ILeadAssigner assigner, IMessageRenderer renderer, OnboardingService onboarding)
    {
        _db = db; _assigner = assigner; _renderer = renderer; _onboarding = onboarding;
    }

    public async Task<LeadIngestResult> IngestAsync(LeadIngestRequest req, CancellationToken ct = default)
    {
        var product = await _db.Products.FirstOrDefaultAsync(p => p.ProductKey == req.ProductKey, ct);
        if (product is null) return new LeadIngestResult(LeadIngestOutcome.NoProduct, null);

        var phone = CleanPhone(req.Phone);
        if (phone is null) return new LeadIngestResult(LeadIngestOutcome.NoPhone, null);

        // Dedup por (producto, teléfono) con el mismo criterio que el ruteo de los chats: últimos 8
        // dígitos. Antes era por igualdad exacta y el mismo número en otro formato se duplicaba: la
        // app empuja "1139536759" y el lead ya estaba como "5491139536759" porque había escrito a la
        // línea. Quedaban dos chats y lo que se le mandaba por uno contestaba por el otro (30/11/2026).
        var suffix = phone[^8..];
        var existingId = await _db.Leads
            .Where(x => x.ProductKey == req.ProductKey && x.WhatsappPhone != null
                && x.WhatsappPhone
                    .Replace(" ", "").Replace("-", "").Replace("+", "")
                    .Replace("(", "").Replace(")", "").Replace(".", "")
                    .EndsWith(suffix))
            .OrderByDescending(x => x.WhatsappPhone == phone)
            .ThenByDescending(x => x.CreatedAt)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(ct);
        if (existingId is not null)
            return new LeadIngestResult(LeadIngestOutcome.Duplicate, existingId);

        var lead = new Lead
        {
            Id = Guid.NewGuid(),
            ProductKey = req.ProductKey,
            Source = req.Source,
            ExternalId = req.ExternalId,
            Name = string.IsNullOrWhiteSpace(req.Name) ? (req.BusinessName ?? "Lead") : req.Name!,
            WhatsappPhone = phone,
            Status = LeadStatus.New,
            DemoScheduledAt = req.DemoScheduledAt,
            BotMutedAt = req.Silent ? DateTimeOffset.UtcNow : null,
        };
        _db.Leads.Add(lead);

        var sellerId = await _assigner.PickForLeadAsync(req.ProductKey, null, null, ct);
        // Transporte gestionado por la app: el assigner sólo devuelve vendedores con instancia
        // CONECTADA en sales-hub. Para productos relay no hace falta (manda la app), así que
        // caemos a cualquier vendedor activo que maneje el producto, sólo para tracking/CRM.
        if (sellerId is null && product.AppManagedTransport && !product.Exclusive)
        {
            var actives = await _db.Sellers.Where(s => s.IsActive).ToListAsync(ct);
            var match = actives.FirstOrDefault(s =>
                s.VerticalsWhitelist == null || s.VerticalsWhitelist.Count == 0
                || s.VerticalsWhitelist.Contains(req.ProductKey));
            sellerId = match?.Id;
        }
        // Último fallback: el DUEÑO de la app por whitelist, conectado o no (mismas reglas
        // que "Reasignar todo"). Sin esto, los leads de productos cuyo dueño está
        // desconectado (o sin whitelistear en nadie conectado) quedaban New/sin asignar
        // PARA SIEMPRE — el retry del pool solo mira productos con vendedor conectado.
        // Queda Assigned sin encolar; cuando el dueño conecta, el rebalanceo lo encola.
        sellerId ??= await _assigner.PickOwnerAsync(req.ProductKey, ct);
        if (sellerId is not null)
        {
            var seller = await _db.Sellers.Include(s => s.EvolutionInstance)
                .FirstOrDefaultAsync(s => s.Id == sellerId, ct);
            if (seller is not null)
            {
                lead.SellerId = seller.Id;
                lead.AssignedAt = DateTimeOffset.UtcNow;
                lead.Status = LeadStatus.Assigned;
                lead.RenderedMessage = _renderer.Render(lead, product, seller);
                // Relay: encolamos el opener aunque el vendedor no tenga instancia conectada en
                // sales-hub (la app provee el transporte). No-relay: solo con línea CONECTADA —
                // el fallback por dueño puede asignar a un vendedor offline; ese lead queda
                // Assigned y el rebalanceo lo encola cuando el dueño conecta.
                var canQueue = !req.Silent && lead.RenderedMessage is not null
                    && (seller.EvolutionInstance is { Status: InstanceStatus.Connected } || product.AppManagedTransport);
                if (canQueue)
                {
                    var instanceName = seller.EvolutionInstance?.InstanceName ?? string.Empty;

                    // Meta Lead Ads = ya completaron un formulario (nos conocen). NO les mandamos el
                    // drip de venta con nota de voz: arrancamos DERECHO el onboarding (intro + 1ª
                    // pregunta) como primer mensaje. El resto del alta lo sigue el loop reply-driven
                    // (fedToClose ya lo habilita). Si no aplica (flag/config), cae al drip normal.
                    var startedOnboarding = await _onboarding.TryKickoffAsync(
                        lead, product, seller, phone, instanceName, _renderer, ct);

                    if (!startedOnboarding)
                    {
                        OutboxEnqueueHelper.EnqueueLeadMessages(
                            _db, _renderer, lead, product, seller, phone, instanceName);
                    }
                    lead.Status = LeadStatus.Queued;
                    lead.QueuedAt = DateTimeOffset.UtcNow;
                }
            }
        }

        await _db.SaveChangesAsync(ct);
        return new LeadIngestResult(LeadIngestOutcome.Created, lead.Id);
    }

    private static string? CleanPhone(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var digits = new string(raw.Where(char.IsDigit).ToArray());
        return digits.Length >= 8 ? digits : null;
    }
}
