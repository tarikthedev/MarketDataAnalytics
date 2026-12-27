using MarketDataApp.Business.Services;
using MarketDataApp.Core.Interfaces;

namespace MarketDataApp.Presentation.Services;

/// <summary>
/// CFTC COT raporlarını yayın takvimine duyarlı şekilde takip eder.
/// Haftanın güncel raporu yüklendiğinde kontrolü durdurur ve hafta sonları istek atmaz;
/// yalnızca rapor beklenen Cuma/Pazartesi/Salı 15:30–19:00 ET yayın pencerelerinde 15 dakikada bir
/// tek satırlık hafif tarih kontrolü yapar.
/// </summary>
public class CotRefreshBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<CotRefreshBackgroundService> _logger;

    public CotRefreshBackgroundService(
        IServiceScopeFactory scopeFactory,
        ILogger<CotRefreshBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Uygulama açılışında başlangıç yükünü engellemek için kısa bekleme
        await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var cotService = scope.ServiceProvider.GetRequiredService<ICotService>();

                bool updated = await cotService.CheckAndRefreshIfNewReportAsync(forceCheck: false);
                if (updated)
                {
                    _logger.LogInformation("Yeni CFTC COT raporu tespit edildi! Önbellek yenileniyor...");
                    await cotService.GetCotOverviewAsync(0);
                    _logger.LogInformation("Yeni CFTC COT raporu önbelleğe başarıyla yüklendi.");
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "COT otomatik kontrol sırasında geçici hata oluştu.");
            }

            var delay = CotService.GetNextCheckDelay(DateTime.UtcNow);

            try
            {
                await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
