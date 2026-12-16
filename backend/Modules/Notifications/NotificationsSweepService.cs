namespace TecnmInventario.Api.Modules.Notifications;

/// <summary>
/// Tarea en segundo plano (BackgroundService de .NET, sin librerías extra):
/// al arrancar y luego cada hora ejecuta el revisor de avisos por tiempo.
/// </summary>
public sealed class NotificationsSweepService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<NotificationsSweepService> _logger;

    public NotificationsSweepService(
        IServiceScopeFactory scopeFactory,
        ILogger<NotificationsSweepService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var sweep = scope.ServiceProvider.GetRequiredService<NotificationsSweep>();
                var created = await sweep.RunOnceAsync(DateTimeOffset.UtcNow, stoppingToken);
                if (created > 0)
                    _logger.LogInformation("Revisor de avisos: {Count} aviso(s) creados.", created);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // Un fallo (p. ej. BD caída) no debe tumbar la API: se reintenta en la siguiente pasada.
                _logger.LogError(ex, "Falló el revisor de avisos.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
