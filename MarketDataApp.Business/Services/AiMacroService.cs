using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using MarketDataApp.Core.DTOs;
using MarketDataApp.Core.Interfaces;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;

namespace MarketDataApp.Business.Services;

public class AiMacroService
{
    private readonly HttpClient _httpClient;
    private readonly SqueezeService _squeezeService;
    private readonly SeasonalityService _seasonalityService;
    private readonly IMarketService _marketService;
    private readonly ICotService _cotService;
    private readonly IMemoryCache _cache;
    private readonly IConfiguration _configuration;

    public AiMacroService(
        HttpClient httpClient,
        SqueezeService squeezeService,
        SeasonalityService seasonalityService,
        IMarketService marketService,
        ICotService cotService,
        IMemoryCache cache,
        IConfiguration configuration)
    {
        _httpClient = httpClient;
        _squeezeService = squeezeService;
        _seasonalityService = seasonalityService;
        _marketService = marketService;
        _cotService = cotService;
        _cache = cache;
        _configuration = configuration;
    }

    private static readonly HashSet<string> TrackedCalendarCurrencies = new(StringComparer.OrdinalIgnoreCase)
    {
        "USD", "EUR", "GBP", "JPY", "CAD", "AUD", "NZD", "CHF", "CNY", "TRY"
    };

    private static readonly Dictionary<string, string> CountryToCurrency = new(StringComparer.OrdinalIgnoreCase)
    {
        ["US"] = "USD", ["EU"] = "EUR", ["GB"] = "GBP", ["JP"] = "JPY",
        ["CA"] = "CAD", ["AU"] = "AUD", ["NZ"] = "NZD", ["CH"] = "CHF",
        ["CN"] = "CNY", ["TR"] = "TRY"
    };

    // 1. EKONOMİK TAKVİM (BU HAFTA + SONRAKİ HAFTA — FXStreet Primary + TradingView & ForexFactory Fallback)
    public async Task<TwoWeekCalendarResponse> GetTwoWeekCalendarAsync(bool includeMedium = false)
    {
        var allEvents = await GetCachedTwoWeekRawEventsAsync();

        var (thisMonday, nextMonday) = GetThisAndNextWeekMondaysUtc();
        var filtered = allEvents.Events
            .Where(e => e.Impact == "Holiday" || (includeMedium
                ? (e.Impact == "High" || e.Impact == "Medium")
                : e.Impact == "High"))
            .OrderBy(e => e.Impact == "Holiday" ? 0 : 1)
            .ThenBy(e => e.DateUtc)
            .ToList();

        return new TwoWeekCalendarResponse
        {
            ThisWeekStart = thisMonday.ToString("yyyy-MM-dd"),
            NextWeekStart = nextMonday.ToString("yyyy-MM-dd"),
            ThisWeekRange = $"{SeasonalityService.FormatTurkishShortDate(thisMonday)} - {SeasonalityService.FormatTurkishShortDate(thisMonday.AddDays(4), includeYear: true)}",
            NextWeekRange = $"{SeasonalityService.FormatTurkishShortDate(nextMonday)} - {SeasonalityService.FormatTurkishShortDate(nextMonday.AddDays(4), includeYear: true)}",
            Source = allEvents.Source,
            ThisWeek = filtered.Where(e => e.WeekType == "this_week").ToList(),
            NextWeek = filtered.Where(e => e.WeekType == "next_week").ToList()
        };
    }

    public async Task<List<CalendarEvent>> GetUpcomingHighImpactEventsAsync(string symbol)
    {
        var currencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (symbol.Length >= 3) currencies.Add(symbol.Substring(0, 3));
        if (symbol.Length >= 6) currencies.Add(symbol.Substring(3, 3));
        if (currencies.Contains("XAU") || currencies.Contains("XAG") || currencies.Contains("BTC"))
        {
            currencies.Add("USD");
        }

        var calendar = await GetTwoWeekCalendarAsync(includeMedium: false);
        var nowUtc = DateTime.UtcNow.AddMinutes(-15);

        return calendar.ThisWeek
            .Concat(calendar.NextWeek)
            .Where(e =>
                e.Impact == "High" &&
                currencies.Contains(e.Country) &&
                DateTimeOffset.TryParse(e.DateUtc, out var eventTime) &&
                eventTime.UtcDateTime >= nowUtc)
            .OrderBy(e => e.DateUtc)
            .ToList();
    }

    // GENEL TAKVİM İÇİN (geriye dönük uyumluluk)
    public async Task<List<CalendarEvent>> GetAllHighImpactEventsAsync()
    {
        var calendar = await GetTwoWeekCalendarAsync(includeMedium: false);
        return calendar.ThisWeek.Concat(calendar.NextWeek).ToList();
    }

    private static (DateTime ThisMonday, DateTime NextMonday) GetThisAndNextWeekMondaysUtc()
    {
        DateTime todayUtc = DateTime.UtcNow.Date;
        int diff = (7 + (todayUtc.DayOfWeek - DayOfWeek.Monday)) % 7;
        DateTime thisMonday = todayUtc.AddDays(-diff);
        DateTime nextMonday = thisMonday.AddDays(7);
        return (thisMonday, nextMonday);
    }

    private async Task<(string Source, List<CalendarEvent> Events)> GetCachedTwoWeekRawEventsAsync()
    {
        var (thisMonday, nextMonday) = GetThisAndNextWeekMondaysUtc();
        string cacheKey = $"CALENDAR_2W_V2_{thisMonday:yyyyMMdd}";

        return await _cache.GetOrCreateAsync(cacheKey, async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(3);

            DateTime rangeStart = thisMonday;
            DateTime rangeEnd = nextMonday.AddDays(6).AddHours(23).AddMinutes(59).AddSeconds(59);

            // 1. Bu Hafta için birincil kaynak: Forex Factory resmi JSON beslemesi (etki dereceleri Forex Factory ile birebir)
            var ffThisWeek = await TryFetchFromForexFactoryJsonAsync();

            // 2. Sonraki Hafta (ve FF erişilemezse Bu Hafta) için FXStreet Calendar API + TradingView Fallback
            var fxAll = await TryFetchFromFxStreetAsync(rangeStart, rangeEnd, nextMonday);
            if (fxAll.Count == 0)
            {
                fxAll = await TryFetchFromTradingViewAsync(rangeStart, rangeEnd, nextMonday);
            }

            if (ffThisWeek.Count > 0)
            {
                var nextWeekOnly = fxAll.Where(e => e.WeekType == "next_week").ToList();
                var merged = ffThisWeek.Concat(nextWeekOnly).ToList();
                string src = nextWeekOnly.Count > 0
                    ? "Forex Factory (Bu Hafta) • FXStreet (Sonraki Hafta)"
                    : "Forex Factory";
                return (src, merged);
            }

            if (fxAll.Count > 0)
            {
                return ("FXStreet Calendar", fxAll);
            }

            var ffXml = await TryFetchFromForexFactoryXmlAsync();
            return ("Forex Factory", ffXml);
        });
    }

    private async Task<List<CalendarEvent>> TryFetchFromForexFactoryJsonAsync()
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://nfs.faireconomy.media/ff_calendar_thisweek.json");
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");

            using var res = await _httpClient.SendAsync(req);
            if (!res.IsSuccessStatusCode) return new List<CalendarEvent>();

            string json = await res.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return new List<CalendarEvent>();

            var events = new List<CalendarEvent>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                string rawImpact = item.TryGetProperty("impact", out var impProp) ? (impProp.GetString() ?? "") : "";
                string impact = rawImpact switch
                {
                    "High" => "High",
                    "Medium" => "Medium",
                    "Holiday" => "Holiday",
                    _ => ""
                };
                if (string.IsNullOrEmpty(impact)) continue;

                string country = item.TryGetProperty("country", out var curProp) ? (curProp.GetString() ?? "") : "";
                if (!TrackedCalendarCurrencies.Contains(country)) continue;

                string dateStr = item.TryGetProperty("date", out var dtProp) ? (dtProp.GetString() ?? "") : "";
                if (!DateTimeOffset.TryParse(dateStr, out var dto)) continue;

                DateTime utcDt = dto.UtcDateTime;
                bool isHoliday = impact == "Holiday";

                events.Add(new CalendarEvent
                {
                    Title = item.TryGetProperty("title", out var titleProp) ? (titleProp.GetString() ?? "").Trim() : "",
                    Country = country.ToUpperInvariant(),
                    DateUtc = utcDt.ToString("O"),
                    // Tatil günleri için takvim gününü sabit sakla (YYYY-MM-DD); saat dilimi kaymasından etkilenmesin
                    Date = isHoliday ? dto.Date.ToString("yyyy-MM-dd") : utcDt.AddHours(3).ToString("yyyy-MM-dd"),
                    Time = isHoliday ? "Tüm Gün" : utcDt.AddHours(3).ToString("HH:mm"),
                    Impact = impact,
                    Forecast = item.TryGetProperty("forecast", out var fProp) ? (fProp.GetString() ?? "") : "",
                    Previous = item.TryGetProperty("previous", out var pProp) ? (pProp.GetString() ?? "") : "",
                    Actual = item.TryGetProperty("actual", out var aProp) ? (aProp.GetString() ?? "") : "",
                    WeekType = "this_week"
                });
            }

            return events;
        }
        catch
        {
            return new List<CalendarEvent>();
        }
    }

    private static DateTime GetHolidayLocalDate(DateTime utcDt, string currency)
    {
        // FXStreet tüm gün tatillerini ülkenin yerel gece yarısının UTC karşılığı olarak döner
        // (ör. NZD 1 Ocak -> 31 Ara 12:00Z, EUR 1 Ocak -> 31 Ara 22:00Z).
        double offsetHours = currency.ToUpperInvariant() switch
        {
            "NZD" => 12.5,
            "AUD" => 10.5,
            "JPY" => 9.0,
            "CNY" => 8.0,
            "TRY" => 3.0,
            "EUR" => 2.0,
            "CHF" => 2.0,
            "GBP" => 1.0,
            "USD" => -4.0,
            "CAD" => -4.0,
            _ => 0.0
        };
        return utcDt.AddHours(offsetHours).Date;
    }

    private async Task<List<CalendarEvent>> TryFetchFromFxStreetAsync(DateTime fromUtc, DateTime toUtc, DateTime nextMondayUtc)
    {
        try
        {
            string url = $"https://calendar-api.fxstreet.com/en/api/v1/eventDates/{fromUtc:yyyy-MM-ddTHH:mm:ssZ}/{toUtc:yyyy-MM-ddTHH:mm:ssZ}";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            req.Headers.TryAddWithoutValidation("Origin", "https://www.fxstreet.com");
            req.Headers.TryAddWithoutValidation("Referer", "https://www.fxstreet.com/");

            using var res = await _httpClient.SendAsync(req);
            if (!res.IsSuccessStatusCode) return new List<CalendarEvent>();

            string json = await res.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return new List<CalendarEvent>();

            var events = new List<CalendarEvent>();
            var seenHolidays = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                bool isAllDay = item.TryGetProperty("isAllDay", out var allDayProp) && allDayProp.ValueKind == JsonValueKind.True;
                string volatility = item.TryGetProperty("volatility", out var volProp) ? (volProp.GetString() ?? "") : "";
                string name = item.TryGetProperty("name", out var nameProp) ? (nameProp.GetString() ?? "").Trim() : "";

                string impact = volatility.ToUpperInvariant() switch
                {
                    "HIGH" => "High",
                    "MEDIUM" => "Medium",
                    _ => isAllDay ? "Holiday" : ""
                };
                if (string.IsNullOrEmpty(impact)) continue;

                string currency = item.TryGetProperty("currencyCode", out var curProp) ? (curProp.GetString() ?? "") : "";
                if (!TrackedCalendarCurrencies.Contains(currency)) continue;

                string dateUtcStr = item.TryGetProperty("dateUtc", out var dtProp) ? (dtProp.GetString() ?? "") : "";
                if (!DateTimeOffset.TryParse(dateUtcStr, out var dto)) continue;

                DateTime utcDt = dto.UtcDateTime;
                DateTime trtDt = utcDt.AddHours(3);
                string unit = item.TryGetProperty("unit", out var unitProp) ? (unitProp.GetString() ?? "") : "";

                DateTime effectiveDate = isAllDay ? GetHolidayLocalDate(utcDt, currency) : trtDt.Date;

                // Aynı gün ve para birimi için tekrarlanan tatil kayıtlarını tekilleştir
                if (impact == "Holiday")
                {
                    string holidayKey = $"{effectiveDate:yyyy-MM-dd}|{currency}|{name}";
                    if (!seenHolidays.Add(holidayKey)) continue;
                }

                events.Add(new CalendarEvent
                {
                    Title = name,
                    Country = currency.ToUpperInvariant(),
                    DateUtc = utcDt.ToString("O"),
                    Date = effectiveDate.ToString("yyyy-MM-dd"),
                    Time = isAllDay ? "Tüm Gün" : trtDt.ToString("HH:mm"),
                    Impact = impact,
                    Forecast = isAllDay ? "" : FormatNumericValue(item, "consensus", unit),
                    Previous = isAllDay ? "" : FormatNumericValue(item, "previous", unit),
                    Actual = isAllDay ? "" : FormatNumericValue(item, "actual", unit),
                    WeekType = effectiveDate >= nextMondayUtc.Date ? "next_week" : "this_week"
                });
            }

            return events;
        }
        catch
        {
            return new List<CalendarEvent>();
        }
    }

    private async Task<List<CalendarEvent>> TryFetchFromTradingViewAsync(DateTime fromUtc, DateTime toUtc, DateTime nextMondayUtc)
    {
        try
        {
            string url = $"https://economic-calendar.tradingview.com/events?from={fromUtc:yyyy-MM-ddTHH:mm:ss.000Z}&to={toUtc:yyyy-MM-ddTHH:mm:ss.000Z}&countries=US,EU,GB,JP,CA,AU,NZ,CH,CN,TR";
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            req.Headers.TryAddWithoutValidation("Origin", "https://www.tradingview.com");
            req.Headers.TryAddWithoutValidation("Referer", "https://www.tradingview.com/");

            using var res = await _httpClient.SendAsync(req);
            if (!res.IsSuccessStatusCode) return new List<CalendarEvent>();

            string json = await res.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("result", out var resultArr) || resultArr.ValueKind != JsonValueKind.Array)
                return new List<CalendarEvent>();

            var events = new List<CalendarEvent>();
            foreach (var item in resultArr.EnumerateArray())
            {
                int imp = item.TryGetProperty("importance", out var impProp) && impProp.ValueKind == JsonValueKind.Number
                    ? impProp.GetInt32()
                    : -1;
                string impact = imp >= 1 ? "High" : (imp == 0 ? "Medium" : "");
                if (string.IsNullOrEmpty(impact)) continue;

                string currency = item.TryGetProperty("currency", out var curProp) ? (curProp.GetString() ?? "") : "";
                if (string.IsNullOrEmpty(currency) && item.TryGetProperty("country", out var cntProp))
                {
                    CountryToCurrency.TryGetValue(cntProp.GetString() ?? "", out currency!);
                }
                if (string.IsNullOrEmpty(currency) || !TrackedCalendarCurrencies.Contains(currency)) continue;

                string dateStr = item.TryGetProperty("date", out var dtProp) ? (dtProp.GetString() ?? "") : "";
                if (!DateTimeOffset.TryParse(dateStr, out var dto)) continue;

                DateTime utcDt = dto.UtcDateTime;
                DateTime trtDt = utcDt.AddHours(3);
                string unit = item.TryGetProperty("unit", out var unitProp) ? (unitProp.GetString() ?? "") : "";

                events.Add(new CalendarEvent
                {
                    Title = item.TryGetProperty("title", out var titleProp) ? (titleProp.GetString() ?? "") : "",
                    Country = currency.ToUpperInvariant(),
                    DateUtc = utcDt.ToString("O"),
                    Date = trtDt.ToString("MM-dd-yyyy"),
                    Time = trtDt.ToString("HH:mm"),
                    Impact = impact,
                    Forecast = FormatNumericValue(item, "forecast", unit),
                    Previous = FormatNumericValue(item, "previous", unit),
                    Actual = FormatNumericValue(item, "actual", unit),
                    WeekType = utcDt.Date >= nextMondayUtc.Date ? "next_week" : "this_week"
                });
            }

            return events;
        }
        catch
        {
            return new List<CalendarEvent>();
        }
    }

    private async Task<List<CalendarEvent>> TryFetchFromForexFactoryXmlAsync()
    {
        try
        {
            var response = await _httpClient.GetStringAsync("https://nfs.faireconomy.media/ff_calendar_thisweek.xml");
            var doc = XDocument.Parse(response);

            return doc.Descendants("event")
                .Where(e => e.Element("impact")?.Value == "High")
                .Select(e => new CalendarEvent
                {
                    Title = e.Element("title")?.Value ?? "",
                    Country = e.Element("country")?.Value ?? "",
                    Date = e.Element("date")?.Value ?? "",
                    Time = e.Element("time")?.Value ?? "",
                    Impact = "High",
                    Forecast = e.Element("forecast")?.Value ?? "",
                    Previous = e.Element("previous")?.Value ?? "",
                    WeekType = "this_week"
                }).ToList();
        }
        catch
        {
            return new List<CalendarEvent>();
        }
    }

    private static string FormatNumericValue(JsonElement item, string propName, string unit)
    {
        if (!item.TryGetProperty(propName, out var prop) || prop.ValueKind == JsonValueKind.Null)
            return "";

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out double num))
        {
            string formatted = num.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            return string.IsNullOrWhiteSpace(unit) ? formatted : $"{formatted}{unit}";
        }

        string str = prop.GetString() ?? "";
        if (string.IsNullOrWhiteSpace(str)) return "";
        return string.IsNullOrWhiteSpace(unit) || str.EndsWith(unit) ? str : $"{str}{unit}";
    }

    // 2. WILLIAMS %R
    private async Task<double> GetWilliamsR(string symbol)
    {
        var candles = await _marketService.GetMarketCandlesAsync(symbol, "1d", 14);
        if (candles == null || candles.Count < 14) return -50.0;

        double highestHigh = candles.Max(c => (double)c.High);
        double lowestLow = candles.Min(c => (double)c.Low);
        double currentClose = (double)candles.Last().Close;

        double wpr = ((highestHigh - currentClose) / (highestHigh - lowestLow)) * -100.0;
        return Math.Round(wpr, 2);
    }

    // 3. 5 SÜTUNLU KANTİTATİF MAKRO SENTEZ ORKESTRASYONU (Zero-Token Motor + Opsiyonel 4 Saat Önbellekli Gemini)
    public async Task<AiMacroReportResponse> GenerateTradeHypothesisAsync(string symbol)
    {
        string sym = symbol.ToUpperInvariant();
        string rawBase = sym.Length >= 3 ? sym.Substring(0, 3) : sym;
        string quoteCurrency = sym.Length >= 6 ? sym.Substring(3, 3) : "USD";
        string baseCotCode = rawBase switch
        {
            "XAU" => "GC",
            "XAG" => "SI",
            _ => rawBase
        };

        // Tüm 5 veri akışını aynı anda paralel çek (hızlı orkestrasyon!)
        var squeezeTask = _squeezeService.GetAllSqueezeAnalysisAsync();
        var seasonalityTask = _seasonalityService.GetCurrentSeasonalRegimeAsync(sym);
        var eventsTask = GetUpcomingHighImpactEventsAsync(sym);
        var wprTask = GetWilliamsR(sym);
        var cotTask = SafeGetCotOverviewAsync();

        await Task.WhenAll(squeezeTask, seasonalityTask, eventsTask, wprTask, cotTask);

        var allSqueeze = squeezeTask.Result;
        var pairSqueeze = allSqueeze.FirstOrDefault(x => x.Symbol.Equals(sym, StringComparison.OrdinalIgnoreCase));
        var seasonal = seasonalityTask.Result;
        var events = eventsTask.Result.Where(e => e.Impact == "High").Take(8).ToList();
        double wpr = wprTask.Result;
        var cotData = cotTask.Result;

        // --- 1. SÜTUN: COT KURUMSAL AYRIŞMA (DIVERGENCE) ---
        var baseCot = cotData.FirstOrDefault(c => c.Currency.Equals(baseCotCode, StringComparison.OrdinalIgnoreCase));
        var quoteCot = cotData.FirstOrDefault(c => c.Currency.Equals(quoteCurrency, StringComparison.OrdinalIgnoreCase));

        double cotScoreNorm = 0.0; // -1 .. +1
        string cotBadge = "Veri Yok";
        string cotTone = "neutral";
        string cotHeadline = "COT verisi bulunamadı";
        string cotDetail = $"{baseCotCode} / {quoteCurrency} için CFTC kontrat kıyaslaması mevcut değil.";
        double? cotBarPct = null;

        if (baseCot != null && quoteCot != null)
        {
            double baseComposite = (baseCot.SixMonth.IndexScore * 0.45) + (baseCot.OneYear.IndexScore * 0.35) + (baseCot.TwoYear.IndexScore * 0.20);
            double quoteComposite = (quoteCot.SixMonth.IndexScore * 0.45) + (quoteCot.OneYear.IndexScore * 0.35) + (quoteCot.TwoYear.IndexScore * 0.20);
            double divergence = Math.Round(baseComposite - quoteComposite, 1); // -100 .. +100
            cotScoreNorm = Math.Clamp(divergence / 65.0, -1.0, 1.0);
            cotBarPct = Math.Round(Math.Clamp((divergence + 100.0) / 2.0, 0.0, 100.0), 0);

            string baseChg = baseCot.WeeklyChange >= 0 ? $"+{baseCot.WeeklyChange:N0}" : $"{baseCot.WeeklyChange:N0}";
            string quoteChg = quoteCot.WeeklyChange >= 0 ? $"+{quoteCot.WeeklyChange:N0}" : $"{quoteCot.WeeklyChange:N0}";

            if (divergence >= 22) { cotBadge = "Pozitif Ayrışma"; cotTone = "bullish"; }
            else if (divergence <= -22) { cotBadge = "Negatif Ayrışma"; cotTone = "bearish"; }
            else { cotBadge = "Dengeli / Nötr"; cotTone = "neutral"; }

            cotHeadline = $"{baseCotCode} (%{baseComposite:F0}) vs {quoteCurrency} (%{quoteComposite:F0}) • Fark: {(divergence >= 0 ? "+" : "")}{divergence:F1} puan";
            cotDetail = $"{baseCotCode} net: {baseCot.CurrentNetPosition:N0} ({baseChg} hf) | {quoteCurrency} net: {quoteCot.CurrentNetPosition:N0} ({quoteChg} hf). " +
                        (divergence >= 22
                            ? $"Kurumsal pozisyonlanma {baseCotCode} lehine, {quoteCurrency} aleyhine belirgin şekilde ayrışıyor."
                            : divergence <= -22
                                ? $"Kurumsal pozisyonlanma {quoteCurrency} lehine, {baseCotCode} aleyhine baskın görünüyor."
                                : "İki para birimi arasında ekstrem bir kurumsal ayrışma henüz oluşmamış.");
        }
        else if (quoteCot != null)
        {
            // Örneğin BTCUSD gibi yalnızca USD tarafının COT'u olan varlıklar
            double usdComposite = (quoteCot.SixMonth.IndexScore * 0.5) + (quoteCot.OneYear.IndexScore * 0.5);
            cotScoreNorm = Math.Clamp((50.0 - usdComposite) / 50.0, -1.0, 1.0);
            cotBarPct = Math.Round(100.0 - usdComposite, 0);
            cotTone = usdComposite <= 40 ? "bullish" : (usdComposite >= 60 ? "bearish" : "neutral");
            cotBadge = usdComposite <= 40 ? "USD Zayıflığı" : (usdComposite >= 60 ? "USD Güçlü" : "USD Nötr");
            cotHeadline = $"USD Endeksi COT Skoru: %{usdComposite:F0} ({quoteCot.SixMonth.Bias})";
            cotDetail = $"{rawBase} için CFTC kontratı bulunmadığından makro referans olarak USD Endeksi (Net: {quoteCot.CurrentNetPosition:N0}) izlenmektedir.";
        }

        // --- 2. SÜTUN: MEVSİMSELLİK (SEASONALITY) ---
        double seasonalScoreNorm = seasonal.HasData ? seasonal.ScoreContribution : 0.0;
        string seasonalTone = seasonal.BiasDirection == "Bullish" ? "bullish" : (seasonal.BiasDirection == "Bearish" ? "bearish" : "neutral");
        string seasonalBadge = seasonal.HasData ? seasonal.Regime : "Veri Yok";
        string seasonalHeadline = seasonal.HasData
            ? $"{seasonal.WindowLabel} • 10Y: {(seasonal.TenYearMovePct >= 0 ? "+" : "")}{seasonal.TenYearMovePct:F2}% | 20Y: {(seasonal.TwentyYearMovePct >= 0 ? "+" : "")}{seasonal.TwentyYearMovePct:F2}%"
            : "Mevsimsel seri hesaplanamadı";
        double? seasonalBarPct = seasonal.HasData ? Math.Round(Math.Clamp((seasonalScoreNorm + 1.0) * 50.0, 0, 100), 0) : null;

        // --- 3. SÜTUN: VOLATİLİTE SIKIŞMASI (BOLLINGER SQUEEZE) ---
        int squeezedCount = pairSqueeze?.SqueezedTfCount ?? 0;
        double minSqzPct = pairSqueeze?.MinSqueezePercent ?? 100.0;
        int maxSqzBars = pairSqueeze?.MaxSqueezeDuration ?? 0;
        var squeezedTfs = pairSqueeze?.Timeframes.Where(t => t.IsSqueezed).Select(t => $"{t.Timeframe} (%{t.SqueezePercent})").ToList() ?? new List<string>();

        string squeezeTone = squeezedCount >= 2 ? "warning" : (squeezedCount == 1 ? "warning" : "neutral");
        string squeezeBadge = squeezedCount >= 2 ? $"{squeezedCount}/4 MTF Sıkışma" : (squeezedCount == 1 ? "Sıkışma Aktif" : "Normal Volatilite");
        string squeezeHeadline = squeezedCount > 0
            ? $"Sıkışan Periyotlar: {string.Join(", ", squeezedTfs)}"
            : $"En dar bant genişliği: %{minSqzPct:F1} (eşik: %50)";
        string squeezeDetail = squeezedCount > 0
            ? $"Bollinger bantları 100 periyotluk ortalamasına göre %{minSqzPct:F1} seviyesine daraldı ({maxSqzBars} mumdur). Bu yapı istatistiksel olarak yaklaşan bir volatilite genişlemesine (kırılım enerjisi) işaret eder."
            : "Mevcut zaman dilimlerinde olağan dışı bir volatilite sıkışması gözlenmiyor; piyasa normal bant genişliğinde hareket ediyor.";

        // --- 4. SÜTUN: MOMENTUM & SENTIMENT (WILLIAMS %R 14) ---
        double wprScoreNorm = wpr <= -80 ? 0.65 : (wpr >= -20 ? -0.65 : ((wpr + 50.0) / -50.0) * 0.25);
        string wprBadge = wpr >= -20 ? "Aşırı Alım Bölgesi" : (wpr <= -80 ? "Aşırı Satım Bölgesi" : "Dengeli / Nötr");
        string wprTone = wpr >= -20 ? "bearish" : (wpr <= -80 ? "bullish" : "neutral");
        string wprHeadline = $"Williams %R (14G): {wpr:F1}";
        string wprDetail = wpr >= -20
            ? "Fiyat son 14 günlük aralığın en tepesine yakın seyrediyor; kısa vadeli yorulma veya kâr realizasyonu riski yüksek."
            : wpr <= -80
                ? "Fiyat son 14 günlük aralığın dip bölgesinde; aşırı satım kaynaklı tepki/denge arayışı potansiyeli izleniyor."
                : "Günlük momentum aşırı uç bölgelerde değil; fiyat orta bantta dengeli seyrediyor.";

        // --- 5. SÜTUN: MAKRO KATALİZÖRLER (EKONOMİK TAKVİM) ---
        string calTone = events.Count >= 3 ? "warning" : (events.Count > 0 ? "neutral" : "neutral");
        string calBadge = events.Count > 0 ? $"{events.Count} Yüksek Etkili Veri" : "Sakin Takvim";
        string calHeadline = events.Count > 0
            ? $"Öne Çıkan: {events[0].Country} – {events[0].Title}"
            : $"{rawBase} / {quoteCurrency} için yüksek etkili kritik veri yok";
        string calDetail = events.Count > 0
            ? $"Bu hafta ve gelecek haftada {events.Count} adet yüksek etkili veri bulunuyor. Veri açıklamaları sırasında spread genişlemesi ve ani yön değişimleri görülebilir."
            : "Önümüzdeki takvim penceresinde bu pariteyi doğrudan sarsacak yüksek etkili bir makro veri planlanmıyor; teknik seviyeler daha belirleyici olabilir.";

        // --- BİLEŞİK MAKRO UYUM SKORU (-100 .. +100) ---
        double weightedScore = (cotScoreNorm * 0.45) + (seasonalScoreNorm * 0.35) + (wprScoreNorm * 0.20);
        int confluenceScore = (int)Math.Round(Math.Clamp(weightedScore * 100.0, -100.0, 100.0));

        string regimeLabel;
        string regimeTone;
        if (confluenceScore >= 35) { regimeLabel = "Pozitif Makro Uyum (Yükseliş Eğilimli Rejim)"; regimeTone = "bullish"; }
        else if (confluenceScore >= 15) { regimeLabel = "Ilımlı Pozitif Eğilim"; regimeTone = "bullish"; }
        else if (confluenceScore <= -35) { regimeLabel = "Negatif Makro Uyum (Düşüş Eğilimli Rejim)"; regimeTone = "bearish"; }
        else if (confluenceScore <= -15) { regimeLabel = "Ilımlı Negatif Eğilim"; regimeTone = "bearish"; }
        else { regimeLabel = "Dengeli / Kararsız Makro Rejim"; regimeTone = "neutral"; }

        string volatilityAlert = (squeezedCount > 0 && events.Count > 0)
            ? $"Yüksek Volatilite Uyarısı: {squeezedCount} zaman diliminde sıkışma + {events.Count} yüksek etkili makro veri çakışıyor."
            : squeezedCount > 0
                ? $"Teknik Sıkışma Mevcut: {squeezedCount} zaman diliminde bant daralması izleniyor."
                : events.Count > 0
                    ? $"Veri Odaklı Volatilite: Yaklaşan {events.Count} yüksek etkili makro açıklama takip edilmeli."
                    : "Düşük/Normal Volatilite Rejimi: Olağan dışı sıkışma veya yoğun veri baskısı yok.";

        var pillars = new List<MacroPillarDto>
        {
            new() { Key = "cot", Title = "1. COT Kurumsal Ayrışma", Badge = cotBadge, Tone = cotTone, Headline = cotHeadline, Detail = cotDetail, ScorePercent = cotBarPct },
            new() { Key = "seasonality", Title = "2. Mevsimsellik Döngüsü", Badge = seasonalBadge, Tone = seasonalTone, Headline = seasonalHeadline, Detail = seasonal.Summary, ScorePercent = seasonalBarPct },
            new() { Key = "squeeze", Title = "3. Volatilite Sıkışması", Badge = squeezeBadge, Tone = squeezeTone, Headline = squeezeHeadline, Detail = squeezeDetail, ScorePercent = Math.Round(Math.Clamp(100.0 - minSqzPct, 0, 100), 0) },
            new() { Key = "sentiment", Title = "4. Momentum & Piyasa Algısı", Badge = wprBadge, Tone = wprTone, Headline = wprHeadline, Detail = wprDetail, ScorePercent = Math.Round(Math.Clamp(100.0 + wpr, 0, 100), 0) },
            new() { Key = "calendar", Title = "5. Ekonomik Takvim", Badge = calBadge, Tone = calTone, Headline = calHeadline, Detail = calDetail }
        };

        // Sıfır maliyetli, her zaman çalışan deterministik kurumsal özet (fallback + temel katman)
        string deterministicHtml = BuildDeterministicSynthesisHtml(
            sym, baseCotCode, quoteCurrency, confluenceScore, regimeLabel, volatilityAlert,
            cotDetail, seasonal.Summary, squeezeDetail, wprDetail, calDetail);

        string finalHtml = deterministicHtml;
        string engineMode = "Kantitatif Makro Sentez Motoru (Yerleşik • 7/24 Aktif)";

        // Opsiyonel 4 Saat Önbellekli Gemini LLM Katmanı (kota tüketimini minimize eder; hata/404/kota aşımında sessizce kantitatif özete döner)
        string? cachedAiHtml = await TryGenerateCachedGeminiNarrativeAsync(
            sym, baseCotCode, quoteCurrency, confluenceScore, regimeLabel,
            cotHeadline, cotDetail, seasonal.Summary, squeezeHeadline, wprHeadline, calHeadline);

        if (!string.IsNullOrWhiteSpace(cachedAiHtml))
        {
            finalHtml = cachedAiHtml;
            engineMode = "Hibrit Motor: 5 Sütun Kantitatif + Gemini AI (4 Saat Önbellekli)";
        }

        return new AiMacroReportResponse
        {
            Symbol = sym,
            EngineMode = engineMode,
            ConfluenceScore = confluenceScore,
            RegimeLabel = regimeLabel,
            RegimeTone = regimeTone,
            VolatilityAlert = volatilityAlert,
            GeneratedAtUtc = DateTime.UtcNow,
            Pillars = pillars,
            UpcomingCatalysts = events,
            ReportHtml = finalHtml
        };
    }

    private async Task<List<CotAnalysisDto>> SafeGetCotOverviewAsync()
    {
        try { return await _cotService.GetCotOverviewAsync(0); }
        catch { return new List<CotAnalysisDto>(); }
    }

    private static string BuildDeterministicSynthesisHtml(
        string symbol,
        string baseCode,
        string quoteCode,
        int score,
        string regimeLabel,
        string volatilityAlert,
        string cotDetail,
        string seasonalSummary,
        string squeezeDetail,
        string wprDetail,
        string calDetail)
    {
        string scoreSign = score > 0 ? "+" : "";
        return $@"
<div class='synthesis-narrative'>
  <p><b>Genel Makro Resim ({symbol}):</b> Platformdaki 5 bağımsız veri katmanı (CFTC COT, 20 yıllık Mevsimsellik, Çoklu Zaman Dilimi Bollinger Sıkışması, Williams %R ve Ekonomik Takvim) bir araya getirildiğinde <b>{symbol}</b> için bileşik makro uyum skoru <b>{scoreSign}{score} / 100</b> ile <b>{regimeLabel}</b> bölgesinde ölçülmektedir.</p>
  <p><b>Kurumsal Akış &amp; Mevsimsel Arka Plan:</b> {cotDetail} Tarihsel döngü tarafında ise: {seasonalSummary}</p>
  <p><b>Volatilite &amp; Katalizör Değerlendirmesi:</b> {volatilityAlert} {squeezeDetail} Momentum cephesinde {wprDetail.ToLowerInvariant()} Takvim tarafında: {calDetail}</p>
  <p class='disclaimer-note'>Yasal Uyarı: Bu özet tamamen platformdaki istatistiksel ve makroekonomik verilerin algoritmik sentezidir; <b>yatırım tavsiyesi değildir.</b></p>
</div>";
    }

    private async Task<string?> TryGenerateCachedGeminiNarrativeAsync(
        string symbol,
        string baseCode,
        string quoteCode,
        int confluenceScore,
        string regimeLabel,
        string cotHeadline,
        string cotDetail,
        string seasonalSummary,
        string squeezeHeadline,
        string wprHeadline,
        string calHeadline)
    {
        var apiKey = _configuration["Gemini:ApiKey"] ?? Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Contains("YOUR_GEMINI_API_KEY"))
        {
            return null;
        }

        string cacheKey = $"GEMINI_MACRO_HTML_V3_{symbol}";
        if (_cache.TryGetValue(cacheKey, out string? cachedHtml) && !string.IsNullOrWhiteSpace(cachedHtml))
        {
            return cachedHtml;
        }

        // Eğer son 15 dakikada API hata verdiyse (404/429/kota) boşuna tekrar deneme
        if (_cache.TryGetValue("GEMINI_CIRCUIT_OPEN", out bool circuitOpen) && circuitOpen)
        {
            return null;
        }

        try
        {
            string prompt = $@"
Sen kıdemli bir kurumsal FX ve Makro stratejistisin. '{symbol}' paritesi için aşağıdaki 5 canlı veri katmanını bir orkestra şefi gibi harmanlayıp 3 kısa paragraf halinde duru, finansla yeni tanışanların da rahatça anlayacağı Türkçe bir makro özet yaz.
Sadece temiz HTML kullan (div, p, b). Markdown (```html vb.) KULLANMA.

KESİN KURALLAR:
1. ASLA yatırım tavsiyesi, al/sat sinyali veya aksiyon planı verme.
2. Yalnızca mevcut verilerin birbiriyle uyumunu veya ayrışmasını objektif olarak sentezle.
3. En sona mutlaka '<p class=""disclaimer-note"">Yasal Uyarı: Bu özet bilgilendirme amaçlıdır; <b>yatırım tavsiyesi değildir.</b></p>' ekle.

CANLI VERİLER ({symbol}):
- Bileşik Makro Skor: {confluenceScore}/100 ({regimeLabel})
- COT Kurumsal ({baseCode}/{quoteCode}): {cotHeadline} | {cotDetail}
- Mevsimsellik (10Y & 20Y): {seasonalSummary}
- Volatilite Sıkışması: {squeezeHeadline}
- Momentum: {wprHeadline}
- Ekonomik Takvim: {calHeadline}";

            var requestBody = new
            {
                contents = new[] { new { parts = new[] { new { text = prompt } } } }
            };

            var serializeOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            var content = new StringContent(JsonSerializer.Serialize(requestBody, serializeOptions), Encoding.UTF8, "application/json");

            var configuredModel = _configuration["Gemini:Model"];
            var model = string.IsNullOrWhiteSpace(configuredModel) || configuredModel.Contains("gemini-2.5")
                ? "gemini-3.5-flash-lite"
                : configuredModel;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var response = await _httpClient.PostAsync(
                $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent?key={apiKey}",
                content,
                cts.Token);

            if (!response.IsSuccessStatusCode)
            {
                _cache.Set("GEMINI_CIRCUIT_OPEN", true, TimeSpan.FromMinutes(15));
                return null;
            }

            var responseString = await response.Content.ReadAsStringAsync(cts.Token);
            using var jsonDoc = JsonDocument.Parse(responseString);
            var aiText = jsonDoc.RootElement
                .GetProperty("candidates")[0]
                .GetProperty("content")
                .GetProperty("parts")[0]
                .GetProperty("text").GetString();

            if (string.IsNullOrWhiteSpace(aiText)) return null;

            // Olası markdown kod bloğu çitlerini temizle
            aiText = aiText.Replace("```html", "").Replace("```", "").Trim();
            _cache.Set(cacheKey, aiText, TimeSpan.FromHours(4));
            return aiText;
        }
        catch
        {
            _cache.Set("GEMINI_CIRCUIT_OPEN", true, TimeSpan.FromMinutes(15));
            return null;
        }
    }
}