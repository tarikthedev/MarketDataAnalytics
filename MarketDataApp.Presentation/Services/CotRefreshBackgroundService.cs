using MarketDataApp.Business.Services;
using MarketDataApp.Core.Interfaces;

namespace MarketDataApp.Presentation.Services;

/// <summary>
/// CFTC COT raporlarını periyodik olarak takip eder.
/// Normal yayın (Cuma 15:30 ET) ve ABD resmi tatili kaynaklı Pazartesi/Salı sarkmalarında
/// 15 dakikada bir tek satırlık hafif tarih kontrolü yapar; yeni rapor çıktığı anda önbelleği yeniler.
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

                bool updated = await cotService.CheckAndRefreshIfNewReportAsync(forceCheck: true);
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

            // Cuma 15:00 ET - Salı 19:00 ET arası (normal yayın + tatil sarkma penceresi) 15 dk, diğer günler 2 saat
            var delay = CotService.IsInReleaseOrHolidayWindowUtc(DateTime.UtcNow)
                ? TimeSpan.FromMinutes(15)
                : TimeSpan.FromHours(2);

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
