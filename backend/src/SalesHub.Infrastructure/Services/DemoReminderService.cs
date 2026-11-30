using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SalesHub.Core.Abstractions;
using SalesHub.Core.Domain.Entities;
using SalesHub.Core.Domain.Enums;
using SalesHub.Infrastructure.Persistence;

namespace SalesHub.Infrastructure.Services;

/// <summary>
/// Recordatorios por WhatsApp antes de la demo (Eric, 30/11/2026: "escribirle 1 hora antes de la meet y
/// luego 10 minutos antes"). Solo para demos con Meet (<see cref="Core.Domain.Entities.Lead.DemoMeetUrl"/>).
/// El link NO va por WhatsApp (ban de links de julio): los dos lo mandan a la invitación del mail y le dicen
/// que si no la tiene avise y se lo pasamos (Eric, 30/11/2026).
///
/// Salen por la línea donde vive la charla, igual que una respuesta escrita a mano en el chat (sin la cola
/// humanizada: un recordatorio que sale tarde no sirve). Cada uno se marca con el horario de la demo antes
/// de mandarlo (update atómico), así no sale dos veces; si la demo se mueve, vuelven a salir.
/// </summary>
public class DemoReminderService
{
    public enum Kind { Hour, TenMinutes }

    /// <summary>El de 1 hora sale entre 60 y 20 minutos antes; el de 10 minutos, entre 10 y 1 minuto antes.</summary>
    public static readonly TimeSpan HourFrom = TimeSpan.FromMinutes(60), HourUntil = TimeSpan.FromMinutes(20);
    public static readonly TimeSpan TenFrom = TimeSpan.FromMinutes(10), TenUntil = TimeSpan.FromMinutes(1);

    private readonly ApplicationDbContext _db;
    private readonly ConversationService _conversations;
    private readonly IAdminAlerter _alerter;
    private readonly ILogger<DemoReminderService> _log;

    public DemoReminderService(ApplicationDbContext db, ConversationService conversations, IAdminAlerter alerter,
        ILogger<DemoReminderService> log)
    {
        _db = db; _conversations = conversations; _alerter = alerter; _log = log;
    }

    /// <summary>Qué recordatorio toca ahora para esa demo, o null.</summary>
    public static Kind? Due(DateTimeOffset slot, DateTimeOffset now, DateTimeOffset? hourSentFor, DateTimeOffset? tenSentFor)
    {
        var left = slot - now;
        if (left <= TenFrom && left > TenUntil && tenSentFor != slot) return Kind.TenMinutes;
        if (left <= HourFrom && left > HourUntil && hourSentFor != slot) return Kind.Hour;
        return null;
    }

    /// <summary>El texto (sin tildes, emojis ni signos de apertura: regla del copy de WhatsApp).</summary>
    public static string Text(Kind kind, string? firstName, DateTimeOffset slot, DateTimeOffset now, string productKey)
    {
        var name = Plain(firstName);
        var app = DemoScheduling.AppName(productKey);
        if (kind == Kind.Hour)
            return $"hola{(name.Length == 0 ? "" : " " + name)}! te recuerdo que hoy a las {DemoScheduling.SayHour(slot)} " +
                   $"tenemos la videollamada para ver {app}. el link esta en la invitacion que te llego al mail, " +
                   "si no la tenes avisame y te lo paso";
        var minutes = Math.Clamp((int)Math.Ceiling((slot - now).TotalMinutes), 2, 10);
        return $"{(name.Length == 0 ? "hola" : name)}, en {minutes} minutos arrancamos. entra con el link de la invitacion " +
               "que te llego al mail, si no lo tenes avisame y te lo paso";
    }

    /// <summary>Manda los recordatorios que tocan ahora. Devuelve cuántos salieron.</summary>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var from = now + TenUntil;
        var until = now + HourFrom;
        var candidates = await _db.Leads.AsNoTracking()
            .Where(l => l.DemoScheduledAt != null && l.DemoScheduledAt > from && l.DemoScheduledAt <= until
                        && l.DemoMeetUrl != null && l.WhatsappPhone != null && l.WhatsappPhone != ""
                        && l.Status != LeadStatus.Lost && l.Status != LeadStatus.Blocked && l.Status != LeadStatus.NoWhatsApp)
            .Select(l => new { l.Id, l.Name, l.Source, l.ProductKey, l.WhatsappPhone, l.SellerId,
                Slot = l.DemoScheduledAt!.Value, l.DemoReminder1hFor, l.DemoReminder10mFor })
            .ToListAsync(ct);

        var sent = 0;
        foreach (var c in candidates)
        {
            if (Due(c.Slot, now, c.DemoReminder1hFor, c.DemoReminder10mFor) is not { } kind) continue;

            // Se marca antes de mandar y solo si nadie lo marcó (dos ticks o dos instancias no lo duplican).
            var q = _db.Leads.Where(l => l.Id == c.Id && l.DemoScheduledAt == c.Slot);
            var claimed = kind == Kind.Hour
                ? await q.Where(l => l.DemoReminder1hFor == null || l.DemoReminder1hFor != c.Slot)
                    .ExecuteUpdateAsync(u => u.SetProperty(l => l.DemoReminder1hFor, c.Slot), ct)
                : await q.Where(l => l.DemoReminder10mFor == null || l.DemoReminder10mFor != c.Slot)
                    .ExecuteUpdateAsync(u => u.SetProperty(l => l.DemoReminder10mFor, c.Slot), ct);
            if (claimed == 0) continue;

            // Nombre de la persona: el del bot (el lead del bot se llama como el negocio) o el del formulario.
            var contact = await _db.LeadOnboardings.AsNoTracking().Where(o => o.LeadId == c.Id)
                .Select(o => o.ContactName).FirstOrDefaultAsync(ct);
            var first = MessageRenderer.FirstName(contact);
            if (first.Length == 0 && c.Source == LeadSource.LandingForm) first = MessageRenderer.FirstName(c.Name);

            var text = Text(kind, first, c.Slot, now, c.ProductKey);
            var label = kind == Kind.Hour ? "de 1 hora" : "de 10 minutos";
            string? problem = null;
            try
            {
                var msg = await _conversations.SendReplyAsync(c.SellerId ?? Guid.Empty, c.Id, text, ct);
                if (msg is null) problem = "no encontre el lead";
                else if (msg.Status == MessageDeliveryStatus.Failed) problem = $"WhatsApp no lo tomo (linea {msg.EvolutionInstance})";
            }
            catch (InvalidOperationException ex) { problem = ex.Message; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "Recordatorio de demo {Kind} a {Lead}", kind, c.Id);
                problem = ex.Message;
            }

            if (problem is null)
            {
                sent++;
                _log.LogInformation("Recordatorio de demo {Kind} enviado a {Lead} (demo {Slot})", kind, c.Id, c.Slot);
                continue;
            }
            _log.LogWarning("Recordatorio de demo {Kind} a {Lead} no salio: {Problem}", kind, c.Id, problem);
            await _alerter.AlertAsync(
                $"⚠️ No salio el recordatorio {label} de la demo de {c.Name} (+{c.WhatsappPhone}, {c.ProductKey}, " +
                $"{DemoScheduling.SayAbsolute(c.Slot)}): {problem}. Escribile a mano.", ct);
        }
        return sent;
    }

    /// <summary>Sin tildes (la ñ queda).</summary>
    private static string Plain(string? s)
    {
        var sb = new StringBuilder();
        foreach (var ch in (s ?? "").Trim())
        {
            if (ch is 'ñ' or 'Ñ') { sb.Append(ch); continue; }
            foreach (var d in ch.ToString().Normalize(NormalizationForm.FormD))
                if (CharUnicodeInfo.GetUnicodeCategory(d) != UnicodeCategory.NonSpacingMark) sb.Append(d);
        }
        return sb.ToString();
    }
}
