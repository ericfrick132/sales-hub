using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using SalesHub.Core.Domain.Entities;
using SalesHub.Infrastructure.Persistence;

namespace SalesHub.Api.Controllers;

/// <summary>
/// Recibe la grabación de las visitas de las webs propias (<c>js/visitas.js</c> de efcloud.tech): un pedazo
/// cada pocos segundos con los eventos de rrweb, los pasos que dio y los totales. Público, con las defensas
/// de los formularios (CORS solo para las landings, tope por IP) y además topes de tamaño.
/// El cuerpo viene como text/plain para que el navegador no haga una consulta previa por cada pedazo, y
/// normalmente comprimido con gzip. El nombre, el mail y el teléfono llegan tapados desde el navegador.
/// </summary>
[ApiController]
[Route("api/public/web-sessions")]
[AllowAnonymous]
[EnableCors(LandingCors.Policy)]
public class PublicWebSessionsController : ControllerBase
{
    private static readonly HashSet<string> Sites = new(StringComparer.Ordinal) { "efcloud" };

    private const int MaxBody = 3 * 1024 * 1024;
    private const int MaxJson = 16 * 1024 * 1024;
    private const long MaxSessionBytes = 60L * 1024 * 1024;
    private const int MaxMarksPerChunk = 500;

    // Tope global por día: la base es compartida con el CRM y este endpoint es público.
    private const long MaxBytesPerDay = 1024L * 1024 * 1024;
    private static readonly object DayGate = new();
    private static DateOnly _day;
    private static long _dayBytes;

    private static readonly Regex BotRx = new(
        @"bot|crawl|spider|slurp|headless|lighthouse|pagespeed|facebookexternalhit|preview|python|curl|wget|monitor",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly ApplicationDbContext _db;
    private readonly ILogger<PublicWebSessionsController> _log;

    public PublicWebSessionsController(ApplicationDbContext db, ILogger<PublicWebSessionsController> log)
    {
        _db = db; _log = log;
    }

    [HttpPost("{id:guid}")]
    [EnableRateLimiting(LandingCors.WebSessionsRateLimitPolicy)]
    [RequestSizeLimit(MaxBody)]
    public async Task<IActionResult> Append(Guid id, CancellationToken ct)
    {
        var json = await ReadBodyAsync(ct);
        if (json is null) return BadRequest();

        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return BadRequest(); }
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return BadRequest();
            var site = Str(root, "site", 40);
            if (site is null || !Sites.Contains(site)) return BadRequest();
            if (!Guid.TryParse(Str(root, "visitor", 40), out var visitor) || !Guid.TryParse(Str(root, "load", 40), out var load))
                return BadRequest();
            var seq = Int(root, "seq", 0, 1_000_000);
            var path = CleanPath(Str(root, "path", 200));

            var hasEvents = root.TryGetProperty("events", out var events) && events.ValueKind == JsonValueKind.Array && events.GetArrayLength() > 0;
            var data = hasEvents ? Gzip(events.GetRawText()) : Array.Empty<byte>();
            if (!TryCountBytes(data.Length))
            {
                _log.LogWarning("Visitas: tope diario de grabación alcanzado");
                return StatusCode(StatusCodes.Status429TooManyRequests);
            }

            var now = DateTimeOffset.UtcNow;
            await using var tx = await _db.Database.BeginTransactionAsync(ct);
            // Dos pestañas o dos páginas seguidas pueden mandar a la vez: se escribe de a uno por visita.
            var key = BinaryPrimitives.ReadInt64LittleEndian(id.ToByteArray());
            await _db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({key})", ct);

            var s = await _db.WebSessions.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (s is null)
            {
                s = New(id, site, visitor, path, root, now);
                _db.WebSessions.Add(s);
            }
            else
            {
                if (s.VisitorId != visitor) return BadRequest(); // el id de la visita solo sirve para el navegador que la abrió
                if (s.Bytes + data.Length > MaxSessionBytes) return StatusCode(StatusCodes.Status413PayloadTooLarge);
                if (await _db.WebSessionChunks.AnyAsync(c => c.SessionId == id && c.LoadId == load && c.Seq == seq, ct))
                    return NoContent(); // reintento de algo que ya estaba
            }

            _db.WebSessionChunks.Add(new WebSessionChunk
            {
                SessionId = id, LoadId = load, Seq = seq, Data = data,
                EventCount = hasEvents ? events.GetArrayLength() : 0,
                StartMs = hasEvents && events[0].ValueKind == JsonValueKind.Object && events[0].TryGetProperty("timestamp", out var ts)
                    && ts.TryGetInt64(out var ms) ? ms : now.ToUnixTimeMilliseconds(),
            });

            s.LastAt = now;
            s.LastPath = path;
            if (!s.Paths.Contains(path) && s.Paths.Count < 50) s.Paths = [.. s.Paths, path];
            s.Bytes += data.Length;
            s.ChunkCount++;
            if (root.TryGetProperty("stats", out var st) && st.ValueKind == JsonValueKind.Object)
            {
                s.VisibleMs += Int(st, "visible", 0, 600_000);
                s.Clicks += Int(st, "clicks", 0, 1000);
                s.MaxScroll = Math.Max(s.MaxScroll, Int(st, "scroll", 0, 100));
            }
            if (root.TryGetProperty("marks", out var marks) && marks.ValueKind == JsonValueKind.Array)
                foreach (var m in marks.EnumerateArray().Take(MaxMarksPerChunk))
                    AddMark(s, m, path, now);

            await _db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        return NoContent();
    }

    /// <summary>Une la visita con el lead que dejó el formulario. Nunca frena el pedido.</summary>
    internal static async Task LinkLeadAsync(ApplicationDbContext db, string? visit, Guid? leadId, CancellationToken ct)
    {
        if (leadId is null || !Guid.TryParse(visit, out var id)) return;
        try { await db.WebSessions.Where(s => s.Id == id).ExecuteUpdateAsync(u => u.SetProperty(s => s.LeadId, leadId), ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { /* la grabación es un extra: el lead ya está guardado */ }
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────

    private static WebSession New(Guid id, string site, Guid visitor, string path, JsonElement root, DateTimeOffset now)
    {
        var m = root.TryGetProperty("meta", out var meta) && meta.ValueKind == JsonValueKind.Object ? meta : default;
        var ua = Str(m, "ua", 400);
        var width = Int(m, "vw", 0, 20000);
        var touch = Bool(m, "touch");
        return new WebSession
        {
            Id = id, Site = site, VisitorId = visitor, VisitNumber = Math.Max(1, Int(m, "visit", 1, 100_000)),
            StartedAt = now, LastAt = now, EntryPath = path, LastPath = path, Paths = [path],
            Referrer = Str(m, "ref", 500), Source = Str(m, "source", 120), Medium = Str(m, "medium", 120),
            Campaign = Str(m, "campaign", 200), AdId = Str(m, "ad", 120),
            ClickId = Str(m, "click", 300), ClickIdType = Str(m, "clickType", 10),
            Device = width is > 0 and < 640 ? "celular" : touch && width < 1100 ? "tablet" : "computadora",
            ViewportW = width, ViewportH = Int(m, "vh", 0, 20000),
            UserAgent = ua, Language = Str(m, "lang", 20), TimeZone = Str(m, "tz", 60),
            IsBot = Bool(m, "webdriver") || ua is null || BotRx.IsMatch(ua),
        };
    }

    private void AddMark(WebSession s, JsonElement m, string path, DateTimeOffset now)
    {
        if (m.ValueKind != JsonValueKind.Object || Str(m, "n", 40) is not { } name) return;
        var at = m.TryGetProperty("t", out var t) && t.TryGetInt64(out var ms) && ms is > 0 and < 253_402_300_799_999
            ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : now;
        var has = m.TryGetProperty("d", out var d) && d.ValueKind == JsonValueKind.Object;
        var raw = has ? d.GetRawText() : null;
        _db.WebSessionMarks.Add(new WebSessionMark
        {
            SessionId = s.Id, At = at, Path = CleanPath(Str(m, "p", 200) ?? path), Name = name,
            Detail = raw is { Length: <= 4000 } && !raw.Contains("\\u0000") ? raw : null,
        });

        s.Step = Math.Max(s.Step, WebSessionSteps.Of(name));
        if (!has) return;
        if (name == "campo" && Str(d, "campo", 60) is { } field)
        {
            s.LastField = field;
            var filled = Bool(d, "completo");
            if (filled && !s.FilledFields.Contains(field) && s.FilledFields.Count < 40) s.FilledFields = [.. s.FilledFields, field];
            else if (!filled && s.FilledFields.Contains(field)) s.FilledFields = s.FilledFields.Where(f => f != field).ToList();
        }
        else if (name == "errores") s.FormErrors++;
    }

    private async Task<byte[]?> ReadBodyAsync(CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await Request.Body.CopyToAsync(ms, ct);
        var raw = ms.ToArray();
        if (raw.Length < 2) return null;
        if (raw[0] != 0x1f || raw[1] != 0x8b) return raw;
        try
        {
            using var gz = new GZipStream(new MemoryStream(raw), CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = new byte[81920];
            int n;
            while ((n = await gz.ReadAsync(buffer, ct)) > 0)
            {
                if (output.Length + n > MaxJson) return null;
                output.Write(buffer, 0, n);
            }
            return output.ToArray();
        }
        catch (InvalidDataException) { return null; }
    }

    private static byte[] Gzip(string text)
    {
        using var output = new MemoryStream();
        using (var gz = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(Encoding.UTF8.GetBytes(text));
        return output.ToArray();
    }

    private static bool TryCountBytes(int bytes)
    {
        lock (DayGate)
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            if (today != _day) { _day = today; _dayBytes = 0; }
            if (_dayBytes + bytes > MaxBytesPerDay) return false;
            _dayBytes += bytes;
            return true;
        }
    }

    /// <summary>"/agendar" y "/agendar/" son la misma página, y sin los parámetros del link.</summary>
    private static string CleanPath(string? path)
    {
        var p = (path ?? "/").Split('?', '#')[0].TrimEnd('/');
        return p.Length == 0 || p[0] != '/' ? "/" : p;
    }

    private static string? Str(JsonElement e, string name, int max)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) return null;
        var s = v.GetString()!.Replace("\0", "").Trim();
        return s.Length == 0 ? null : s.Length > max ? s[..max] : s;
    }

    private static int Int(JsonElement e, string name, int min, int max) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)
            ? (int)Math.Clamp(Math.Round(d), min, max) : min;

    private static bool Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
