using System.Text.Json;
using MarketDataApp.Core.DTOs;
using MarketDataApp.Core.Interfaces;
using Microsoft.Extensions.Caching.Memory;

namespace MarketDataApp.Business.Services;

public class CotService : ICotService
{
    private readonly IMemoryCache _cache;
    private readonly HttpClient _httpClient;

    // Tüm scoped istekler ve arka plan servisi arasında paylaşılan atomik sürüm/tarih durumu
    private static int _cacheVersion = 1;
    private static DateTime _latestKnownReportDate = DateTime.MinValue;
    private static DateTime _lastProbeUtc = DateTime.MinValue;
    private static readonly SemaphoreSlim _probeLock = new(1, 1);

    private static readonly Dictionary<string, (string Code, string Name, string Group)> CftcContracts = new()
    {
        // DÖVİZLER
        { "EUR", ("099741", "EURO FX", "FX") },
        { "GBP", ("096742", "BRITISH POUND", "FX") },
        { "JPY", ("097741", "JAPANESE YEN", "FX") },
        { "AUD", ("232741", "AUSTRALIAN DOLLAR", "FX") },
        { "NZD", ("112741", "NEW ZEALAND DOLLAR", "FX") },
        { "CAD", ("090741", "CANADIAN DOLLAR", "FX") },
        { "CHF", ("092741", "SWISS FRANC", "FX") },
        { "USD", ("098662", "USD INDEX", "FX") },
        { "ZAR", ("122741", "SOUTH AFRICAN RAND", "FX") },
        { "MXN", ("095741", "MEXICAN PESO", "FX") },
        { "BRL", ("102741", "BRAZILIAN REAL", "FX") },

        // EMTİALAR
        { "CL", ("067651", "CRUDE OIL", "Commodity") },
        { "GC", ("088691", "GOLD", "Commodity") },
        { "SI", ("084691", "SILVER", "Commodity") },

        // TAHVİLLER
        { "ZB", ("020601", "30-YEAR U.S. TREASURY BONDS", "Bond") },
        { "ZN", ("043602", "10-YEAR U.S. TREASURY NOTES", "Bond") },
        { "ZF", ("044601", "5-YEAR U.S. TREASURY NOTES", "Bond") }
    };

    public CotService(IMemoryCache cache, HttpClient httpClient)
    {
        _cache = cache;
        _httpClient = httpClient;
    }

    private static readonly TimeSpan ReleaseStartEt = new(15, 30, 0);
    private static readonly TimeSpan ReleaseEndEt = new(19, 0, 0);

    private static TimeZoneInfo GetEasternTimeZone()
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(
                OperatingSystem.IsWindows() ? "Eastern Standard Time" : "America/New_York");
        }
        catch
        {
            return TimeZoneInfo.CreateCustomTimeZone(
                "ET-Fallback",
                TimeSpan.FromHours(-5),
                "Eastern Time (Fallback)",
                "Eastern Time (Fallback)");
        }
    }

    private static DateTime ConvertToEasternTime(DateTime utcNow)
    {
        return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), GetEasternTimeZone());
    }

    private static bool IsWeekendEt(DateTime utcNow)
    {
        var day = ConvertToEasternTime(utcNow).DayOfWeek;
        return day is DayOfWeek.Saturday or DayOfWeek.Sunday;
    }

    /// <summary>
    /// CFTC raporları ilgili haftanın Salı gününe tarihlenir ve normalde Cuma 15:30 ET'de yayımlanır.
    /// Verilen ET zamanına göre yayımlanmış olması beklenen en güncel raporun Salı tarihini döner.
    /// </summary>
    private static DateTime GetExpectedReportTuesdayEt(DateTime easternNow)
    {
        var d = easternNow.Date;
        return easternNow.DayOfWeek switch
        {
            DayOfWeek.Friday => easternNow.TimeOfDay >= ReleaseStartEt ? d.AddDays(-3) : d.AddDays(-10),
            DayOfWeek.Saturday => d.AddDays(-4),
            DayOfWeek.Sunday => d.AddDays(-5),
            DayOfWeek.Monday => d.AddDays(-6),
            DayOfWeek.Tuesday => d.AddDays(-7),
            DayOfWeek.Wednesday => d.AddDays(-8),
            DayOfWeek.Thursday => d.AddDays(-9),
            _ => d.AddDays(-7)
        };
    }

    private static bool IsCurrentWeekReportLoaded(DateTime utcNow)
    {
        if (_latestKnownReportDate == DateTime.MinValue)
        {
            return false;
        }

        // Salı günü ABD resmi tatiline denk gelirse CFTC veriyi Pazartesi tarihli yayımlar; 1 gün tolerans tanınır.
        var expectedTuesday = GetExpectedReportTuesdayEt(ConvertToEasternTime(utcNow));
        return _latestKnownReportDate.Date >= expectedTuesday.AddDays(-1);
    }

    /// <summary>
    /// CFTC normalde Cuma 15:30 ET'de rapor açıklar; ABD resmi tatillerinde ise Pazartesi/Salı gününe sarkabilir.
    /// Sadece gerçek yayın saatlerinde (Cuma, Pazartesi veya Salı 15:30–19:00 ET) true döner; hafta sonu kapalıdır.
    /// </summary>
    public static bool IsInReleaseOrHolidayWindowUtc(DateTime utcNow)
    {
        DateTime easternNow = ConvertToEasternTime(utcNow);
        if (easternNow.DayOfWeek is not (DayOfWeek.Friday or DayOfWeek.Monday or DayOfWeek.Tuesday))
        {
            return false;
        }

        var time = easternNow.TimeOfDay;
        return time >= ReleaseStartEt && time <= ReleaseEndEt;
    }

    private static DateTime GetNextReleaseWindowStartUtc(DateTime utcNow, bool isUpToDate)
    {
        var tz = GetEasternTimeZone();
        var easternNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utcNow, DateTimeKind.Utc), tz);
        DateTime targetEt;

        if (isUpToDate)
        {
            int daysUntilFriday = ((int)DayOfWeek.Friday - (int)easternNow.DayOfWeek + 7) % 7;
            if (daysUntilFriday == 0 && easternNow.TimeOfDay >= ReleaseStartEt)
            {
                daysUntilFriday = 7;
            }
            targetEt = easternNow.Date.AddDays(daysUntilFriday).Add(ReleaseStartEt);
        }
        else
        {
            targetEt = easternNow.Date.AddDays(7).Add(ReleaseStartEt);
            for (int offset = 0; offset <= 7; offset++)
            {
                var candidateDate = easternNow.Date.AddDays(offset);
                if (candidateDate.DayOfWeek is DayOfWeek.Friday or DayOfWeek.Monday or DayOfWeek.Tuesday)
                {
                    var candidateEt = candidateDate.Add(ReleaseStartEt);
                    if (candidateEt > easternNow)
                    {
                        targetEt = candidateEt;
                        break;
                    }
                }
            }
        }

        return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(targetEt, DateTimeKind.Unspecified), tz);
    }

    public static TimeSpan GetNextCheckDelay(DateTime utcNow)
    {
        if (_latestKnownReportDate == DateTime.MinValue)
        {
            return TimeSpan.FromMinutes(15);
        }

        bool isUpToDate = IsCurrentWeekReportLoaded(utcNow);
        if (!isUpToDate && IsInReleaseOrHolidayWindowUtc(utcNow))
        {
            return TimeSpan.FromMinutes(15);
        }

        var targetUtc = GetNextReleaseWindowStartUtc(utcNow, isUpToDate).AddMinutes(1);
        var wait = targetUtc - utcNow;
        if (wait < TimeSpan.FromMinutes(1))
        {
            return TimeSpan.FromMinutes(1);
        }

        var maxWait = TimeSpan.FromHours(6);
        return wait > maxWait ? maxWait : wait;
    }

    public CotStatusDto GetStatus()
    {
        var now = DateTime.UtcNow;
        bool isUpToDate = IsCurrentWeekReportLoaded(now);
        bool inWindow = !isUpToDate && IsInReleaseOrHolidayWindowUtc(now);
        var nextReleaseUtc = GetNextReleaseWindowStartUtc(now, isUpToDate);

        string refreshCadence = isUpToDate
            ? "Haftalık CFTC · Güncel"
            : inWindow
                ? "Yeni CFTC Raporu Bekleniyor"
                : _latestKnownReportDate == DateTime.MinValue
                    ? "Haftalık CFTC Takibi"
                    : "Haftalık CFTC · Yayın Bekleniyor";

        return new CotStatusDto
        {
            LatestReportDate = _latestKnownReportDate == DateTime.MinValue ? null : _latestKnownReportDate,
            LastCheckedUtc = _lastProbeUtc == DateTime.MinValue ? null : _lastProbeUtc,
            IsReleaseOrHolidayWindow = inWindow,
            IsUpToDate = isUpToDate,
            NextExpectedReleaseUtc = nextReleaseUtc,
            CacheVersion = Volatile.Read(ref _cacheVersion),
            RefreshCadence = refreshCadence
        };
    }

    private static bool ShouldSkipProbe(DateTime utcNow)
    {
        if (_latestKnownReportDate != DateTime.MinValue)
        {
            if (IsCurrentWeekReportLoaded(utcNow) || IsWeekendEt(utcNow))
            {
                return true;
            }
        }

        var minInterval = IsInReleaseOrHolidayWindowUtc(utcNow)
            ? TimeSpan.FromMinutes(10)
            : TimeSpan.FromHours(4);

        return (utcNow - _lastProbeUtc) < minInterval;
    }

    /// <summary>
    /// CFTC Socrata API'sine sadece tek satırlık (~60 byte) hafif bir tarih sorgusu atar.
    /// Haftanın güncel raporu zaten yüklüyse veya hafta sonuysa gereksiz istek atmaz.
    /// Yeni bir rapor tarihi tespit edilirse tüm COT önbelleğini anında geçersiz kılar (sürüm artırır).
    /// </summary>
    public async Task<bool> CheckAndRefreshIfNewReportAsync(bool forceCheck = false)
    {
        var now = DateTime.UtcNow;
        if (!forceCheck && ShouldSkipProbe(now))
        {
            return false;
        }

        await _probeLock.WaitAsync();
        try
        {
            now = DateTime.UtcNow;
            if (!forceCheck && ShouldSkipProbe(now))
            {
                return false;
            }

            _lastProbeUtc = now;

            DateTime? latestRemoteDate = await FetchLatestCftcReportDateAsync();
            if (!latestRemoteDate.HasValue)
            {
                return false;
            }

            if (_latestKnownReportDate == DateTime.MinValue)
            {
                _latestKnownReportDate = latestRemoteDate.Value;
                return false;
            }

            if (latestRemoteDate.Value > _latestKnownReportDate)
            {
                _latestKnownReportDate = latestRemoteDate.Value;
                Interlocked.Increment(ref _cacheVersion);
                return true;
            }

            return false;
        }
        finally
        {
            _probeLock.Release();
        }
    }

    private async Task<DateTime?> FetchLatestCftcReportDateAsync()
    {
        try
        {
            // Referans kontrat (EUR - 099741) üzerinden en güncel rapor tarihini sorgula (~60 byte)
            const string probeUrl =
                "https://publicreporting.cftc.gov/resource/6dca-aqww.json?$select=report_date_as_yyyy_mm_dd&$where=cftc_contract_market_code='099741'&$order=report_date_as_yyyy_mm_dd%20DESC&$limit=1";

            string response = await _httpClient.GetStringAsync(probeUrl);
            using var doc = JsonDocument.Parse(response);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
            {
                return null;
            }

            if (doc.RootElement[0].TryGetProperty("report_date_as_yyyy_mm_dd", out var dateProp) &&
                DateTime.TryParse(dateProp.GetString(), out var parsedDate))
            {
                return parsedDate.Date;
            }
        }
        catch
        {
            // Ağ hatasında mevcut önbelleği koru
        }

        return null;
    }

    public async Task<List<CotAnalysisDto>> GetCotOverviewAsync(int weeksAgo = 0)
    {
        // Render gibi ücretsiz sunucularda uyku sonrası gelen ilk istekte dahi yeni rapor varsa yakala
        await CheckAndRefreshIfNewReportAsync(forceCheck: false);

        int version = Volatile.Read(ref _cacheVersion);
        string cacheKey = $"COT_DATA_OVERVIEW_v{version}_{weeksAgo}";

        return await _cache.GetOrCreateAsync(cacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(7);

            // Tüm 17 kontratın ham geçmişini paralel ve sürüm bazlı önbellekten çek (Zaman Makinesi anlık çalışır!)
            var semaphore = new SemaphoreSlim(6);
            var tasks = CftcContracts.Select(async kvp =>
            {
                await semaphore.WaitAsync();
                try
                {
                    var historyWeeklyNet = await GetCachedContractHistoryAsync(version, kvp.Value.Code);
                    if (historyWeeklyNet.Count == 0) return null;

                    int targetIndex = historyWeeklyNet.Count - 1 - weeksAgo;
                    if (targetIndex < 0) return null;

                    long currentNet = historyWeeklyNet[targetIndex].Net;
                    long previousNet = targetIndex > 0 ? historyWeeklyNet[targetIndex - 1].Net : currentNet;
                    int weeklyChange = (int)(currentNet - previousNet);

                    var validHistory = historyWeeklyNet.Take(targetIndex + 1).Select(x => x.Net).ToList();

                    var net6m = validHistory.TakeLast(Math.Min(26, validHistory.Count)).ToList();
                    var net12m = validHistory.TakeLast(Math.Min(52, validHistory.Count)).ToList();
                    var net24m = validHistory.TakeLast(Math.Min(104, validHistory.Count)).ToList();
                    var net48m = validHistory.TakeLast(Math.Min(208, validHistory.Count)).ToList();

                    return new CotAnalysisDto
                    {
                        Currency = kvp.Key,
                        ContractName = kvp.Value.Name,
                        Group = kvp.Value.Group,
                        ReportDate = historyWeeklyNet[targetIndex].Date,
                        CurrentNetPosition = currentNet,
                        WeeklyChange = weeklyChange,
                        SixMonth = CalculateMetrics(currentNet, net6m),
                        OneYear = CalculateMetrics(currentNet, net12m),
                        TwoYear = CalculateMetrics(currentNet, net24m),
                        FourYear = CalculateMetrics(currentNet, net48m)
                    };
                }
                finally
                {
                    semaphore.Release();
                }
            });

            var resolved = await Task.WhenAll(tasks);
            var list = resolved.Where(x => x != null).Cast<CotAnalysisDto>().ToList();

            if (weeksAgo == 0 && list.Count > 0)
            {
                var maxDate = list.Max(x => x.ReportDate).Date;
                if (maxDate > _latestKnownReportDate)
                {
                    _latestKnownReportDate = maxDate;
                }
            }

            return list;
        }) ?? new List<CotAnalysisDto>();
    }

    private async Task<List<(DateTime Date, long Net)>> GetCachedContractHistoryAsync(int version, string cftcCode)
    {
        return await _cache.GetOrCreateAsync($"COT_RAW_v{version}_{cftcCode}", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(7);
            var data = await FetchCftcSocrataDataAsync(cftcCode);
            return data.OrderBy(x => x.Date).ToList();
        }) ?? new List<(DateTime Date, long Net)>();
    }

    private async Task<List<(DateTime Date, long Net)>> FetchCftcSocrataDataAsync(string cftcCode)
    {
        try
        {
            string url = $"https://publicreporting.cftc.gov/resource/6dca-aqww.json?$where=cftc_contract_market_code='{cftcCode}'&$order=report_date_as_yyyy_mm_dd DESC&$limit=300";
            string response = await _httpClient.GetStringAsync(url);
            using var doc = JsonDocument.Parse(response);

            var list = new List<(DateTime Date, long Net)>();
            foreach (var element in doc.RootElement.EnumerateArray())
            {
                if (element.TryGetProperty("comm_positions_long_all", out var longProp) &&
                    element.TryGetProperty("comm_positions_short_all", out var shortProp) &&
                    element.TryGetProperty("report_date_as_yyyy_mm_dd", out var dateProp))
                {
                    if (long.TryParse(longProp.GetString(), out long cLong) &&
                        long.TryParse(shortProp.GetString(), out long cShort) &&
                        DateTime.TryParse(dateProp.GetString(), out DateTime date))
                    {
                        list.Add((date, cLong - cShort));
                    }
                }
            }
            return list;
        }
        catch { return new List<(DateTime, long)>(); }
    }

    private static CotPeriodMetrics CalculateMetrics(long current, List<long> history)
    {
        if (history.Count <= 1)
            return new CotPeriodMetrics { MinNet = current, MaxNet = current, IndexScore = 50.0, Bias = "Nötr" };

        long min = history.Min();
        long max = history.Max();
        double score = (max == min) ? 50.0 : ((double)(current - min) / (max - min)) * 100.0;
        score = Math.Clamp(score, 0.0, 100.0);

        string bias = score switch
        {
            >= 75 => "Güçlü Yükseliş",
            >= 55 => "Yükseliş",
            <= 25 => "Güçlü Düşüş",
            <= 45 => "Düşüş",
            _ => "Nötr"
        };

        return new CotPeriodMetrics { MinNet = min, MaxNet = max, IndexScore = Math.Round(score, 1), Bias = bias };
    }

    public async Task<List<CotHistoryDto>> GetCotHistoryAsync(string currency)
    {
        string key = currency.ToUpperInvariant();
        if (!CftcContracts.TryGetValue(key, out var contract)) return new List<CotHistoryDto>();

        await CheckAndRefreshIfNewReportAsync(forceCheck: false);
        int version = Volatile.Read(ref _cacheVersion);

        return await _cache.GetOrCreateAsync($"COT_HISTORY_v{version}_{key}", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(7);
            var rawData = await GetCachedContractHistoryAsync(version, contract.Code);
            return rawData.Select(x => new CotHistoryDto
            {
                Time = x.Date.ToString("yyyy-MM-dd"),
                Value = x.Net
            }).ToList();
        }) ?? new List<CotHistoryDto>();
    }

    private (string Pair, string Bias) GetStandardPair(string strong, string weak)
    {
        var hierarchy = new List<string> { "EUR", "GBP", "AUD", "NZD", "USD", "CAD", "CHF", "JPY", "ZAR", "MXN", "BRL" };
        int strongIdx = hierarchy.IndexOf(strong);
        int weakIdx = hierarchy.IndexOf(weak);

        if (strongIdx == -1 || weakIdx == -1) return ($"{strong}{weak}", "LONG");
        if (strongIdx < weakIdx) return ($"{strong}{weak}", "LONG");
        else return ($"{weak}{strong}", "SHORT");
    }

    private async Task<(double Entry, double Exit, string EntryDateStr, string ExitDateStr)> GetHistoricalPricesAsync(string pair, DateTime reportDate)
    {
        string yahooSymbol = $"{pair}=X";
        var chartData = await _cache.GetOrCreateAsync($"YAHOO_5Y_OHLC_{yahooSymbol}", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(12);
            string url = $"https://query1.finance.yahoo.com/v8/finance/chart/{yahooSymbol}?interval=1d&range=5y";

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("User-Agent", "Mozilla/5.0");
            var response = await _httpClient.SendAsync(request);
            var json = await response.Content.ReadAsStringAsync();

            using var doc = JsonDocument.Parse(json);
            var result = doc.RootElement.GetProperty("chart").GetProperty("result")[0];
            var timestamps = result.GetProperty("timestamp").EnumerateArray().Select(x => x.GetInt64()).ToList();
            var quote = result.GetProperty("indicators").GetProperty("quote")[0];
            var opens = quote.GetProperty("open").EnumerateArray().ToList();
            var closes = quote.GetProperty("close").EnumerateArray().ToList();

            var prices = new Dictionary<DateTime, (double Open, double Close)>();
            for (int i = 0; i < timestamps.Count; i++)
            {
                if (closes[i].ValueKind == JsonValueKind.Number && opens[i].ValueKind == JsonValueKind.Number)
                {
                    var date = DateTimeOffset.FromUnixTimeSeconds(timestamps[i]).UtcDateTime.Date;
                    prices[date] = (opens[i].GetDouble(), closes[i].GetDouble());
                }
            }
            return prices;
        }) ?? new Dictionary<DateTime, (double Open, double Close)>();

        DateTime tradeMonday = reportDate.Date;
        int daysUntilMonday = ((int)DayOfWeek.Monday - (int)tradeMonday.DayOfWeek + 7) % 7;
        if (daysUntilMonday == 0) daysUntilMonday = 7;
        tradeMonday = tradeMonday.AddDays(daysUntilMonday);
        DateTime tradeFriday = tradeMonday.AddDays(4);

        while (!chartData.ContainsKey(tradeMonday) && tradeMonday <= tradeFriday) tradeMonday = tradeMonday.AddDays(1);
        while (!chartData.ContainsKey(tradeFriday) && tradeFriday >= tradeMonday) tradeFriday = tradeFriday.AddDays(-1);

        double entryPrice = chartData.ContainsKey(tradeMonday) ? chartData[tradeMonday].Open : 0;
        double exitPrice = chartData.ContainsKey(tradeFriday) ? chartData[tradeFriday].Close : 0;

        return (entryPrice, exitPrice, SeasonalityService.FormatTurkishShortDate(tradeMonday), SeasonalityService.FormatTurkishShortDate(tradeFriday));
    }

    public async Task<List<BacktestResultDto>> RunBacktestAsync(int weeksToTest = 10)
    {
        var results = new List<BacktestResultDto>();

        for (int w = 1; w <= weeksToTest; w++)
        {
            var weeklyData = await GetCotOverviewAsync(w);
            if (weeklyData == null || weeklyData.Count == 0) continue;

            var fxData = weeklyData.Where(x => x.Group == "FX").ToList();
            if (fxData.Count < 2) continue;

            var sortedData = fxData.OrderByDescending(x => x.SixMonth.IndexScore)
                                   .ThenByDescending(x => x.OneYear.IndexScore)
                                   .ThenByDescending(x => x.TwoYear.IndexScore)
                                   .ThenByDescending(x => x.FourYear.IndexScore)
                                   .ToList();

            var strongest = sortedData.First();
            var weakest = sortedData.Last();

            var (pair, bias) = GetStandardPair(strongest.Currency, weakest.Currency);
            var (entryPrice, exitPrice, entryDateStr, exitDateStr) = await GetHistoricalPricesAsync(pair, strongest.ReportDate);

            if (entryPrice > 0 && exitPrice > 0)
            {
                double rawReturn = ((exitPrice - entryPrice) / entryPrice) * 100;
                double finalReturn = bias == "LONG" ? rawReturn : -rawReturn;

                results.Add(new BacktestResultDto
                {
                    WeeksAgo = w,
                    ReportDate = SeasonalityService.FormatTurkishShortDate(strongest.ReportDate, includeYear: true),
                    TradePeriod = $"{entryDateStr} - {exitDateStr}",
                    Strongest = strongest.Currency,
                    Weakest = weakest.Currency,
                    Pair = pair,
                    Bias = bias,
                    EntryPrice = Math.Round(entryPrice, 4),
                    ExitPrice = Math.Round(exitPrice, 4),
                    ReturnPct = Math.Round(finalReturn, 2),
                    IsSuccess = finalReturn > 0
                });
            }
        }
        return results;
    }
}
