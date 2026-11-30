using SalesHub.Infrastructure.Services.Outbound;

namespace SalesHub.Workers;

/// <summary>
/// Piloto automático del outbound (Leads → Buscar, hoy EFCloud): cada 5 minutos le da una pasada a cada app con el
/// piloto prendido. Si la reserva de leads para la línea no alcanza, hace UNA búsqueda en Places (rubro del
/// nomenclador de ARCA × ciudad, elegidos por lo que viene rindiendo). El tope por día, el horario y el espaciado
/// los aplica <see cref="ProspectAutopilotService"/>.
/// </summary>
public class ProspectAutopilotWorker : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(5);
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<ProspectAutopilotWorker> _log;

    public ProspectAutopilotWorker(IServiceScopeFactory scopes, ILogger<ProspectAutopilotWorker> log)
    {
        _scopes = scopes; _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _log.LogInformation("ProspectAutopilotWorker started (cada {Min} min)", Every.TotalMinutes);
        await Task.Delay(TimeSpan.FromMinutes(3), ct);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<ProspectAutopilotService>().TickAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) { _log.LogError(ex, "ProspectAutopilotWorker tick failed"); }
            await Task.Delay(Every, ct);
        }
    }
}
