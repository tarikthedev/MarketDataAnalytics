using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;

namespace MarketDataApp.Business.Services;

public class SeasonalitySeriesData
{
    public Dictionary<string, double> FiveYear { get; set; } = new();
    public Dictionary<string, double> TenYear { get; set; } = new();
    public Dictionary<string, double> TwentyYear { get; set; } = new();
}

public class SeasonalityResultDto
{
    public string Symbol { get; set; } = string.Empty;
    public SeasonalitySeriesData Data { get; set; } = new();
}

public class SeasonalRegimeSnapshot
{
    public bool HasData { get; set; }
    public double FiveYearMovePct { get; set; }
    public double TenYearMovePct { get; set; }
    public double TwentyYearMovePct { get; set; }
    public string Regime { get; set; } = "Veri Yok";
    public string BiasDirection { get; set; } = "Neutral"; // Bullish | Bearish | Neutral
    public double ScoreContribution { get; set; } // -1.0 to +1.0
    public string WindowLabel { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
}

public class SeasonalityService
{
    private readonly HttpClient _httpClient;
    private readonly IMemoryCache _cache;

    public SeasonalityService(HttpClient httpClient, IMemoryCache cache)
    {
        _httpClient = httpClient;
        _cache = cache;
        _httpClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0");
    }

    public async Task<object> GetSeasonalityAsync(string symbol)
    {
        return await GetTypedSeasonalityAsync(symbol);
    }

    public async Task<SeasonalityResultDto> GetTypedSeasonalityAsync(string symbol)
    {
        string sym = symbol.ToUpperInvariant();
        return await _cache.GetOrCreateAsync($"SEASONALITY_TYPED_{sym}", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(12);

            string yahooSymbol = sym switch
            {
                "EURUSD" => "EURUSD=X",
                "GBPUSD" => "GBPUSD=X",
                "USDJPY" => "JPY=X",
                "AUDUSD" => "AUDUSD=X",
                "NZDUSD" => "NZDUSD=X",
                "XAUUSD" => "GC=F",
                "XAGUSD" => "SI=F",
                "BTCUSD" => "BTC-USD",
                "US500" => "^GSPC",
                "USTECH" => "^IXIC",
                _ => $"{sym}=X"
            };

            string url = $"https://query1.finance.yahoo.com/v8/finance/chart/{yahooSymbol}?interval=1d&range=20y";
            var response = await _httpClient.GetStringAsync(url);

            using var doc = JsonDocument.Parse(response);
            var result = doc.RootElement.GetProperty("chart").GetProperty("result")[0];

            var timestamps = result.GetProperty("timestamp").EnumerateArray().Select(x => x.GetInt64()).ToList();
            var closesElements = result.GetProperty("indicators").GetProperty("quote")[0].GetProperty("close").EnumerateArray().ToList();

            var dailyData = new List<(DateTime Date, double Close)>();
            for (int i = 0; i < timestamps.Count; i++)
            {
                if (closesElements[i].ValueKind == JsonValueKind.Number)
                {
                    double closePrice = closesElements[i].GetDouble();
                    if (closePrice > 0)
                    {
                        var date = DateTimeOffset.FromUnixTimeSeconds(timestamps[i]).UtcDateTime.Date;
                        dailyData.Add((date, closePrice));
                    }
                }
            }

            var groupedByYear = dailyData.GroupBy(x => x.Date.Year).ToDictionary(g => g.Key, g => g.ToList());
            int currentYear = DateTime.UtcNow.Year;

            var avg5Y = CalculateSeasonalAverage(groupedByYear, currentYear, 5);
            var avg10Y = CalculateSeasonalAverage(groupedByYear, currentYear, 10);
            var avg20Y = CalculateSeasonalAverage(groupedByYear, currentYear, 20);

            return new SeasonalityResultDto
            {
                Symbol = sym,
                Data = new SeasonalitySeriesData
                {
                    FiveYear = avg5Y,
                    TenYear = avg10Y,
                    TwentyYear = avg20Y
                }
            };
        }) ?? new SeasonalityResultDto { Symbol = sym };
    }

    /// <summary>
    /// Bugünün tarihini merkeze alan aktif 21 günlük mevsimsel pencereyi (son 7 gün + gelecek 14 gün)
    /// 5Y, 10Y ve 20Y serileri üzerinden analiz eder.
    /// </summary>
    public async Task<SeasonalRegimeSnapshot> GetCurrentSeasonalRegimeAsync(string symbol)
    {
        try
        {
            var payload = await GetTypedSeasonalityAsync(symbol);
            var d10 = payload.Data.TenYear;
            var d20 = payload.Data.TwentyYear;
            var d5 = payload.Data.FiveYear;

            if (d10.Count < 30 || d20.Count < 30)
            {
                return new SeasonalRegimeSnapshot { HasData = false, Summary = "Yeterli mevsimsellik verisi bulunamadı." };
            }

            DateTime today = DateTime.UtcNow.Date;
            DateTime startDate = today.AddDays(-7);
            DateTime endDate = today.AddDays(14);

            // Yıl sonu geçişinde (ör. 25 Ara -> 8 Oca) YTD baz sıfırlamasını doğru ölçmek için
            // aynı yıl içine düşen en geniş pencereyi kullan
            if (endDate.Year != today.Year)
            {
                startDate = new DateTime(today.Year, 12, 1);
                endDate = new DateTime(today.Year, 12, 31);
            }
            else if (startDate.Year != today.Year)
            {
                startDate = new DateTime(today.Year, 1, 2);
                endDate = today.AddDays(18);
            }

            double move5 = MeasureSeriesDelta(d5, startDate, endDate);
            double move10 = MeasureSeriesDelta(d10, startDate, endDate);
            double move20 = MeasureSeriesDelta(d20, startDate, endDate);

            string windowLabel = $"{FormatTurkishShortDate(startDate)} – {FormatTurkishShortDate(endDate)}";
            bool bothUp = move10 > 0.25 && move20 > 0.25;
            bool bothDown = move10 < -0.25 && move20 < -0.25;
            bool strongUp = move10 > 0.60 && move20 > 0.50;
            bool strongDown = move10 < -0.60 && move20 < -0.50;

            string regime;
            string biasDir;
            double score;

            if (strongUp)
            {
                regime = "Güçlü Mevsimsel Yükseliş";
                biasDir = "Bullish";
                score = 1.0;
            }
            else if (bothUp)
            {
                regime = "Mevsimsel Yükseliş Eğilimi";
                biasDir = "Bullish";
                score = 0.65;
            }
            else if (strongDown)
            {
                regime = "Güçlü Mevsimsel Düşüş";
                biasDir = "Bearish";
                score = -1.0;
            }
            else if (bothDown)
            {
                regime = "Mevsimsel Düşüş Eğilimi";
                biasDir = "Bearish";
                score = -0.65;
            }
            else
            {
                regime = "Nötr / Karışık Mevsimsellik";
                biasDir = "Neutral";
                score = 0.0;
            }

            string f10 = $"{(move10 >= 0 ? "+" : "")}{move10:F2}%";
            string f20 = $"{(move20 >= 0 ? "+" : "")}{move20:F2}%";
            string f5 = $"{(move5 >= 0 ? "+" : "")}{move5:F2}%";

            string summary = $"{windowLabel} penceresinde tarihsel ortalamalar 10Y: {f10}, 20Y: {f20} (5Y: {f5}) yönündedir — {regime}.";

            return new SeasonalRegimeSnapshot
            {
                HasData = true,
                FiveYearMovePct = Math.Round(move5, 2),
                TenYearMovePct = Math.Round(move10, 2),
                TwentyYearMovePct = Math.Round(move20, 2),
                Regime = regime,
                BiasDirection = biasDir,
                ScoreContribution = score,
                WindowLabel = windowLabel,
                Summary = summary
            };
        }
        catch
        {
            return new SeasonalRegimeSnapshot { HasData = false, Summary = "Mevsimsellik verisi şu an okunamadı." };
        }
    }

    private static readonly string[] TurkishMonths =
        { "Oca", "Şub", "Mar", "Nis", "May", "Haz", "Tem", "Ağu", "Eyl", "Eki", "Kas", "Ara" };

    public static string FormatTurkishShortDate(DateTime dt, bool includeYear = false)
    {
        string month = TurkishMonths[dt.Month - 1];
        return includeYear ? $"{dt.Day:D2} {month} {dt.Year}" : $"{dt.Day:D2} {month}";
    }

    private static double MeasureSeriesDelta(Dictionary<string, double> series, DateTime start, DateTime end)
    {
        if (series.Count == 0) return 0;
        double? startVal = LookupClosestValue(series, start);
        double? endVal = LookupClosestValue(series, end);
        if (!startVal.HasValue || !endVal.HasValue) return 0;
        return endVal.Value - startVal.Value;
    }

    private static double? LookupClosestValue(Dictionary<string, double> series, DateTime date)
    {
        for (int delta = 0; delta <= 4; delta++)
        {
            string k1 = date.AddDays(-delta).ToString("MM-dd");
            if (series.TryGetValue(k1, out double v1)) return v1;
            string k2 = date.AddDays(delta).ToString("MM-dd");
            if (series.TryGetValue(k2, out double v2)) return v2;
        }
        return null;
    }

    private Dictionary<string, double> CalculateSeasonalAverage(Dictionary<int, List<(DateTime Date, double Close)>> yearlyData, int currentYear, int yearsBack)
    {
        var result = new Dictionary<string, double>();
        // Hedef yılları belirle (Örn: şu an 2026 ise son 10 yıl için 2016-2025 arasını alır)
        var targetYears = yearlyData.Keys.Where(y => y >= currentYear - yearsBack && y < currentYear).ToList();

        if (!targetYears.Any()) return result;

        // Yılın her gününü (Ay-Gün formatında) tarayıp ortalama alıyoruz
        for (int month = 1; month <= 12; month++)
        {
            for (int day = 1; day <= 31; day++)
            {
                // Artık yıllardaki Şubat 29'u kaybetmemek için referans olarak 2024'ü (artık yıl) kullanıyoruz.
                if (day > DateTime.DaysInMonth(2024, month)) continue;

                string dateKey = $"{month:D2}-{day:D2}";
                double sumReturn = 0;
                int count = 0;

                foreach (var year in targetYears)
                {
                    var data = yearlyData[year];
                    if (!data.Any()) continue;

                    double startOfYearPrice = data.First().Close;

                    // O güne en yakın (öncesindeki) fiyatı bul (Hafta sonu/Tatil boşluklarını doldurmak için)
                    var dayData = data.LastOrDefault(d => d.Date.Month <= month && (d.Date.Month < month || d.Date.Day <= day));

                    if (startOfYearPrice > 0 && dayData.Close > 0)
                    {
                        double percentChange = ((dayData.Close - startOfYearPrice) / startOfYearPrice) * 100;
                        sumReturn += percentChange;
                        count++;
                    }
                }

                if (count > 0)
                {
                    result[dateKey] = Math.Round(sumReturn / count, 3);
                }
            }
        }
        return result;
    }
}