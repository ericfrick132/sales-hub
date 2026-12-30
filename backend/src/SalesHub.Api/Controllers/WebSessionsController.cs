using System.IO.Compression;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SalesHub.Core.Domain.Entities;
using SalesHub.Infrastructure.Persistence;

namespace SalesHub.Api.Controllers;

/// <summary>
/// Dashboard → Visitas: las visitas grabadas de efcloud.tech (<see cref="PublicWebSessionsController"/>).
/// Lista, embudo del formulario, grabación de cada una y mapa de calor.
/// </summary>
[ApiController]
[Route("api/web-sessions")]
[Authorize(Roles = "Admin")]
public class WebSessionsController : ControllerBase
{
    /// <summary>Página del formulario: el embudo cuenta solo las visitas que la vieron.</summary>
    private const string FormPath = "/agendar";
    private const int MaxHeatmapSessions = 5000;

    private readonly ApplicationDbContext _db;

    public WebSessionsController(ApplicationDbContext db) => _db = db;

    /// <param name="Step">0 a 4 = se quedó justo en ese paso (ver <see cref="WebSessionSteps"/>).</param>
    /// <param name="Source">"google", "meta" u "otros".</param>
    public record Filters(DateTimeOffset? From, DateTimeOffset? To, string? Path, string? Device, string? Source,
        string? Campaign, int? Step, bool Bots = false);

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] Filters f, [FromQuery] int skip = 0, [FromQuery] int take = 50, CancellationToken ct = default)
    {
        var q = Apply(f);
        var total = await q.CountAsync(ct);
        var rows = await q.OrderByDescending(s => s.StartedAt).Skip(Math.Max(0, skip)).Take(Math.Clamp(take, 1, 200))
            .Select(s => new
            {
                s.Id, s.StartedAt, s.LastAt, s.VisitNumber, s.EntryPath, s.Paths, s.Source, s.Medium, s.Campaign, s.ClickIdType, s.Referrer,
                s.Device, s.ViewportW, s.ViewportH, s.VisibleMs, s.MaxScroll, s.Clicks, s.Step, s.LastField, s.FilledFields, s.FormErrors,
                s.IsBot, s.LeadId, LeadName = s.Lead != null ? s.Lead.Name : null, s.Bytes,
                Recorded = s.Bytes > 0,
            })
            .ToListAsync(ct);
        return Ok(new { total, rows });
    }

    [HttpGet("summary")]
    public async Task<IActionResult> Summary([FromQuery] Filters f, CancellationToken ct)
    {
        var all = await Apply(f with { Step = null })
            .Select(s => new { s.Paths, s.Step, s.LastField, s.VisibleMs, s.MaxScroll, s.Device, s.Campaign, s.Source, s.FormErrors })
            .ToListAsync(ct);
        var form = all.Where(s => s.Paths.Contains(FormPath)).ToList();
        // Lo que ocupa todo lo guardado, sin filtros: nada se borra solo.
        var storage = await _db.WebSessions.GroupBy(_ => 1).Select(g => new { Bytes = g.Sum(s => s.Bytes), Sessions = g.Count() }).FirstOrDefaultAsync(ct);

        return Ok(new
        {
            sessions = all.Count,
            medianVisibleMs = Median(all.Select(s => s.VisibleMs)),
            medianScroll = Median(all.Select(s => (long)s.MaxScroll)),
            funnel = Enumerable.Range(0, 5).Select(step => new { step, count = form.Count(s => s.Step >= step) }),
            // Los que tocaron el formulario y se fueron antes de ver los horarios: en qué campo quedaron.
            abandonedAt = form.Where(s => s.Step == WebSessionSteps.TouchedForm).GroupBy(s => s.LastField ?? "")
                .Select(g => new { field = g.Key, count = g.Count(), withErrors = g.Count(s => s.FormErrors > 0) }).OrderByDescending(g => g.count),
            devices = all.GroupBy(s => s.Device).Select(g => new { key = g.Key, count = g.Count(), done = g.Count(s => s.Step >= WebSessionSteps.Done) }).OrderByDescending(g => g.count),
            campaigns = all.GroupBy(s => new { s.Source, s.Campaign }).Select(g => new
            {
                source = g.Key.Source, campaign = g.Key.Campaign, count = g.Count(),
                touched = g.Count(s => s.Step >= WebSessionSteps.TouchedForm), done = g.Count(s => s.Step >= WebSessionSteps.Done),
            }).OrderByDescending(g => g.count).Take(30),
            paths = all.SelectMany(s => s.Paths.Distinct()).GroupBy(p => p).Select(g => new { key = g.Key, count = g.Count() }).OrderByDescending(g => g.count).Take(30),
            storageBytes = storage?.Bytes ?? 0,
            storageSessions = storage?.Sessions ?? 0,
        });
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var s = await _db.WebSessions.AsNoTracking().Where(x => x.Id == id)
            .Select(x => new
            {
                x.Id, x.StartedAt, x.LastAt, x.VisitorId, x.VisitNumber, x.EntryPath, x.Paths, x.Source, x.Medium, x.Campaign, x.AdId,
                x.ClickId, x.ClickIdType, x.Referrer, x.Device, x.ViewportW, x.ViewportH, x.UserAgent, x.Language, x.TimeZone,
                x.VisibleMs, x.MaxScroll, x.Clicks, x.Step, x.LastField, x.FilledFields, x.FormErrors, x.IsBot,
                x.LeadId, LeadName = x.Lead != null ? x.Lead.Name : null, x.Bytes,
            }).FirstOrDefaultAsync(ct);
        if (s is null) return NotFound();
        var marks = await _db.WebSessionMarks.AsNoTracking().Where(m => m.SessionId == id).OrderBy(m => m.At).ThenBy(m => m.Id)
            .Select(m => new { m.At, m.Path, m.Name, m.Detail }).Take(5000).ToListAsync(ct);
        var others = await _db.WebSessions.AsNoTracking().Where(x => x.VisitorId == s.VisitorId && x.Id != id)
            .OrderByDescending(x => x.StartedAt).Take(20).Select(x => new { x.Id, x.StartedAt, x.Step }).ToListAsync(ct);
        return Ok(new
        {
            session = s, others,
            marks = marks.Select(m => new { m.At, m.Path, m.Name, Detail = m.Detail is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(m.Detail) }),
        });
    }

    /// <summary>La grabación completa: un solo array con todos los eventos de rrweb, en orden y comprimido.</summary>
    [HttpGet("{id:guid}/events")]
    public async Task Events(Guid id, CancellationToken ct)
    {
        Response.ContentType = "application/json";
        Response.Headers.ContentEncoding = "gzip";
        await using var output = new GZipStream(Response.Body, CompressionLevel.Fastest, leaveOpen: true);
        await output.WriteAsync("["u8.ToArray(), ct);
        var first = true;
        var chunks = _db.WebSessionChunks.AsNoTracking().Where(c => c.SessionId == id && c.EventCount > 0)
            .OrderBy(c => c.StartMs).ThenBy(c => c.Id).Select(c => c.Data).AsAsyncEnumerable();
        await foreach (var data in chunks.WithCancellation(ct))
        {
            using var inner = new MemoryStream();
            await using (var gz = new GZipStream(new MemoryStream(data), CompressionMode.Decompress)) await gz.CopyToAsync(inner, ct);
            var json = inner.ToArray();
            if (json.Length <= 2) continue;
            if (!first) await output.WriteAsync(","u8.ToArray(), ct);
            first = false;
            await output.WriteAsync(json.AsMemory(1, json.Length - 2), ct); // sin los corchetes de cada pedazo
        }
        await output.WriteAsync("]"u8.ToArray(), ct);
    }

    /// <summary>Clics de una página en un tipo de dispositivo y cuántas visitas llegaron a cada altura.</summary>
    [HttpGet("heatmap")]
    public async Task<IActionResult> Heatmap([FromQuery] Filters f, CancellationToken ct)
    {
        var path = string.IsNullOrWhiteSpace(f.Path) ? FormPath : f.Path;
        var sessions = await Apply(f with { Path = path }).OrderByDescending(s => s.StartedAt).Take(MaxHeatmapSessions)
            .Select(s => new { s.Id, s.ViewportW }).ToListAsync(ct);
        var ids = sessions.Select(s => s.Id).ToList();
        var marks = await _db.WebSessionMarks.AsNoTracking()
            .Where(m => m.Path == path && (m.Name == "clic" || m.Name == "bajo") && ids.Contains(m.SessionId))
            .Select(m => new { m.SessionId, m.Name, m.Detail }).ToListAsync(ct);

        var clicks = new List<object>();
        var depth = new Dictionary<Guid, int>();
        foreach (var m in marks)
        {
            if (m.Detail is null) continue;
            var d = JsonSerializer.Deserialize<JsonElement>(m.Detail);
            if (m.Name == "clic") clicks.Add(new { x = Num(d, "x"), y = Num(d, "y"), text = Text(d, "texto"), el = Text(d, "el") });
            else depth[m.SessionId] = Math.Max(depth.GetValueOrDefault(m.SessionId), (int)Num(d, "pct"));
        }
        return Ok(new
        {
            path, sessions = sessions.Count, width = (int)Median(sessions.Where(s => s.ViewportW > 0).Select(s => (long)s.ViewportW)),
            clicks,
            reach = Enumerable.Range(1, 10).Select(i => new { pct = i * 10, count = depth.Values.Count(v => v >= i * 10) }),
        });
    }

    /// <summary>Borra una visita y su grabación (por ejemplo, si la persona pide que borremos sus datos).</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct) =>
        await _db.WebSessions.Where(s => s.Id == id).ExecuteDeleteAsync(ct) == 0 ? NotFound() : NoContent();

    // ── helpers ─────────────────────────────────────────────────────────────────────────

    private IQueryable<WebSession> Apply(Filters f)
    {
        var q = _db.WebSessions.AsNoTracking();
        if (!f.Bots) q = q.Where(s => !s.IsBot);
        if (f.From is { } from) { var utc = from.ToUniversalTime(); q = q.Where(s => s.StartedAt >= utc); }
        if (f.To is { } to) { var utc = to.ToUniversalTime(); q = q.Where(s => s.StartedAt < utc); }
        if (!string.IsNullOrWhiteSpace(f.Path)) q = q.Where(s => s.Paths.Contains(f.Path));
        if (!string.IsNullOrWhiteSpace(f.Device)) q = q.Where(s => s.Device == f.Device);
        if (!string.IsNullOrWhiteSpace(f.Campaign)) q = q.Where(s => s.Campaign == f.Campaign);
        if (f.Step is { } step) q = q.Where(s => s.Step == step);
        return f.Source switch
        {
            "google" => q.Where(s => s.Source == "google" && s.Medium == "cpc"),
            "meta" => q.Where(s => s.ClickIdType == "fbclid" || s.Source == "facebook" || s.Source == "instagram" || s.Source == "meta"),
            "otros" => q.Where(s => s.ClickIdType == null && s.Source == null),
            _ => q,
        };
    }

    private static long Median(IEnumerable<long> values)
    {
        var v = values.Order().ToList();
        return v.Count == 0 ? 0 : v[v.Count / 2];
    }

    private static double Num(JsonElement d, string name) =>
        d.ValueKind == JsonValueKind.Object && d.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

    private static string? Text(JsonElement d, string name) =>
        d.ValueKind == JsonValueKind.Object && d.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
