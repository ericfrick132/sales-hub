using Microsoft.EntityFrameworkCore;
using SalesHub.Core.Domain.Entities;
using SalesHub.Infrastructure.Persistence;
using SalesHub.Infrastructure.Services;

namespace SalesHub.Workers;

/// <summary>
/// Campañas con video activas: dentro de la franja y los días elegidos, manda de a un lead,
/// repartiendo el tope del día en la franja con un espacio que varía ±40% (ver <see cref="VideoCampaignService.NextGap"/>).
/// El tope y el espaciado son por línea: varias campañas en el mismo número comparten el cupo, y desde el 21/12/2026
/// también con la línea outbound (ver <see cref="LinePacing"/>).
/// Si la línea se cae, espera; cuando no queda nadie pendiente, la campaña termina.
/// </summary>
public class VideoCampaignWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IConfiguration _config;
    private readonly ILogger<VideoCampaignWorker> _log;

    public VideoCampaignWorker(IServiceScopeFactory scopes, IConfiguration config, ILogger<VideoCampaignWorker> log)
    {
        _scopes = scopes; _config = config; _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Delay(TimeSpan.FromMinutes(2), ct);
        while (!ct.IsCancellationRequested)
        {
            try { await TickAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogError(ex, "VideoCampaignWorker tick failed"); }
            await Task.Delay(TimeSpan.FromMinutes(1), ct);
        }
    }

    private async Task TickAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var svc = scope.ServiceProvider.GetRequiredService<VideoCampaignService>();

        var active = await db.VideoCampaigns.Where(c => c.Status == VideoCampaignStatus.Active).ToListAsync(ct);
        var art = VideoCampaignService.ArtNow();
        foreach (var c in active)
        {
            if (!VideoCampaignService.InWindow(c, art)) continue;
            // Espaciado y tope por LÍNEA: dos campañas en el mismo número no se suman ni se pisan.
            if (await svc.LineLastSentAsync(c.InstanceName, ct) is { } last && DateTimeOffset.UtcNow - last < VideoCampaignService.NextGap(c, last)) continue;
            if (await svc.LineSentTodayAsync(c.InstanceName, ct) >= c.PerDay) continue;
            var byMail = c.Channel == VideoCampaign.EmailChannel;
            // Ritmo del NÚMERO (LinePacing): el tope del día suma el outbound de la misma línea, y entre un primer
            // contacto y el siguiente pasan al menos 20 min aunque el anterior haya sido del outbound.
            // Por mail no hay número de WhatsApp que cuidar: alcanza con su tope y su espaciado.
            if (!byMail)
            {
                var line = await db.EvolutionInstances.AsNoTracking().FirstOrDefaultAsync(i => i.InstanceName == c.InstanceName, ct);
                if (await LinePacing.FirstContactsTodayAsync(db, c.InstanceName, ct) >= LinePacing.DailyCap(line, _config)) continue;
                if (await LinePacing.LastFirstContactAsync(db, c.InstanceName, ct) is { } any && DateTimeOffset.UtcNow - any < LinePacing.MinGap(_config)) continue;
            }
            if (!byMail && await svc.LineProblemAsync(c.InstanceName, ct) is { } problem)
            {
                _log.LogDebug("Campaña con video {Name}: no manda ({Problem})", c.Name, problem);
                continue;
            }
            if (!await svc.SendNextAsync(c, ct))
            {
                c.Status = VideoCampaignStatus.Done;
                await db.SaveChangesAsync(ct);
                _log.LogInformation("Campaña con video {Name}: terminada", c.Name);
            }
        }
    }
}
