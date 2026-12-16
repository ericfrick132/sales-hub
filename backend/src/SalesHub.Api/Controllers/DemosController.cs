using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SalesHub.Core.Domain.Entities;
using SalesHub.Infrastructure.Persistence;
using SalesHub.Infrastructure.Services;

namespace SalesHub.Api.Controllers;

/// <summary>
/// CRM → Demos: cómo terminó cada demo y el recorrido del contacto, del anuncio al pago. Lo ven todos: quien da la
/// demo es quien sabe si vino. Lo que el sistema puede deducir ya viene marcado (ver <see cref="DemoOutcomeService"/>).
/// </summary>
[ApiController]
[Route("api/demos")]
[Authorize]
public class DemosController : ControllerBase
{
    private readonly ApplicationDbContext _db;
    private readonly DemoOutcomeService _outcomes;
    public DemosController(ApplicationDbContext db, DemoOutcomeService outcomes) { _db = db; _outcomes = outcomes; }

    private static readonly System.Globalization.CultureInfo Es = System.Globalization.CultureInfo.GetCultureInfo("es-AR");

    public record Step(string Kind, string Label, string? Detail, DateTimeOffset? At);

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] string? product, [FromQuery] int days = 60, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var since = now.AddDays(-Math.Clamp(days, 1, 365));
        var q = _db.Leads.AsNoTracking().Where(l => l.DemoScheduledAt != null && l.DemoScheduledAt >= since && !l.Tags.Contains("sandbox"));
        if (!string.IsNullOrWhiteSpace(product)) q = q.Where(l => l.ProductKey == product);
        var leads = await q.OrderByDescending(l => l.DemoScheduledAt).Take(400).Select(l => new
        {
            l.Id, l.ProductKey, l.Name, l.WhatsappPhone, l.RawPhone, l.CreatedAt, l.DemoScheduledAt, l.WebRequestAt, l.AdId, l.FirstAdId,
            l.DemoOutcome, l.DemoObjection, l.DemoOutcomeNote, l.DemoOutcomeBy, l.DemoOutcomeAt,
        }).ToListAsync(ct);
        var ids = leads.Select(l => l.Id).ToList();

        var tenants = (await _db.AppTenants.AsNoTracking().Where(t => t.LeadId != null && t.Status != "deleted" && ids.Contains(t.LeadId.Value))
            .ToListAsync(ct)).ToLookup(t => t.LeadId!.Value);
        var replies = await _db.ConversationMessages.AsNoTracking()
            .Where(m => ids.Contains(m.LeadId) && m.Direction == MessageDirection.Inbound && m.Text != null)
            .GroupBy(m => m.LeadId)
            .Select(g => g.OrderByDescending(m => m.Timestamp).Select(m => new { m.LeadId, m.Text, m.Timestamp }).First())
            .ToListAsync(ct);
        var lastReply = replies.ToDictionary(r => r.LeadId);
        var adIds = leads.SelectMany(l => new[] { l.AdId, l.FirstAdId }).Where(a => a != null).Distinct().ToList();
        var adNames = await _db.MetaGeoDaily.AsNoTracking().Where(g => adIds.Contains(g.AdId)).GroupBy(g => g.AdId)
            .Select(g => new { g.Key, Name = g.Max(x => x.AdName) }).ToDictionaryAsync(x => x.Key, x => x.Name, ct);
        foreach (var a in await _db.MetaAds.AsNoTracking().Where(a => adIds.Contains(a.AdId)).Select(a => new { a.AdId, a.Name }).ToListAsync(ct))
            adNames.TryAdd(a.AdId, a.Name);
        string? Ad(string? id) => id is null ? null : adNames.GetValueOrDefault(id) ?? $"Anuncio {id}";

        var rows = leads.Select(l =>
        {
            var ts = tenants[l.Id].OrderBy(t => t.CreatedAt).ToList();
            var paid = ts.Where(t => t.TotalPaid > 0).ToList();
            var steps = new List<Step>();
            if (l.FirstAdId is not null && l.FirstAdId != l.AdId) steps.Add(new("ad", "Primer anuncio que tocó", Ad(l.FirstAdId), null));
            if (l.AdId is not null) steps.Add(new("ad", "Vino por este anuncio", Ad(l.AdId), l.CreatedAt));
            else steps.Add(new("lead", "Entró sin anuncio", null, l.CreatedAt));
            if (l.WebRequestAt is not null) steps.Add(new("booked", "Agendó la demo en la web", null, l.WebRequestAt));
            steps.Add(new("demo", l.DemoScheduledAt > now ? "Demo" : "Horario de la demo", null, l.DemoScheduledAt));
            if (l.DemoOutcome is not null) steps.Add(new(l.DemoOutcome, OutcomeLabel(l.DemoOutcome), l.DemoOutcomeNote, null)); // sin hora: la que hay es la de cuando se marcó
            foreach (var t in ts)
            {
                steps.Add(new("account", "Abrió su cuenta", t.Name, t.CreatedAt));
                if (t.TotalPaid > 0) steps.Add(new("paid", "Primer pago", $"Lleva pagado {t.Currency} {t.TotalPaid.ToString("N0", Es)} · {t.Plan}", t.FirstPaidAt));
            }
            var phone = l.WhatsappPhone ?? l.RawPhone;
            return new
            {
                l.Id, l.ProductKey, l.Name, Phone = phone, At = l.DemoScheduledAt, Past = l.DemoScheduledAt < now.AddHours(-1),
                FromAd = l.AdId != null, Ad = Ad(l.AdId),
                Outcome = l.DemoOutcome, Objection = l.DemoObjection, Note = l.DemoOutcomeNote, By = l.DemoOutcomeBy,
                Account = ts.LastOrDefault()?.Name, Paid = paid.Count > 0,
                TotalPaid = paid.Sum(t => t.TotalPaid), Currency = paid.FirstOrDefault()?.Currency,
                LastReply = lastReply.TryGetValue(l.Id, out var r) ? new { Text = r.Text!.Length > 160 ? r.Text[..160] + "…" : r.Text, At = r.Timestamp } : null,
                Steps = steps,
            };
        }).ToList();

        return Ok(new
        {
            objections = DemoOutcomeService.Objections.Select(kv => new { key = kv.Key, label = kv.Value }),
            pending = rows.Count(r => r.Past && r.Outcome is null),
            rows,
        });
    }

    public record SetOutcome(string? Outcome, string? Objection, string? Note);

    [HttpPatch("{leadId:guid}")]
    public async Task<IActionResult> Set(Guid leadId, [FromBody] SetOutcome req, CancellationToken ct)
    {
        if (req.Outcome is not null && !DemoOutcomeService.Outcomes.Contains(req.Outcome)) return BadRequest(new { error = "Resultado inválido." });
        if (req.Objection is not null && !DemoOutcomeService.Objections.ContainsKey(req.Objection)) return BadRequest(new { error = "Motivo inválido." });
        var l = await _outcomes.SetAsync(leadId, req.Outcome, req.Objection, req.Note, ct);
        return l is null ? NotFound() : Ok(new { l.Id, l.DemoOutcome, l.DemoObjection });
    }

    private static string OutcomeLabel(string o) => o switch
    {
        DemoOutcomeService.Came => "Vino a la demo", DemoOutcomeService.NoShow => "No vino", _ => "Pidió otro horario",
    };
}
