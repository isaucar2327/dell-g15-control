using G15Control.Service.Ipc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace G15Control.Service.Services;

public sealed class G15BackgroundService : BackgroundService
{
    private readonly ILogger<G15BackgroundService> _logger;
    private readonly ControlEngine _engine;
    private readonly NamedPipeIpcServer _ipc;

    public G15BackgroundService(
        ILogger<G15BackgroundService> logger,
        ControlEngine engine,
        NamedPipeIpcServer ipc)
    {
        _logger = logger;
        _engine = engine;
        _ipc = ipc;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("G15ControlService başlatılıyor...");
        _engine.Initialize();

        Task ipcTask = _ipc.RunAsync(stoppingToken);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                _engine.TickSafetyAndTelemetry();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal service shutdown
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "G15ControlService ana döngüsünde kritik hata -> Fail-Safe tetikleniyor.");
            _engine.ApplyShutdownFailSafe();
            throw;
        }
        finally
        {
            try { await ipcTask.ConfigureAwait(false); } catch { /* ignore on stop */ }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogWarning("G15ControlService durduruluyor -> ana döngü sonlandırılıp BIOS Auto (0xA0) fail-safe uygulanıyor.");
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        _engine.ApplyShutdownFailSafe();
    }
}
