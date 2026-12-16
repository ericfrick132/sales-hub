using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SalesHub.Core.Domain.Entities;
using SalesHub.Infrastructure.Options;
using SalesHub.Infrastructure.Persistence;

namespace SalesHub.Infrastructure.Services;

/// <summary>
/// Agenda de demos sobre Google Calendar (reemplaza a Calendly, cuyo plan gratis no deja reservar por
/// API): lee los ocupados de la cuenta conectada (freeBusy) y crea el evento con Meet invitando al lead,
/// así Google le manda la invitación al mail (los links por WhatsApp están restringidos desde el ban).
/// </summary>
public class GoogleCalendarClient
{
    /// <remarks>meetings.space.settings (3/12/2026): para abrir el Meet de la demo (acceso "abierto"), así
    /// Mateo entra directo sin que Eric lo tenga que admitir. Una cuenta conectada antes de esa fecha no lo
    /// tiene: hay que tocar "Reconectar" en Onboarding de apps.
    /// meetings.space.readonly (16/12/2026): para saber quién entró a cada demo (<see cref="AttendanceAsync"/>). También
    /// pide "Reconectar"; sin ese permiso todo lo demás sigue igual.</remarks>
    public const string Scope = "openid email https://www.googleapis.com/auth/calendar.events https://www.googleapis.com/auth/calendar.freebusy https://www.googleapis.com/auth/meetings.space.settings https://www.googleapis.com/auth/meetings.space.readonly";

    /// <summary>Invitados fijos de toda demo, además del lead (pedido de Eric 30/11: Mateo y Eric en todas las Meet).</summary>
    public static readonly string[] AlwaysInvite = { "mateozanone213@gmail.com", "eric.frick@efcloud.tech" };

    /// <summary>Las llamadas de EFCloud (proyectos a medida) las toma Eric: Mateo no va invitado.</summary>
    public static readonly string[] AgencyInvite = { "eric.frick@efcloud.tech" };

    private readonly HttpClient _http;
    private readonly ApplicationDbContext _db;
    private readonly GoogleOptions _opts;
    private readonly ILogger<GoogleCalendarClient> _log;
    private string? _accessToken;
    private DateTimeOffset _accessTokenExp;

    public GoogleCalendarClient(HttpClient http, ApplicationDbContext db, IOptions<GoogleOptions> opts, ILogger<GoogleCalendarClient> log)
    {
        _http = http;
        _db = db;
        _opts = opts.Value;
        _log = log;
        _http.Timeout = TimeSpan.FromSeconds(20);
    }

    public string RedirectUri => _opts.CalendarRedirectUri;

    public async Task<GoogleCalendarSettings> GetSettingsAsync(CancellationToken ct)
    {
        var s = await _db.GoogleCalendarSettings.FirstOrDefaultAsync(ct);
        if (s is not null) return s;
        s = new GoogleCalendarSettings();
        _db.GoogleCalendarSettings.Add(s);
        await _db.SaveChangesAsync(ct);
        return s;
    }

    /// <summary>Cliente OAuth efectivo: el del .env si está, si no el cargado desde la config.</summary>
    public (string? Id, string? Secret) ClientFor(GoogleCalendarSettings s) =>
        !string.IsNullOrWhiteSpace(_opts.OAuthClientId) && !string.IsNullOrWhiteSpace(_opts.OAuthClientSecret)
            ? (_opts.OAuthClientId, _opts.OAuthClientSecret)
            : (s.ClientId, s.ClientSecret);

    /// <summary>¿Hay cuenta conectada? (sin llamar a Google).</summary>
    public async Task<bool> IsConnectedAsync(CancellationToken ct)
    {
        var s = await _db.GoogleCalendarSettings.AsNoTracking().FirstOrDefaultAsync(ct);
        if (s is null || string.IsNullOrWhiteSpace(s.RefreshToken)) return false;
        var (id, secret) = ClientFor(s);
        return !string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(secret);
    }

    public string BuildAuthUrl(string clientId, string state) =>
        "https://accounts.google.com/o/oauth2/v2/auth" +
        $"?client_id={Uri.EscapeDataString(clientId)}" +
        $"&redirect_uri={Uri.EscapeDataString(RedirectUri)}" +
        "&response_type=code&access_type=offline&prompt=consent&include_granted_scopes=true" +
        $"&scope={Uri.EscapeDataString(Scope)}" +
        $"&state={Uri.EscapeDataString(state)}";

    /// <summary>Cambia el code del callback por los tokens y guarda el refresh token + el mail de la cuenta.</summary>
    public async Task<(bool Ok, string? Error)> ExchangeCodeAsync(GoogleCalendarSettings s, string code, CancellationToken ct)
    {
        var (id, secret) = ClientFor(s);
        var resp = await _http.PostAsync("https://oauth2.googleapis.com/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = code, ["client_id"] = id ?? "", ["client_secret"] = secret ?? "",
            ["redirect_uri"] = RedirectUri, ["grant_type"] = "authorization_code",
        }), ct);
        var raw = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode) return (false, $"{(int)resp.StatusCode}: {raw[..Math.Min(raw.Length, 300)]}");
        using var doc = JsonDocument.Parse(raw);
        var root = doc.RootElement;
        if (!root.TryGetProperty("refresh_token", out var rt) || string.IsNullOrWhiteSpace(rt.GetString()))
            return (false, "Google no devolvió refresh token (sacá el permiso de la app en myaccount.google.com/permissions y conectá de nuevo).");
        s.RefreshToken = rt.GetString();
        s.Email = root.TryGetProperty("id_token", out var idt) ? EmailFromIdToken(idt.GetString()) : null;
        s.PendingState = null;
        s.PendingStateAt = null;
        s.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return (true, null);
    }

    private static string? EmailFromIdToken(string? jwt)
    {
        try
        {
            var part = jwt?.Split('.')[1];
            if (part is null) return null;
            part = part.Replace('-', '+').Replace('_', '/');
            part = part.PadRight(part.Length + (4 - part.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Convert.FromBase64String(part));
            return doc.RootElement.TryGetProperty("email", out var e) ? e.GetString() : null;
        }
        catch { return null; }
    }

    private async Task<string?> AccessTokenAsync(GoogleCalendarSettings s, CancellationToken ct)
    {
        if (_accessToken is not null && _accessTokenExp > DateTimeOffset.UtcNow.AddMinutes(1)) return _accessToken;
        var (id, secret) = ClientFor(s);
        if (string.IsNullOrWhiteSpace(s.RefreshToken) || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(secret)) return null;
        var resp = await _http.PostAsync("https://oauth2.googleapis.com/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["refresh_token"] = s.RefreshToken!, ["client_id"] = id!, ["client_secret"] = secret!, ["grant_type"] = "refresh_token",
        }), ct);
        var raw = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
        {
            _log.LogWarning("Google Calendar: no pude renovar el token ({Status}): {Body}", (int)resp.StatusCode, raw);
            return null;
        }
        using var doc = JsonDocument.Parse(raw);
        _accessToken = doc.RootElement.GetProperty("access_token").GetString();
        _accessTokenExp = DateTimeOffset.UtcNow.AddSeconds(doc.RootElement.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 3000);
        return _accessToken;
    }

    private async Task<HttpRequestMessage?> AuthedAsync(GoogleCalendarSettings s, HttpMethod method, string url, CancellationToken ct)
    {
        var token = await AccessTokenAsync(s, ct);
        if (token is null) return null;
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    /// <summary>
    /// Horarios libres para la demo entre ahora y el fin del último día (hora AR): por defecto hoy y mañana
    /// (lo que ofrece el bot); la agenda de la web pide más días. Null = no se pudo leer el calendario.
    /// </summary>
    public async Task<List<DateTimeOffset>?> GetFreeSlotsAsync(DateTimeOffset now, CancellationToken ct, int days = 2)
    {
        var s = await GetSettingsAsync(ct);
        var (from, to) = DemoScheduling.Window(now, days);
        var busy = await BusyAsync(s, from, to, ct);
        return busy is null ? null : DemoScheduling.FreeSlots(busy, now, s, days);
    }

    /// <summary>Ocupados del calendario entre from y to. Null = no se pudo leer.</summary>
    private async Task<List<(DateTimeOffset Start, DateTimeOffset End)>?> BusyAsync(GoogleCalendarSettings s,
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        try
        {
            var req = await AuthedAsync(s, HttpMethod.Post, "https://www.googleapis.com/calendar/v3/freeBusy", ct);
            if (req is null) return null;
            req.Content = JsonContent.Create(new
            {
                timeMin = from.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                timeMax = to.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                items = new[] { new { id = s.CalendarId } },
            });
            var resp = await _http.SendAsync(req, ct);
            var raw = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                _log.LogWarning("Google Calendar: freeBusy falló ({Status}): {Body}", (int)resp.StatusCode, raw);
                return null;
            }
            using var doc = JsonDocument.Parse(raw);
            var cal = doc.RootElement.GetProperty("calendars").EnumerateObject().FirstOrDefault().Value;
            if (cal.ValueKind != JsonValueKind.Object) return null;
            if (cal.TryGetProperty("errors", out var errs) && errs.GetArrayLength() > 0)
            {
                _log.LogWarning("Google Calendar: freeBusy con errores: {Errors}", errs.ToString());
                return null;
            }
            return cal.GetProperty("busy").EnumerateArray()
                .Select(b => (DateTimeOffset.Parse(b.GetProperty("start").GetString()!), DateTimeOffset.Parse(b.GetProperty("end").GetString()!)))
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Google Calendar: no pude leer los ocupados");
            return null;
        }
    }

    /// <param name="MeetUrl">Link de la videollamada (hangoutLink del evento). Null si Google no lo devolvió.</param>
    public record Booking(bool Ok, string? EventId, string? Error, string? MeetUrl = null);

    /// <summary>
    /// Crea la demo en el calendario con Meet e invita al lead: Google le manda la invitación al mail con
    /// el link de la llamada. Antes vuelve a mirar que el horario siga libre (alguien pudo agendar en el medio).
    /// </summary>
    /// <param name="always">Invitados fijos de la casa; sin valor, los de toda demo (<see cref="AlwaysInvite"/>).</param>
    public async Task<Booking> BookAsync(DateTimeOffset start, string title, string description, string attendeeEmail, CancellationToken ct,
        IReadOnlyCollection<string>? always = null)
    {
        var s = await GetSettingsAsync(ct);
        var end = start.AddMinutes(s.SlotMinutes);
        try
        {
            if (start < DateTimeOffset.UtcNow.AddMinutes(15)) return new(false, null, "el horario ya paso");
            var busy = await BusyAsync(s, start, end, ct);
            if (busy is null) return new(false, null, "no pude leer el calendario");
            if (busy.Any(b => b.Start < end && b.End > start)) return new(false, null, "el horario ya no esta libre");

            var url = $"https://www.googleapis.com/calendar/v3/calendars/{Uri.EscapeDataString(s.CalendarId)}/events?conferenceDataVersion=1&sendUpdates=all";
            var req = await AuthedAsync(s, HttpMethod.Post, url, ct);
            if (req is null) return new(false, null, "Google Calendar sin conectar o token vencido");
            req.Content = JsonContent.Create(new
            {
                summary = title,
                description,
                start = new { dateTime = start.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"), timeZone = "America/Argentina/Buenos_Aires" },
                end = new { dateTime = end.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"), timeZone = "America/Argentina/Buenos_Aires" },
                attendees = (always ?? AlwaysInvite).Prepend(attendeeEmail)
                    .Where(e => !string.IsNullOrWhiteSpace(e))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    // Al que organiza Google no le manda mail, y sin esto la ve "sin responder" (apagada) en su calendario.
                    .Select(e => new { email = e, responseStatus = string.Equals(e, s.Email, StringComparison.OrdinalIgnoreCase) ? "accepted" : "needsAction" })
                    .ToArray(),
                conferenceData = new { createRequest = new { requestId = Guid.NewGuid().ToString("N"), conferenceSolutionKey = new { type = "hangoutsMeet" } } },
                reminders = new { useDefault = true },
                // Mateo es invitado, no organizador: sin esto no puede mover la demo desde su calendario.
                guestsCanModify = true,
            });
            var resp = await _http.SendAsync(req, ct);
            var raw = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                _log.LogWarning("Google Calendar: no se pudo crear la demo {Start} ({Status}): {Body}", start, (int)resp.StatusCode, raw);
                return new(false, null, $"{(int)resp.StatusCode}: {raw[..Math.Min(raw.Length, 300)]}");
            }
            using var doc = JsonDocument.Parse(raw);
            var meetUrl = MeetUrlOf(doc.RootElement);
            if (meetUrl is not null)
            {
                var (opened, openErr) = await OpenMeetAsync(s, meetUrl, ct);
                if (!opened) _log.LogWarning("Google Calendar: la demo {Start} quedo con Meet cerrado ({Url}): {Error}", start, meetUrl, openErr);
            }
            return new(true, doc.RootElement.TryGetProperty("id", out var id) ? id.GetString() : null, null, meetUrl);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Google Calendar: falló la reserva");
            return new(false, null, ex.Message);
        }
    }

    private static readonly System.Text.RegularExpressions.Regex MeetCodeRx =
        new(@"meet\.google\.com/([a-z]{3,4}-[a-z]{3,4}-[a-z]{3,4})", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Deja el Meet en acceso "abierto": cualquiera con el link entra sin golpear la puerta. Pedido de Eric
    /// (3/12/2026): Mateo está invitado pero entra con otra cuenta de Google y Eric lo tenía que admitir a mano.
    /// Meet REST API: GET spaces/{código} da el nombre real del espacio (el PATCH no acepta el código) y
    /// PATCH config.accessType=OPEN. Necesita el scope meetings.space.settings y la API de Meet prendida en
    /// el proyecto de Google Cloud.
    /// </summary>
    public async Task<(bool Ok, string? Error)> OpenMeetAsync(GoogleCalendarSettings s, string meetUrl, CancellationToken ct)
    {
        var m = MeetCodeRx.Match(meetUrl);
        if (!m.Success) return (false, "no es un link de Meet");
        try
        {
            var get = await AuthedAsync(s, HttpMethod.Get, $"https://meet.googleapis.com/v2/spaces/{m.Groups[1].Value.ToLowerInvariant()}", ct);
            if (get is null) return (false, "Google Calendar sin conectar o token vencido");
            var resp = await _http.SendAsync(get, ct);
            var raw = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode) return (false, $"GET {(int)resp.StatusCode}: {raw[..Math.Min(raw.Length, 300)]}");
            string? name;
            using (var doc = JsonDocument.Parse(raw))
            {
                if (doc.RootElement.TryGetProperty("config", out var cfg) && cfg.TryGetProperty("accessType", out var at)
                    && at.GetString() == "OPEN") return (true, null);
                name = doc.RootElement.TryGetProperty("name", out var n) ? n.GetString() : null;
            }
            if (string.IsNullOrWhiteSpace(name) || !name.StartsWith("spaces/")) return (false, "Meet no devolvio el nombre del espacio");

            var patch = await AuthedAsync(s, HttpMethod.Patch, $"https://meet.googleapis.com/v2/{name}?updateMask=config.accessType", ct);
            if (patch is null) return (false, "Google Calendar sin conectar o token vencido");
            patch.Content = JsonContent.Create(new { config = new { accessType = "OPEN" } });
            resp = await _http.SendAsync(patch, ct);
            raw = await resp.Content.ReadAsStringAsync(ct);
            return resp.IsSuccessStatusCode ? (true, null) : (false, $"PATCH {(int)resp.StatusCode}: {raw[..Math.Min(raw.Length, 300)]}");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>Alguien que entró al Meet. <paramref name="Key"/> identifica a la persona entre llamadas distintas.</summary>
    public record MeetGuest(string Key, string Name, bool SignedIn, DateTimeOffset From, DateTimeOffset To);

    /// <summary>
    /// Quién entró al Meet de una demo y cuánto estuvo (Meet REST API, conferenceRecords). Google guarda el registro 30
    /// días. Allowed = false: la cuenta conectada no dio el permiso meetings.space.readonly (falta "Reconectar").
    /// Guests = null: no se pudo leer. Lista vacía: nadie entró nunca a esa sala.
    /// </summary>
    public async Task<(bool Allowed, List<MeetGuest>? Guests)> AttendanceAsync(GoogleCalendarSettings s, string meetUrl,
        DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        var m = MeetCodeRx.Match(meetUrl);
        if (!m.Success) return (true, null);
        try
        {
            var filter = $"space.meeting_code = \"{m.Groups[1].Value.ToLowerInvariant()}\"";
            var (status, raw) = await MeetGetAsync(s, $"conferenceRecords?pageSize=100&filter={Uri.EscapeDataString(filter)}", ct);
            if (status == 403) return (false, null);
            if (status != 200) { _log.LogWarning("Meet: no pude leer la asistencia de {Url} ({Status}): {Body}", meetUrl, status, raw[..Math.Min(raw.Length, 300)]); return (true, null); }
            var guests = new List<MeetGuest>();
            using var doc = JsonDocument.Parse(raw);
            if (!doc.RootElement.TryGetProperty("conferenceRecords", out var records)) return (true, guests);
            foreach (var r in records.EnumerateArray())
            {
                if (Time(r, "startTime") is not { } started || started < from || started > to) continue;
                string? page = null;
                do
                {
                    var (st, body) = await MeetGetAsync(s, $"{r.GetProperty("name").GetString()}/participants?pageSize=250{(page is null ? "" : "&pageToken=" + Uri.EscapeDataString(page))}", ct);
                    if (st != 200) return (true, null);
                    using var pd = JsonDocument.Parse(body);
                    if (pd.RootElement.TryGetProperty("participants", out var ps))
                        foreach (var p in ps.EnumerateArray())
                        {
                            if (Time(p, "earliestStartTime") is not { } a) continue;
                            var b = Time(p, "latestEndTime") ?? DateTimeOffset.UtcNow; // sin fin = sigue adentro
                            if (p.TryGetProperty("signedinUser", out var u))
                                guests.Add(new(Text(u, "user") ?? Text(u, "displayName") ?? "?", Text(u, "displayName") ?? "", true, a, b));
                            else if (p.TryGetProperty("anonymousUser", out u) || p.TryGetProperty("phoneUser", out u))
                                guests.Add(new((Text(u, "displayName") ?? "").Trim().ToLowerInvariant(), Text(u, "displayName") ?? "", false, a, b));
                        }
                    page = Text(pd.RootElement, "nextPageToken");
                } while (!string.IsNullOrEmpty(page));
            }
            return (true, guests);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Meet: falló la lectura de asistencia de {Url}", meetUrl);
            return (true, null);
        }

        static string? Text(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static DateTimeOffset? Time(JsonElement e, string k) =>
            DateTimeOffset.TryParse(Text(e, k), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var d) ? d : null;
    }

    private async Task<(int Status, string Body)> MeetGetAsync(GoogleCalendarSettings s, string path, CancellationToken ct)
    {
        var req = await AuthedAsync(s, HttpMethod.Get, $"https://meet.googleapis.com/v2/{path}", ct);
        if (req is null) return (0, "Google Calendar sin conectar o token vencido");
        using var resp = await _http.SendAsync(req, ct);
        return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
    }

    /// <summary>Abre el Meet de las demos que todavía no pasaron (las agendadas antes del cambio o con la cuenta sin el permiso).</summary>
    public async Task<(int Opened, int Total, string? FirstError)> OpenUpcomingMeetsAsync(CancellationToken ct)
    {
        var s = await GetSettingsAsync(ct);
        var urls = await _db.Leads.AsNoTracking()
            .Where(l => l.DemoMeetUrl != null && l.DemoScheduledAt != null && l.DemoScheduledAt > DateTimeOffset.UtcNow.AddHours(-1))
            .Select(l => l.DemoMeetUrl!)
            .Distinct()
            .ToListAsync(ct);
        int opened = 0;
        string? firstError = null;
        foreach (var u in urls)
        {
            var (ok, err) = await OpenMeetAsync(s, u, ct);
            if (ok) opened++;
            else
            {
                firstError ??= err;
                _log.LogWarning("Google Calendar: no pude abrir el Meet {Url}: {Error}", u, err);
            }
        }
        return (opened, urls.Count, firstError);
    }

    public enum DemoEventState { Found, Gone, Error }

    /// <param name="Start">Inicio actual del evento: Mateo o Eric lo pueden haber movido.</param>
    /// <param name="Why">Gone: por qué se da la demo por cancelada. Error: qué falló.</param>
    public record DemoEvent(DemoEventState State, string? Id = null, DateTimeOffset? Start = null, string? MeetUrl = null, string? Why = null);

    private static string EventsUrl(GoogleCalendarSettings s) =>
        $"https://www.googleapis.com/calendar/v3/calendars/{Uri.EscapeDataString(s.CalendarId)}/events";

    /// <summary>
    /// Cómo está hoy en Google Calendar el evento de una demo (pedido de Eric 8/12/2026: Mateo arregla otro
    /// horario por WhatsApp y cambia el evento; si el evento ya no existe, no sale el recordatorio).
    /// Gone = lo borraron, o Mateo (u otro del equipo que no organiza) rechazó o sacó la invitación de su
    /// calendario, que para Google es rechazarla. Sin id (demos de antes del 8/12) se busca por el link del Meet.
    /// Si el evento todavía no deja que los invitados lo cambien, se lo habilita sin mandar mails.
    /// </summary>
    public async Task<DemoEvent> CheckDemoEventAsync(string? eventId, string? meetUrl, CancellationToken ct)
    {
        var s = await GetSettingsAsync(ct);
        try
        {
            JsonElement ev;
            if (!string.IsNullOrWhiteSpace(eventId))
            {
                var req = await AuthedAsync(s, HttpMethod.Get, $"{EventsUrl(s)}/{Uri.EscapeDataString(eventId)}", ct);
                if (req is null) return new(DemoEventState.Error, Why: "Google Calendar sin conectar o token vencido");
                var resp = await _http.SendAsync(req, ct);
                var raw = await resp.Content.ReadAsStringAsync(ct);
                if (resp.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Gone)
                    return new(DemoEventState.Gone, eventId, Why: "borraron el evento");
                if (!resp.IsSuccessStatusCode)
                    return new(DemoEventState.Error, Why: $"{(int)resp.StatusCode}: {raw[..Math.Min(raw.Length, 300)]}");
                using var doc = JsonDocument.Parse(raw);
                ev = doc.RootElement.Clone();
            }
            else
            {
                var code = MeetCodeOf(meetUrl);
                if (code is null) return new(DemoEventState.Error, Why: "la demo no tiene evento ni link de Meet");
                var (found, error) = await FindByMeetAsync(s, code, ct);
                if (error is not null) return new(DemoEventState.Error, Why: error);
                if (found is null) return new(DemoEventState.Gone, Why: "no esta mas el evento con ese Meet en el calendario");
                ev = found.Value;
            }

            var id = ev.TryGetProperty("id", out var i) ? i.GetString() : eventId;
            if (ev.TryGetProperty("status", out var st) && st.GetString() == "cancelled")
                return new(DemoEventState.Gone, id, Why: "borraron el evento");
            if (ev.TryGetProperty("attendees", out var atts) && atts.ValueKind == JsonValueKind.Array)
                foreach (var a in atts.EnumerateArray())
                {
                    var email = a.TryGetProperty("email", out var e) ? e.GetString() : null;
                    var organizer = a.TryGetProperty("organizer", out var o) && o.ValueKind == JsonValueKind.True;
                    if (organizer || email is null || !AlwaysInvite.Contains(email, StringComparer.OrdinalIgnoreCase)) continue;
                    if (a.TryGetProperty("responseStatus", out var rs) && rs.GetString() == "declined")
                        return new(DemoEventState.Gone, id, Why: $"{email} rechazo o borro la invitacion");
                }
            if (!ev.TryGetProperty("start", out var start) || !start.TryGetProperty("dateTime", out var dt)
                || !DateTimeOffset.TryParse(dt.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var startsAt))
                return new(DemoEventState.Error, id, Why: "el evento no tiene hora de inicio (quedo de dia completo?)");

            var canModify = ev.TryGetProperty("guestsCanModify", out var gm) && gm.ValueKind == JsonValueKind.True;
            if (!canModify && id is not null) await LetGuestsModifyAsync(s, id, ct);
            return new(DemoEventState.Found, id, startsAt.ToUniversalTime(), MeetUrlOf(ev));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogWarning(ex, "Google Calendar: no pude leer el evento de la demo {Event} / {Meet}", eventId, meetUrl);
            return new(DemoEventState.Error, Why: ex.Message);
        }
    }

    /// <summary>
    /// El evento con ese Meet entre hace 2 días y dentro de 90 (los borrados no vienen: showDeleted es false).
    /// Error = no se pudo leer el calendario.
    /// </summary>
    private async Task<(JsonElement? Event, string? Error)> FindByMeetAsync(GoogleCalendarSettings s, string code, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var baseUrl = $"{EventsUrl(s)}?singleEvents=true&maxResults=250" +
                      $"&timeMin={Uri.EscapeDataString(now.AddDays(-2).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"))}" +
                      $"&timeMax={Uri.EscapeDataString(now.AddDays(90).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"))}";
        string? page = null;
        for (var n = 0; n < 10; n++)
        {
            var req = await AuthedAsync(s, HttpMethod.Get, page is null ? baseUrl : $"{baseUrl}&pageToken={Uri.EscapeDataString(page)}", ct);
            if (req is null) return (null, "Google Calendar sin conectar o token vencido");
            var resp = await _http.SendAsync(req, ct);
            var raw = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode) return (null, $"{(int)resp.StatusCode}: {raw[..Math.Min(raw.Length, 300)]}");
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                foreach (var ev in items.EnumerateArray())
                    if (MeetCodeOf(MeetUrlOf(ev)) == code) return (ev.Clone(), null);
            page = doc.RootElement.TryGetProperty("nextPageToken", out var p) ? p.GetString() : null;
            if (page is null) return (null, null);
        }
        return (null, "el calendario tiene demasiados eventos para buscar el Meet");
    }

    /// <summary>Deja que los invitados (Mateo) muevan la demo, sin avisarle a nadie por mail. Si falla, solo queda en el log.</summary>
    private async Task LetGuestsModifyAsync(GoogleCalendarSettings s, string eventId, CancellationToken ct)
    {
        var req = await AuthedAsync(s, HttpMethod.Patch, $"{EventsUrl(s)}/{Uri.EscapeDataString(eventId)}?sendUpdates=none", ct);
        if (req is null) return;
        req.Content = JsonContent.Create(new { guestsCanModify = true });
        var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            _log.LogWarning("Google Calendar: no pude dejar que los invitados cambien la demo {Event} ({Status}): {Body}",
                eventId, (int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct));
    }

    private static string? MeetCodeOf(string? meetUrl) =>
        meetUrl is not null && MeetCodeRx.Match(meetUrl) is { Success: true } m ? m.Groups[1].Value.ToLowerInvariant() : null;

    /// <summary>El link del Meet del evento creado: hangoutLink, o la entrada "video" de conferenceData.</summary>
    private static string? MeetUrlOf(JsonElement ev)
    {
        if (ev.TryGetProperty("hangoutLink", out var h) && h.GetString() is { Length: > 0 } link) return link;
        if (ev.TryGetProperty("conferenceData", out var cd) && cd.TryGetProperty("entryPoints", out var eps)
            && eps.ValueKind == JsonValueKind.Array)
            foreach (var ep in eps.EnumerateArray())
                if (ep.TryGetProperty("entryPointType", out var t) && t.GetString() == "video"
                    && ep.TryGetProperty("uri", out var u) && u.GetString() is { Length: > 0 } uri)
                    return uri;
        return null;
    }
}
