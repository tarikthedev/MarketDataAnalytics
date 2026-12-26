using System.Globalization;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using MarketDataApp.Core.DTOs;
using MarketDataApp.Core.Entities;
using MarketDataApp.Core.Interfaces;

namespace MarketDataApp.DataAccess.Clients;

public class DerivApiClient : IMarketApiClient
{
    private const string PrimaryWebSocketUrl = "wss://ws.derivws.com/websockets/v3?app_id=1089";
    private const string LegacyWebSocketUrl = "wss://ws.binaryws.com/websockets/v3?app_id=1089";

    private static readonly HttpClient _httpClient = CreateConfiguredHttpClient();
    private static DateTime _derivBlockedUntilUtc = DateTime.MinValue;
    private static readonly object _derivLock = new();

    private static HttpClient CreateConfiguredHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.Clear();
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Mozilla", "5.0"));
        return client;
    }

    public async Task<List<CandleStick>> FetchCandlesFromExchangeAsync(string symbol, string interval, int limit)
    {
        string normalizedSymbol = symbol.ToUpperInvariant();

        // 1. BTCUSD için ücretsiz, anahtarsız ve gerçek zamanlı Binance Public REST API kullan
        if (normalizedSymbol == "BTCUSD")
        {
            var binanceCandles = await FetchCandlesFromBinanceAsync(normalizedSymbol, interval, limit);
            if (binanceCandles.Count > 0)
            {
                return binanceCandles;
            }
        }

        // 2. Deriv WebSocket erişilebilirse (ör. yurtdışı sunucular) doğrudan kurumsal FX akışını kullan
        bool tryDeriv;
        lock (_derivLock)
        {
            tryDeriv = DateTime.UtcNow >= _derivBlockedUntilUtc;
        }

        if (tryDeriv)
        {
            try
            {
                var derivCandles = await TryFetchFromDerivAsync(normalizedSymbol, interval, limit);
                if (derivCandles != null && derivCandles.Count > 0)
                {
                    return derivCandles;
                }
            }
            catch
            {
                // Deriv engelli veya erişilemez olduğunda 5 dakika boyunca tekrar 3sn bekleme yapma
                lock (_derivLock)
                {
                    _derivBlockedUntilUtc = DateTime.UtcNow.AddMinutes(5);
                }
            }
        }

        // 3. Fallback: Yahoo Finance REST API + Bozuk FX Open=Close mum onarımı + gerçek 2h/4h/8h birleştirme
        return await FetchCandlesFromYahooAsync(normalizedSymbol, interval, limit);
    }

    public async Task<MarketStatusDto> GetMarketStatusAsync(string symbol)
    {
        string sym = symbol.ToUpperInvariant();
        string source = sym switch
        {
            "BTCUSD" => "Binance Live",
            "R_100" => "Deriv 7/24",
            "EURUSD" or "GBPUSD" or "USDJPY" or "AUDUSD" or "NZDUSD" or "USDCAD" or "USDCHF" => "CME Futures OHLC",
            "XAUUSD" or "XAGUSD" => "COMEX Futures",
            "US500" or "USTECH" => "US Index",
            _ => "Market OHLC"
        };

        DateTime utcNow = DateTime.UtcNow;

        // 7/24 çalışan piyasalar
        if (sym is "BTCUSD" or "R_100")
        {
            return new MarketStatusDto
            {
                Symbol = sym,
                IsOpen = true,
                State = "open",
                Label = "Canlı",
                Reason = "7/24 Piyasa",
                Source = source,
                LastTickUtc = utcNow
            };
        }

        // ABD Doğu Saati (ET) — Windows ve Linux Docker ile uyumlu
        DateTime nyNow = ConvertToEasternTime(utcNow);
        bool isUsIndex = sym is "US500" or "USTECH";

        // 1. Deterministik hafta sonu / seans dışı / günlük bakım arası kontrolü
        if (isUsIndex)
        {
            if (nyNow.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            {
                return BuildClosedStatus(sym, source, "Hafta Sonu", null);
            }

            TimeSpan nyTime = nyNow.TimeOfDay;
            if (nyTime < new TimeSpan(9, 30, 0) || nyTime >= new TimeSpan(16, 0, 0))
            {
                return BuildClosedStatus(sym, source, "Seans Dışı", null);
            }
        }
        else
        {
            // CME Globex FX & Emtia: Cuma 17:00 ET – Pazar 17:00 ET hafta sonu kapalı
            if (nyNow.DayOfWeek == DayOfWeek.Saturday ||
                (nyNow.DayOfWeek == DayOfWeek.Friday && nyNow.Hour >= 17) ||
                (nyNow.DayOfWeek == DayOfWeek.Sunday && nyNow.Hour < 17))
            {
                return BuildClosedStatus(sym, source, "Hafta Sonu", null);
            }

            // Günlük bakım arası: Pazar–Perşembe 17:00–17:59 ET
            if (nyNow.Hour == 17)
            {
                return BuildClosedStatus(sym, source, "Günlük Ara", null);
            }
        }

        // 2. Resmi tatil ve yarım gün erken kapanış kontrolü (Yahoo Finance hafif meta verisi ile)
        DateTime? lastTickUtc = null;
        try
        {
            var (yahooSymbol, _) = MapToYahooSymbol(sym);
            string url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(yahooSymbol)}?interval=1d&range=5d";
            string json = await _httpClient.GetStringAsync(url);

            using var doc = JsonDocument.Parse(json);
            var chart = doc.RootElement.GetProperty("chart");
            if (chart.TryGetProperty("result", out var resultArr) &&
                resultArr.ValueKind == JsonValueKind.Array &&
                resultArr.GetArrayLength() > 0 &&
                resultArr[0].TryGetProperty("meta", out var meta))
            {
                if (meta.TryGetProperty("regularMarketTime", out var rmtProp) && rmtProp.ValueKind == JsonValueKind.Number)
                {
                    lastTickUtc = DateTimeOffset.FromUnixTimeSeconds(rmtProp.GetInt64()).UtcDateTime;
                }

                if (isUsIndex)
                {
                    if (meta.TryGetProperty("currentTradingPeriod", out var ctp) &&
                        ctp.TryGetProperty("regular", out var reg))
                    {
                        if (reg.TryGetProperty("end", out var endProp) && endProp.ValueKind == JsonValueKind.Number)
                        {
                            DateTime regEndUtc = DateTimeOffset.FromUnixTimeSeconds(endProp.GetInt64()).UtcDateTime;
                            if (utcNow > regEndUtc)
                            {
                                return BuildClosedStatus(sym, source, "Tatil / Seans Kapalı", lastTickUtc);
                            }
                        }

                        if (reg.TryGetProperty("start", out var startProp) && startProp.ValueKind == JsonValueKind.Number)
                        {
                            DateTime regStartUtc = DateTimeOffset.FromUnixTimeSeconds(startProp.GetInt64()).UtcDateTime;
                            if (utcNow < regStartUtc)
                            {
                                return BuildClosedStatus(sym, source, "Tatil / Seans Kapalı", lastTickUtc);
                            }
                        }
                    }

                    if (lastTickUtc.HasValue && (utcNow - lastTickUtc.Value) > TimeSpan.FromMinutes(35))
                    {
                        return BuildClosedStatus(sym, source, "Tatil / Seans Kapalı", lastTickUtc);
                    }
                }
                else
                {
                    // CME Globex açıkken sürekli tick üretir (Yahoo ~10-15 dk gecikmeli).
                    // 45 dk'dan eski son tick resmi tatil veya yarım gün erken kapanış anlamına gelir.
                    if (lastTickUtc.HasValue && (utcNow - lastTickUtc.Value) > TimeSpan.FromMinutes(45))
                    {
                        return BuildClosedStatus(sym, source, "Tatil / Seans Kapalı", lastTickUtc);
                    }
                }
            }
        }
        catch
        {
            // Meta verisi geçici olarak alınamazsa deterministik seans sonucunu kullan
        }

        return new MarketStatusDto
        {
            Symbol = sym,
            IsOpen = true,
            State = "open",
            Label = "Canlı",
            Reason = "Seans Açık",
            Source = source,
            LastTickUtc = lastTickUtc
        };
    }

    private static MarketStatusDto BuildClosedStatus(string symbol, string source, string reason, DateTime? lastTickUtc)
    {
        return new MarketStatusDto
        {
            Symbol = symbol,
            IsOpen = false,
            State = "closed",
            Label = "Piyasa Kapalı",
            Reason = reason,
            Source = source,
            LastTickUtc = lastTickUtc
        };
    }

    private static DateTime ConvertToEasternTime(DateTime utcNow)
    {
        try
        {
            var tz = TimeZoneInfo.FindSystemTimeZoneById(
                OperatingSystem.IsWindows() ? "Eastern Standard Time" : "America/New_York");
            return TimeZoneInfo.ConvertTimeFromUtc(utcNow, tz);
        }
        catch
        {
            return utcNow.AddHours(-5);
        }
    }

    private static readonly string[] BinanceKlineEndpoints =
    {
        // Resmi global public piyasa verisi mirror'u (ABD/Render sunucularında geo-block yemez)
        "https://data-api.binance.vision/api/v3/klines",
        "https://api.binance.com/api/v3/klines"
    };

    private async Task<List<CandleStick>> FetchCandlesFromBinanceAsync(string symbol, string interval, int limit)
    {
        string binanceInterval = MapToBinanceInterval(interval);
        string lowerInterval = interval.ToLowerInvariant();
        int bucketSeconds = lowerInterval switch
        {
            "2m" => 120,
            "10m" => 600,
            _ => 0
        };

        int desiredLimit = limit > 0 ? limit : 500;
        int fetchLimit = Math.Clamp(bucketSeconds > 0 ? desiredLimit * 2 : desiredLimit, 1, 1000);
        int granularity = GetGranularitySeconds(interval);

        foreach (string endpoint in BinanceKlineEndpoints)
        {
            string url = $"{endpoint}?symbol=BTCUSDT&interval={binanceInterval}&limit={fetchLimit}";

            try
            {
                var responseJson = await _httpClient.GetStringAsync(url);
                using var document = JsonDocument.Parse(responseJson);
                if (document.RootElement.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var candles = new List<CandleStick>();
                foreach (var item in document.RootElement.EnumerateArray())
                {
                    if (item.GetArrayLength() < 6) continue;

                    long openTimeMs = item[0].GetInt64();
                    DateTime openTime = DateTimeOffset.FromUnixTimeMilliseconds(openTimeMs).UtcDateTime;

                    if (decimal.TryParse(item[1].GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var open) &&
                        decimal.TryParse(item[2].GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var high) &&
                        decimal.TryParse(item[3].GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var low) &&
                        decimal.TryParse(item[4].GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var close) &&
                        decimal.TryParse(item[5].GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var volume))
                    {
                        candles.Add(new CandleStick
                        {
                            Symbol = symbol,
                            Interval = interval,
                            OpenTime = openTime,
                            CloseTime = openTime.AddSeconds(granularity),
                            OpenPrice = open,
                            HighPrice = high,
                            LowPrice = low,
                            ClosePrice = close,
                            Volume = volume
                        });
                    }
                }

                if (candles.Count == 0) continue;

                candles = candles.OrderBy(x => x.OpenTime).ToList();
                if (bucketSeconds > 0)
                {
                    candles = AggregateCandles(candles, symbol, interval, bucketSeconds);
                }

                if (limit > 0 && candles.Count > limit)
                {
                    candles = candles.Skip(candles.Count - limit).ToList();
                }

                return candles;
            }
            catch
            {
                // Bir sonraki resmi Binance endpoint'ini dene
            }
        }

        return new List<CandleStick>();
    }

    private async Task<List<CandleStick>> TryFetchFromDerivAsync(string symbol, string interval, int limit)
    {
        string derivSymbol = symbol.ToUpperInvariant() switch
        {
            "BTCUSD" => "cryBTCUSD",
            "US500" => "OTC_SPC",
            "USTECH" => "OTC_NDX",
            "R_100" => "R_100",
            var s when s.StartsWith("XAU") || s.StartsWith("XAG") => $"frx{s}",
            var s => $"frx{s}"
        };

        int granularity = GetGranularitySeconds(interval);

        using var socket = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        string wsUrl = PrimaryWebSocketUrl;
        try
        {
            await socket.ConnectAsync(new Uri(wsUrl), timeout.Token);
        }
        catch
        {
            wsUrl = LegacyWebSocketUrl;
            await socket.ConnectAsync(new Uri(wsUrl), timeout.Token);
        }

        var request = new
        {
            ticks_history = derivSymbol,
            end = "latest",
            style = "candles",
            granularity = granularity,
            count = Math.Clamp(limit, 1, 5000),
        };

        string json = JsonSerializer.Serialize(request);
        await socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(json)), WebSocketMessageType.Text, true, timeout.Token);

        while (socket.State == WebSocketState.Open)
        {
            string responseJson = await ReceiveMessageAsync(socket, timeout.Token);
            if (string.IsNullOrWhiteSpace(responseJson)) continue;

            using JsonDocument document = JsonDocument.Parse(responseJson);
            JsonElement root = document.RootElement;

            if (root.TryGetProperty("error", out JsonElement error))
            {
                throw new Exception($"Deriv API hatası: {error.GetProperty("message").GetString()}");
            }

            if (!root.TryGetProperty("msg_type", out var msgType) || msgType.GetString() != "candles") continue;

            if (!root.TryGetProperty("candles", out var candlesElement)) return new List<CandleStick>();

            var result = new List<CandleStick>();
            foreach (var candle in candlesElement.EnumerateArray())
            {
                long epoch = candle.GetProperty("epoch").GetInt64();
                DateTime openTime = DateTimeOffset.FromUnixTimeSeconds(epoch).UtcDateTime;

                result.Add(new CandleStick
                {
                    Symbol = symbol,
                    Interval = interval,
                    OpenTime = openTime,
                    CloseTime = openTime.AddSeconds(granularity),
                    OpenPrice = candle.GetProperty("open").GetDecimal(),
                    HighPrice = candle.GetProperty("high").GetDecimal(),
                    LowPrice = candle.GetProperty("low").GetDecimal(),
                    ClosePrice = candle.GetProperty("close").GetDecimal(),
                    Volume = 0
                });
            }

            return result.OrderBy(x => x.OpenTime).ToList();
        }

        return new List<CandleStick>();
    }

    private async Task<List<CandleStick>> FetchCandlesFromYahooAsync(string symbol, string interval, int limit)
    {
        var (yahooSymbol, invertPrice) = MapToYahooSymbol(symbol);
        var (yahooInterval, yahooRange, bucketSeconds) = MapToYahooIntervalAndRange(interval);
        int granularity = GetGranularitySeconds(interval);

        string url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(yahooSymbol)}?interval={yahooInterval}&range={yahooRange}";

        try
        {
            var responseJson = await _httpClient.GetStringAsync(url);
            using var document = JsonDocument.Parse(responseJson);

            var chart = document.RootElement.GetProperty("chart");
            if (!chart.TryGetProperty("result", out var resultArr) || resultArr.ValueKind == JsonValueKind.Null || resultArr.GetArrayLength() == 0)
            {
                return new List<CandleStick>();
            }

            var firstResult = resultArr[0];
            if (!firstResult.TryGetProperty("timestamp", out var timestamps) || timestamps.ValueKind != JsonValueKind.Array)
            {
                return new List<CandleStick>();
            }

            var quote = firstResult.GetProperty("indicators").GetProperty("quote")[0];
            var opens = quote.GetProperty("open");
            var highs = quote.GetProperty("high");
            var lows = quote.GetProperty("low");
            var closes = quote.GetProperty("close");
            var volumes = quote.TryGetProperty("volume", out var v) ? v : default;

            var candles = new List<CandleStick>();
            int count = timestamps.GetArrayLength();

            for (int i = 0; i < count; i++)
            {
                if (opens[i].ValueKind == JsonValueKind.Null ||
                    highs[i].ValueKind == JsonValueKind.Null ||
                    lows[i].ValueKind == JsonValueKind.Null ||
                    closes[i].ValueKind == JsonValueKind.Null)
                {
                    continue;
                }

                long epoch = timestamps[i].GetInt64();
                DateTime openTime = DateTimeOffset.FromUnixTimeSeconds(epoch).UtcDateTime;

                decimal open = opens[i].GetDecimal();
                decimal high = highs[i].GetDecimal();
                decimal low = lows[i].GetDecimal();
                decimal close = closes[i].GetDecimal();
                decimal vol = (volumes.ValueKind == JsonValueKind.Array && volumes[i].ValueKind != JsonValueKind.Null)
                    ? volumes[i].GetDecimal()
                    : 0;

                if (open <= 0 || high <= 0 || low <= 0 || close <= 0)
                {
                    continue;
                }

                // Ters kote edilen CME vadeli kontratlarını (6J=F, 6C=F, 6S=F)
                // matematiksel olarak USDJPY / USDCAD / USDCHF formatına çevir:
                // Open' = 1/Open, Close' = 1/Close, High' = 1/Low, Low' = 1/High
                if (invertPrice)
                {
                    decimal invOpen = 1m / open;
                    decimal invClose = 1m / close;
                    decimal invHigh = 1m / low;
                    decimal invLow = 1m / high;
                    open = invOpen;
                    close = invClose;
                    high = invHigh;
                    low = invLow;
                }

                // OHLC bütünlüğünü garanti et (high >= max(open, close), low <= min(open, close))
                if (high < Math.Max(open, close)) high = Math.Max(open, close);
                if (low > Math.Min(open, close)) low = Math.Min(open, close);

                candles.Add(new CandleStick
                {
                    Symbol = symbol,
                    Interval = interval,
                    OpenTime = openTime,
                    CloseTime = openTime.AddSeconds(granularity),
                    OpenPrice = open,
                    HighPrice = high,
                    LowPrice = low,
                    ClosePrice = close,
                    Volume = vol
                });
            }

            candles = candles.OrderBy(x => x.OpenTime).ToList();

            // Olası tekil bozuk flat mumları (ör. SI=F) güvenle onar
            RepairFlatOpenCandles(candles);

            // Tüm gün içi zaman dilimlerini (1m..8h) tam periyot sınırlarına hizala ve birleştir.
            // Yahoo Finance'in son canlı tick için :15/:25/:29 saniyeli ekstra mum göndermesini engeller.
            bool isIntraday = interval != "1M" && !string.Equals(interval, "1d", StringComparison.OrdinalIgnoreCase) && !string.Equals(interval, "1w", StringComparison.OrdinalIgnoreCase);
            int targetBucket = bucketSeconds > 0 ? bucketSeconds : (isIntraday ? granularity : 0);
            if (targetBucket > 0 && candles.Count > 0)
            {
                candles = AggregateCandles(candles, symbol, interval, targetBucket);
            }

            if (limit > 0 && candles.Count > limit)
            {
                candles = candles.Skip(candles.Count - limit).ToList();
            }

            return candles;
        }
        catch
        {
            return new List<CandleStick>();
        }
    }

    private static void RepairFlatOpenCandles(List<CandleStick> candles)
    {
        for (int i = 1; i < candles.Count; i++)
        {
            var curr = candles[i];
            if (curr.OpenPrice == curr.ClosePrice && curr.HighPrice > curr.LowPrice)
            {
                decimal prevClose = candles[i - 1].ClosePrice;
                curr.OpenPrice = Math.Clamp(prevClose, curr.LowPrice, curr.HighPrice);
            }
        }
    }

    private static List<CandleStick> AggregateCandles(List<CandleStick> source, string symbol, string interval, int bucketSeconds)
    {
        return source
            .GroupBy(c =>
            {
                long epoch = new DateTimeOffset(DateTime.SpecifyKind(c.OpenTime, DateTimeKind.Utc)).ToUnixTimeSeconds();
                return (epoch / bucketSeconds) * bucketSeconds;
            })
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var ordered = g.OrderBy(c => c.OpenTime).ToList();
                var openTime = DateTimeOffset.FromUnixTimeSeconds(g.Key).UtcDateTime;
                return new CandleStick
                {
                    Symbol = symbol,
                    Interval = interval,
                    OpenTime = openTime,
                    CloseTime = openTime.AddSeconds(bucketSeconds),
                    OpenPrice = ordered.First().OpenPrice,
                    HighPrice = ordered.Max(c => c.HighPrice),
                    LowPrice = ordered.Min(c => c.LowPrice),
                    ClosePrice = ordered.Last().ClosePrice,
                    Volume = ordered.Sum(c => c.Volume)
                };
            })
            .ToList();
    }

    private static string MapToBinanceInterval(string interval)
    {
        if (interval == "1M") return "1M";

        return interval.ToLowerInvariant() switch
        {
            "1m" => "1m",
            "2m" => "1m",
            "3m" => "3m",
            "5m" => "5m",
            "10m" => "5m",
            "15m" => "15m",
            "30m" => "30m",
            "1h" => "1h",
            "2h" => "2h",
            "4h" => "4h",
            "8h" => "8h",
            "1d" => "1d",
            "1w" => "1w",
            _ => "1d"
        };
    }

    private static (string Symbol, bool Invert) MapToYahooSymbol(string symbol)
    {
        // Spot FX Yahoo (=X) verilerinde Open≈Close (ort. %2.8 gövde!) hatası olduğu için
        // gerçek kurumsal OHLC sağlayan CME FX Vadeli kontratları (ort. %48-%53 gövde) kullanılır.
        return symbol.ToUpperInvariant() switch
        {
            "EURUSD" => ("6E=F", false),
            "GBPUSD" => ("6B=F", false),
            "USDJPY" => ("6J=F", true),
            "AUDUSD" => ("6A=F", false),
            "NZDUSD" => ("6N=F", false),
            "USDCAD" => ("6C=F", true),
            "USDCHF" => ("6S=F", true),
            "BTCUSD" => ("BTC-USD", false),
            "US500"  => ("^GSPC", false),
            "USTECH" => ("^NDX", false),
            "R_100"  => ("^GSPC", false),
            "XAUUSD" => ("GC=F", false),
            "XAGUSD" => ("SI=F", false),
            var s    => ($"{s}=X", false)
        };
    }

    private static (string Interval, string Range, int BucketSeconds) MapToYahooIntervalAndRange(string interval)
    {
        if (interval == "1M") return ("1mo", "10y", 0);

        return interval.ToLowerInvariant() switch
        {
            "1m" => ("1m", "5d", 0),
            "2m" => ("2m", "30d", 0),
            "3m" => ("1m", "5d", 180),
            "5m" => ("5m", "60d", 0),
            "10m" => ("5m", "60d", 600),
            "15m" => ("15m", "60d", 0),
            "30m" => ("30m", "60d", 0),
            "1h" => ("60m", "730d", 0),
            "2h" => ("60m", "730d", 7200),
            "4h" => ("60m", "730d", 14400),
            "8h" => ("60m", "730d", 28800),
            "1d" => ("1d", "5y", 0),
            "1w" => ("1wk", "10y", 0),
            _ => ("1d", "2y", 0)
        };
    }

    private static int GetGranularitySeconds(string interval)
    {
        if (interval == "1M") return 2592000;

        return interval.ToLowerInvariant() switch
        {
            "1m" => 60,
            "2m" => 120,
            "3m" => 180,
            "5m" => 300,
            "10m" => 600,
            "15m" => 900,
            "30m" => 1800,
            "1h" => 3600,
            "2h" => 7200,
            "4h" => 14400,
            "8h" => 28800,
            "1d" => 86400,
            "1w" => 604800,
            _ => 86400
        };
    }

    private static async Task<string> ReceiveMessageAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream();
        byte[] buffer = new byte[8192];
        while (true)
        {
            var result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close) return string.Empty;
            stream.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) break;
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }
}
