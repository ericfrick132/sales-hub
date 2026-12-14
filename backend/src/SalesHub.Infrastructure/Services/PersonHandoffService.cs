using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SalesHub.Core.Abstractions;
using SalesHub.Core.Domain.Entities;
using SalesHub.Core.Domain.Enums;
using SalesHub.Infrastructure.Persistence;

namespace SalesHub.Infrastructure.Services;

/// <summary>
/// Pase de un lead a una persona (Mateo) que sigue la charla en la MISMA línea: el bot se calla en
/// esa charla, el lead queda etiquetado y con nota, y a la persona le llega un aviso corto a su WhatsApp
/// personal desde esa línea (la que acaba de recibir el mensaje, así que está viva). Las respuestas
/// salen siempre por la línea donde vive la charla, no por la del dueño del lead.
/// Lo usan el bot de pre-calificación (onboarding) y el remarketing cuando el lead contesta.
/// No guarda: lo persiste quien llama.
/// </summary>
public class PersonHandoffService
{
    public const string Tag = "para-mateo";

    private readonly ApplicationDbContext _db;
    private readonly SellerLineSender _lineSender;
    private readonly IAdminAlerter _alerter;
    private readonly ILogger<PersonHandoffService> _log;

    public PersonHandoffService(ApplicationDbContext db, SellerLineSender lineSender, IAdminAlerter alerter,
        ILogger<PersonHandoffService> log)
    {
        _db = db; _lineSender = lineSender; _alerter = alerter; _log = log;
    }

    /// <param name="personId">A quién se pasa (vendedor con su WhatsApp cargado). null = aviso al maestro.</param>
    /// <param name="reason">Por qué se pasa ahora ("respondió 2 preguntas", "contestó al remarketing").</param>
    /// <param name="latestInbound">El mensaje que disparó el pase, si todavía no está guardado.</param>
    /// <param name="context">Algo más para el resumen (ej. qué le habíamos escrito en el remarketing).</param>
    /// <param name="mute">false = solo avisa (guion closer): el bot sigue en la charla y con los seguimientos.</param>
    /// <param name="quote">
    /// Lo que dijo el lead, para que el aviso lo traiga (outbound, 14/12/2026): sin esto el que pide precio y el
    /// que saluda llegan con el mismo texto. null = aviso corto de siempre.
    /// </param>
    public async Task HandoffAsync(Lead lead, Guid? personId, string reason, string? latestInbound, string? context,
        CancellationToken ct, bool mute = true, string? quote = null)
    {
        var now = DateTimeOffset.UtcNow;
        if (mute) lead.BotMutedAt ??= now;
        if (!lead.Tags.Contains(Tag, StringComparer.OrdinalIgnoreCase))
            lead.Tags = lead.Tags.Append(Tag).ToList();   // lista nueva: el change tracker no ve los Add in-place
        if (lead.Status is LeadStatus.New or LeadStatus.Assigned or LeadStatus.Queued or LeadStatus.Sent or LeadStatus.Replied)
            lead.Status = LeadStatus.Interested;
        lead.UpdatedAt = now;

        var person = personId is null ? null : await _db.Sellers.AsNoTracking().Where(s => s.Id == personId)
            .Select(s => new { s.DisplayName, s.WhatsappPhone }).FirstOrDefaultAsync(ct);
        _db.LeadNotes.Add(new LeadNote
        {
            Id = Guid.NewGuid(),
            LeadId = lead.Id,
            Kind = LeadNoteKind.System,
            Text = $"Pasado a {person?.DisplayName ?? "una persona"} ({reason}).",
            CreatedAt = now,
        });

        var summary = await BuildSummaryAsync(lead, reason, latestInbound, context, ct);
        if (!string.IsNullOrWhiteSpace(quote)) summary += $"\ndijo: \"{CopyStyle.Clean(quote)}\"";

        // El aviso sale por la línea donde vive la charla (la de la app), que es la que está conectada.
        // Si la charla vive en un DM de Instagram, esa "línea" solo le escribe al lead: el aviso va
        // por una línea de WhatsApp de la app o del vendedor.
        var line = await _lineSender.ResolveForLeadAsync(lead, ct);
        if (line is { IsInstagram: true }) line = await _lineSender.ResolveNoticeLineAsync(lead, ct);
        var sent = false;
        if (!string.IsNullOrWhiteSpace(person?.WhatsappPhone) && line is not null)
        {
            try { sent = await _lineSender.SendToLeadAsync(line, person.WhatsappPhone!, summary, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "Pase: falló el aviso por la línea del lead"); }
        }
        if (!sent)
        {
            // Sin número cargado o sin línea: al número maestro, así no se pierde.
            _log.LogWarning("Pase: no pude avisar a {Person} por su WhatsApp, va al maestro (lead {Lead})", person?.DisplayName, lead.Id);
            await _alerter.AlertAsync(summary, ct);
        }
        else if (line is not null)
        {
            // Copia SIEMPRE al maestro (Eric, pedido 2026-10-12), por la misma línea de la app: la instancia
            // de alertas puede estar caída y esta acaba de mandar el aviso, así que está viva.
            var master = WhatsAppNumber(await _db.InspirationSettings.AsNoTracking().Select(x => x.MasterPhone).FirstOrDefaultAsync(ct));
            if (master is not null && master != WhatsAppNumber(person?.WhatsappPhone))
            {
                try { await _lineSender.SendToLeadAsync(line, master, $"copia (le llego a {person?.DisplayName}): {summary}", ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning(ex, "Pase: falló la copia al maestro"); }
            }
        }
        _log.LogInformation("Lead {Lead} pasado a {Person} ({Reason})", lead.Id, person?.DisplayName, reason);
    }

    /// <summary>
    /// Número para WhatsApp: sólo dígitos y, si es un celular argentino cargado sin el 9 (54 11 xxxx xxxx),
    /// con el 9 (54 9 11 …), que es como existe en WhatsApp.
    /// </summary>
    public static string? WhatsAppNumber(string? raw)
    {
        var d = new string((raw ?? "").Where(char.IsDigit).ToArray());
        if (d.Length == 0) return null;
        if (d.StartsWith("54") && !d.StartsWith("549") && d.Length == 12) d = "549" + d[2..];
        return d;
    }

    /// <summary>
    /// El aviso que le llega a la persona (sin mandar nada; lo usa también el simulador). Corto a
    /// propósito: el chat se lee rápido en el WhatsApp Web de la línea, no hace falta resumirlo;
    /// solo tiene que saber QUÉ chat y en QUÉ línea abrirlo.
    /// </summary>
    public async Task<string> BuildSummaryAsync(Lead lead, string reason, string? latestInbound, string? context, CancellationToken ct)
    {
        var app = await _db.Products.AsNoTracking().Where(p => p.ProductKey == lead.ProductKey)
            .Select(p => p.DisplayName).FirstOrDefaultAsync(ct) ?? lead.ProductKey;
        var line = await _lineSender.ResolveForLeadAsync(lead, ct);
        if (line is { IsInstagram: true })
        {
            var handle = string.IsNullOrWhiteSpace(lead.InstagramHandle) ? "" : $" (@{lead.InstagramHandle.TrimStart('@')})";
            return $"{app}: {lead.Name}{handle} necesita atencion ({reason}).\n" +
                   $"escribio por DM al instagram de {app}: abrilo ahi, el bot ya no le contesta.";
        }
        var linePhone = line?.InstanceName is null ? null : await _db.EvolutionInstances.AsNoTracking()
            .Where(i => i.InstanceName == line.InstanceName).Select(i => i.ConnectedPhoneNumber).FirstOrDefaultAsync(ct);
        var phone = string.IsNullOrWhiteSpace(lead.WhatsappPhone) ? "" : $" ({lead.WhatsappPhone})";
        return $"{app}: {lead.Name}{phone} necesita atencion ({reason}).\n" +
               $"abrilo en la linea de {app}" + (string.IsNullOrWhiteSpace(linePhone) ? "" : $" (+{linePhone})") +
               ", el bot ya no le contesta.";
    }
}
