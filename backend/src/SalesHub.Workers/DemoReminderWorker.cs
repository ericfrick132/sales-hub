using SalesHub.Infrastructure.Persistence;
using SalesHub.Infrastructure.Services;

namespace SalesHub.Workers;

/// <summary>
/// Cada minuto manda los recordatorios de demo que tocan (1 hora y 10 minutos antes, solo demos con Meet):
/// ver <see cref="DemoReminderService"/>. Flag de runtime 'demo-reminders' (arranca prendido; se pisa con
/// Workers:DemoRemindersAutoStart).
/// </summary>
public class DemoReminderWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IConfiguration _config;
    private readonly ILogger<DemoReminderWorker> _log;

    public DemoReminderWorker(IServiceScopeFactory scopes, IConfiguration config, ILogger<DemoReminderWorker> log)
    {
        _scopes = scopes; _config = config; _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _log.LogInformation("DemoReminderWorker started (cada 1 min)");
        await Task.Delay(TimeSpan.FromSeconds(45), ct);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var fallback = _config.GetValue<bool?>("Workers:DemoRemindersAutoStart") ?? true;
                if (await db.IsFlagOnAsync("demo-reminders", fallback, ct))
                    await scope.ServiceProvider.GetRequiredService<DemoReminderService>().RunAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogError(ex, "DemoReminderWorker tick failed"); }
            await Task.Delay(TimeSpan.FromMinutes(1), ct);
        }
    }
}
