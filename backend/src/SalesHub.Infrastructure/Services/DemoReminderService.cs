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
///
/// Manda Google Calendar (Eric, 8/12/2026: el lead pidió pasarla de las 15 a las 17, se arregló por
/// WhatsApp y a las 14:50 le llegó "en 10 minutos arrancamos"). Antes de cada recordatorio se mira el
/// evento: si Mateo o Eric lo movieron, la demo pasa al horario nuevo y los recordatorios salen para ese;
/// si lo borraron o Mateo rechazó la invitación, no sale nada. Cada 10 minutos se repasan además todas las
/// demos que vienen, para seguir también las que se adelantan o se mueven después de su horario viejo.
/// </summary>
public class DemoReminderService
{
    public enum Kind { Hour, TenMinutes }

    /// <summary>El de 1 hora sale entre 60 y 20 minutos antes; el de 10 minutos, entre 10 y 1 minuto antes.</summary>
    public static readonly TimeSpan HourFrom = TimeSpan.FromMinutes(60), HourUntil = TimeSpan.FromMinutes(20);
    public static readonly TimeSpan TenFrom = TimeSpan.FromMinutes(10), TenUntil = TimeSpan.FromMinutes(1);

    /// <summary>Cada cuánto se repasan contra Google Calendar todas las demos que vienen.</summary>
    public static readonly TimeSpan SyncEvery = TimeSpan.FromMinutes(10);
    private static DateTimeOffset _nextSync;

    private readonly ApplicationDbContext _db;
    private readonly ConversationService _conversations;
    private readonly GoogleCalendarClient _calendar;
    private readonly IAdminAlerter _alerter;
    private readonly ILogger<DemoReminderService> _log;

    public DemoReminderService(ApplicationDbContext db, ConversationService conversations, GoogleCalendarClient calendar,
        IAdminAlerter alerter, ILogger<DemoReminderService> log)
    {
        _db = db; _conversations = conversations; _calendar = calendar; _alerter = alerter; _log = log;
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
        if (now >= _nextSync)
        {
            _nextSync = now + SyncEvery;
            await SyncUpcomingAsync(now, ct);
        }
        var from = now + TenUntil;
        var until = now + HourFrom;
        var candidates = await _db.Leads.AsNoTracking()
            .Where(l => l.DemoScheduledAt != null && l.DemoScheduledAt > from && l.DemoScheduledAt <= until
                        && l.ProductKey != DemoScheduling.Agency // saldría por la línea de GymHero: ahí avisa Google Calendar
                        && l.DemoMeetUrl != null && l.WhatsappPhone != null && l.WhatsappPhone != ""
                        && l.Status != LeadStatus.Lost && l.Status != LeadStatus.Blocked && l.Status != LeadStatus.NoWhatsApp)
            .Select(l => new { l.Id, l.Name, l.Source, l.ProductKey, l.WhatsappPhone, l.SellerId,
                Slot = l.DemoScheduledAt!.Value, l.DemoReminder1hFor, l.DemoReminder10mFor, l.DemoEventId, l.DemoMeetUrl })
            .ToListAsync(ct);

        var sent = 0;
        foreach (var c in candidates)
        {
            if (Due(c.Slot, now, c.DemoReminder1hFor, c.DemoReminder10mFor) is not { } kind) continue;
            var label = kind == Kind.Hour ? "de 1 hora" : "de 10 minutos";

            // Sigue en pie en Google Calendar? Si la movieron o la cancelaron, este recordatorio no sale.
            var ev = await _calendar.CheckDemoEventAsync(c.DemoEventId, c.DemoMeetUrl, ct);
            if (ev.State != GoogleCalendarClient.DemoEventState.Error
                && !await FollowCalendarAsync(c.Id, c.Slot, c.DemoEventId, c.DemoMeetUrl, ev, ct)) continue;

            // Se marca antes de mandar y solo si nadie lo marcó (dos ticks o dos instancias no lo duplican).
            var q = _db.Leads.Where(l => l.Id == c.Id && l.DemoScheduledAt == c.Slot);
            var claimed = kind == Kind.Hour
                ? await q.Where(l => l.DemoReminder1hFor == null || l.DemoReminder1hFor != c.Slot)
                    .ExecuteUpdateAsync(u => u.SetProperty(l => l.DemoReminder1hFor, c.Slot), ct)
                : await q.Where(l => l.DemoReminder10mFor == null || l.DemoReminder10mFor != c.Slot)
                    .ExecuteUpdateAsync(u => u.SetProperty(l => l.DemoReminder10mFor, c.Slot), ct);
            if (claimed == 0) continue;

            if (ev.State == GoogleCalendarClient.DemoEventState.Error)
            {
                // No se sabe si la demo sigue en ese horario: mejor no escribirle que escribirle mal.
                _log.LogWarning("Recordatorio de demo {Kind} a {Lead} no salio: no pude ver el evento ({Why})", kind, c.Id, ev.Why);
                await _alerter.AlertAsync(
                    $"⚠️ No salio el recordatorio {label} de la demo de {c.Name} (+{c.WhatsappPhone}, {c.ProductKey}, " +
                    $"{DemoScheduling.SayAbsolute(c.Slot)}): no pude ver en Google Calendar si sigue en pie ({ev.Why}). " +
                    "Si sigue, escribile a mano.", ct);
                continue;
            }

            // Nombre de la persona: el del bot (el lead del bot se llama como el negocio) o el del formulario.
            var contact = await _db.LeadOnboardings.AsNoTracking().Where(o => o.LeadId == c.Id)
                .Select(o => o.ContactName).FirstOrDefaultAsync(ct);
            var first = MessageRenderer.FirstName(contact);
            if (first.Length == 0 && c.Source == LeadSource.LandingForm) first = MessageRenderer.FirstName(c.Name);

            var text = Text(kind, first, c.Slot, now, c.ProductKey);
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

    /// <summary>
    /// Repasa contra Google Calendar las demos con Meet desde hace 12 horas hasta dentro de 60 días: así se
    /// siguen también las que se adelantan, o las que se mueven cuando su horario viejo ya pasó (antes de
    /// cada recordatorio se vuelve a mirar igual). Si Google falla, queda para el próximo repaso.
    /// </summary>
    private async Task SyncUpcomingAsync(DateTimeOffset now, CancellationToken ct)
    {
        var from = now.AddHours(-12);
        var until = now.AddDays(60);
        var demos = await _db.Leads.AsNoTracking()
            .Where(l => l.DemoScheduledAt != null && l.DemoScheduledAt > from && l.DemoScheduledAt < until && l.DemoMeetUrl != null
                        && l.Status != LeadStatus.Lost && l.Status != LeadStatus.Blocked && l.Status != LeadStatus.NoWhatsApp)
            .Select(l => new { l.Id, Slot = l.DemoScheduledAt!.Value, l.DemoEventId, l.DemoMeetUrl })
            .ToListAsync(ct);
        foreach (var d in demos)
        {
            var ev = await _calendar.CheckDemoEventAsync(d.DemoEventId, d.DemoMeetUrl, ct);
            if (ev.State == GoogleCalendarClient.DemoEventState.Error)
            {
                _log.LogWarning("Repaso de demos: no pude ver el evento de {Lead} ({Why})", d.Id, ev.Why);
                continue;
            }
            await FollowCalendarAsync(d.Id, d.Slot, d.DemoEventId, d.DemoMeetUrl, ev, ct);
        }
    }

    /// <summary>
    /// Pasa a la base lo que dice Google Calendar (Found o Gone). True = la demo sigue en ese horario y el
    /// recordatorio puede salir. Movida: queda el horario nuevo (los recordatorios salen para ese). Cancelada:
    /// los dos recordatorios de ese horario quedan como hechos, sin mandarse. Las dos quedan en las notas del lead.
    /// </summary>
    private async Task<bool> FollowCalendarAsync(Guid leadId, DateTimeOffset slot, string? eventId, string? meetUrl,
        GoogleCalendarClient.DemoEvent ev, CancellationToken ct)
    {
        var q = _db.Leads.Where(l => l.Id == leadId && l.DemoScheduledAt == slot);
        if (ev.State == GoogleCalendarClient.DemoEventState.Gone)
        {
            var note = $"Demo {DemoScheduling.SayAbsolute(slot)} cancelada en Google Calendar ({ev.Why}): no se le mandan los recordatorios.";
            var done = await q.Where(l => l.DemoReminder1hFor == null || l.DemoReminder1hFor != slot
                                          || l.DemoReminder10mFor == null || l.DemoReminder10mFor != slot)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(l => l.DemoReminder1hFor, slot)
                    .SetProperty(l => l.DemoReminder10mFor, slot)
                    .SetProperty(l => l.Notes, l => l.Notes == null || l.Notes == "" ? note : l.Notes + "\n" + note), ct);
            if (done > 0) _log.LogInformation("Demo de {Lead} ({Slot}) cancelada en Google Calendar: {Why}. Sin recordatorios", leadId, slot, ev.Why);
            return false;
        }

        if (ev.Start is { } start && start != slot)
        {
            var note = $"Demo movida en Google Calendar: {DemoScheduling.SayAbsolute(slot)} -> {DemoScheduling.SayAbsolute(start)}. " +
                       "Los recordatorios salen para el horario nuevo.";
            var newMeet = ev.MeetUrl ?? meetUrl;
            var moved = await q.ExecuteUpdateAsync(u => u
                .SetProperty(l => l.DemoScheduledAt, start)
                .SetProperty(l => l.DemoEventId, ev.Id ?? eventId)
                .SetProperty(l => l.DemoMeetUrl, newMeet)
                .SetProperty(l => l.Notes, l => l.Notes == null || l.Notes == "" ? note : l.Notes + "\n" + note), ct);
            if (moved > 0) _log.LogInformation("Demo de {Lead} movida en Google Calendar: {Old} -> {New}", leadId, slot, start);
            return false;
        }

        if (ev.Id is not null && ev.Id != eventId)
            await q.ExecuteUpdateAsync(u => u.SetProperty(l => l.DemoEventId, ev.Id), ct);
        return true;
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
