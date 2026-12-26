# MarketData Analytics

[![Canlı Demo](https://img.shields.io/badge/Canl%C4%B1%20Demo-marketdata--analytics.onrender.com-26a69a?style=flat&logo=render&logoColor=white)](https://marketdata-analytics.onrender.com)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![C# 13](https://img.shields.io/badge/C%23-13.0-239120?logo=csharp&logoColor=white)](https://learn.microsoft.com/tr-tr/dotnet/csharp/)
[![Docker](https://img.shields.io/badge/Docker-Ready-2496ED?logo=docker&logoColor=white)](Dockerfile)

**Canlı Uygulama:** [https://marketdata-analytics.onrender.com](https://marketdata-analytics.onrender.com) · **Swagger API:** [https://marketdata-analytics.onrender.com/swagger](https://marketdata-analytics.onrender.com/swagger)

Döviz (FX), kıymetli madenler, kripto ve ABD endeksleri için canlı mum verisi, CFTC kurumsal pozisyonlanma (COT), mevsimsellik, volatilite sıkışması ve ekonomik takvim verilerini tek arayüzde toplayan, ASP.NET Core tabanlı finansal analiz platformu.

> **Yasal Uyarı:** Bu projede sunulan veriler, skorlar ve analiz özetleri yalnızca eğitim ve bilgilendirme amaçlıdır; yatırım tavsiyesi değildir.

---

## Ekran Görüntüleri

**Canlı Piyasa Grafiği (BTCUSD 1D – Binance Live & Mum Geri Sayımı)**
![Canlı Piyasa Grafiği](docs/screenshots/live-chart.png)

**COT Kurumsal Pozisyon Analizi**
![COT Kurumsal Pozisyon Analizi](docs/screenshots/cot-analysis.png)

**5 Sütunlu Hibrit Makro Sentez Motoru**
![5 Sütunlu Makro Sentez Motoru](docs/screenshots/macro-synthesis.png)

---

## Özellikler

### 1. Canlı Piyasa Grafiği (`/index.html`)
- **Çok Katmanlı Veri Sağlayıcı Mimarisi:**
  - `BTCUSD` için anahtarsız, gerçek zamanlı **Binance Public REST API** (gerçek OHLC + hacim).
  - Erişilebilir ortamlarda **Deriv WebSocket** (`ClientWebSocket`) birincil akışı ve erişim kısıtı durumlarında 5 dakikalık devre kesici.
  - Yedek akışta majör FX pariteleri için **CME FX Vadeli kontratları** (`6E=F`, `6B=F`, `6A=F`, `6N=F` ve ters çevrimli `6J=F`, `6C=F`, `6S=F`) ile tam gövdeli OHLC mum verisi.
- `1m` – `1M` arası zaman dilimleri, ara periyotların (`2h`, `4h`, `8h`, `1W`, `1M`) sunucu tarafında birleştirilmesi, saat dilimi seçimi (NY, Londra, UTC, Yerel) ve TradingView Lightweight Charts arayüzü.

### 2. CFTC COT Kurumsal Pozisyon Analizi (`/cot.html`)
- ABD Emtia Vadeli İşlemler Komisyonu (CFTC) Socrata API üzerinden **17 kontrat** (11 FX, 3 Emtia, 3 ABD Tahvili) için haftalık net kurumsal pozisyon takibi.
- **6A, 12A, 24A ve 48A** normalize edilmiş yüzde skorları (`0–100`), en güçlü / en zayıf varlık vurgusu, geçmiş grafik modalı ve **52 haftalık Zaman Makinesi** kaydırıcısı.
- **Tatil Sarkmasına Duyarlı Otomatik Güncelleme (`CotRefreshBackgroundService`):** CFTC raporları normalde Cuma 15:30 ET'de açıklanır ancak ABD resmi tatillerinde Pazartesi/Salı gününe sarkabilir. Arka plan servisi Cuma 15:00 ET – Salı 19:00 ET penceresinde 15 dakikada bir (diğer günler saatlik/2 saatlik) tek satırlık tarih kontrolü yapar; yeni rapor çıktığı anda önbellek sürümünü atomik olarak artırıp verileri yeniler.
- **COT Backtest Uç Noktası (`/api/cot/backtest`):** Geçmiş haftalarda en güçlü/en zayıf FX ayrışmasının haftalık getiri simülasyonu.

### 3. Mevsimsellik & Algoritmik Kesişim Analizi (`/seasonality.html`)
- Son **5, 10 ve 20 yılın** günlük ortalama YTD (%) getiri eğrilerinin karşılaştırılması.
- **Kantitatif Kesişim Tespiti:** Simetrik üçgen ağırlıklı düzleştirme, varlık volatilitesine uyarlanan **ZigZag** salınım analizi, **Pearson korelasyonu** ($r \ge 0.55$) ve **maksimum ters çekilme (MAE)** kontrolü ile tüm seçili vadelerin gerçekten aynı yönde hareket ettiği tarih aralıklarının otomatik işaretlenmesi.

### 4. Çoklu Zaman Dilimli Volatilite Sıkışma Tarayıcısı (`/squeeze.html`)
- `1W`, `1D`, `4H` ve `1H` zaman dilimlerinde 20 periyotluk Bollinger Band genişliğini son 100 barlık ortalamasıyla karşılaştırır (`<= %50` sıkışma eşiği).
- Sıkışmanın kesintisiz kaç mumdur sürdüğünü hesaplar ve `SemaphoreSlim` kontrollü paralel tarama ile en çok zaman diliminde sıkışan piyasaları üstte listeler.

### 5. İki Haftalık Ekonomik Takvim (`/calendar.html`)
- **Hibrit Veri Kaynağı:** **Bu Hafta** için resmi **Forex Factory JSON**, **Sonraki Hafta** (ve olası rate-limit yedeği) için **FXStreet Calendar** ve **TradingView Calendar** entegrasyonu.
- Yüksek / Orta etki filtresi, banka tatilleri (`TATİL`), **TSİ / New York / Londra / UTC** saat dilimi seçimi ve açıklanan–beklenti renklendirmesi.

### 6. 5 Sütunlu Hibrit Makro Sentez Motoru (`/ai-agent.html`)
- Seçilen parite için platformdaki **5 canlı veri akışını** (COT ayrışması, Mevsimsellik, Bollinger Sıkışması, Williams %R 14 ve yaklaşan Ekonomik Takvim) paralel olarak toplayıp **Bileşik Makro Uyum Skoru (`-100` … `+100`)** ve yönetici özeti üretir.
- **Zero-Token + Önbellekli AI Mimarisi:** Harici LLM kotası gerektirmeden çalışan deterministik C# sentez motoru temel katmandır. `GEMINI_API_KEY` tanımlandığında **4 saat önbellekli** `gemini-3.5-flash-lite` yorumu eklenir; kota aşımı veya bağlantı sorununda 15 dakikalık devre kesiciyle kesintisiz olarak kantitatif özete dönülür.

---

## Mimari Yapı

Proje 4 katmanlı (N-Tier) mimari ile ayrıştırılmıştır:

```text
MarketDataAnalytics/
├── MarketDataApp.Core/                 # Varlıklar, DTO modelleri ve servis arayüzleri
│   ├── Entities/                       # CandleStick
│   ├── DTOs/                           # CandleStickDTO, CotAnalysisDto, BacktestResultDto, AiMacroModels
│   └── Interfaces/                     # IMarketApiClient, IMarketService, ICotService
│
├── MarketDataApp.DataAccess/           # Dış piyasa veri istemcileri
│   └── Clients/
│       └── DerivApiClient.cs           # Binance REST, Deriv WebSocket ve CME Futures OHLC istemcisi
│
├── MarketDataApp.Business/             # İş mantığı ve analitik servisler
│   └── Services/
│       ├── MarketService.cs            # Mum önbellekleme, 1W / 1M birleştirme
│       ├── CotService.cs               # CFTC COT analizi, sürüm bazlı önbellek ve backtest
│       ├── SeasonalityService.cs       # 5Y / 10Y / 20Y YTD mevsimsellik hesaplamaları
│       ├── SqueezeService.cs           # Çoklu zaman dilimli Bollinger sıkışma tarayıcısı
│       └── AiMacroService.cs           # 5 sütunlu makro sentez, takvim ve önbellekli Gemini katmanı
│
├── MarketDataApp.Presentation/         # ASP.NET Core Web API, arka plan servisi ve web arayüzü
│   ├── Controllers/                    # Market, Cot, Seasonality, Squeeze, Calendar, AiMacro
│   ├── Services/                       # CotRefreshBackgroundService (otomatik CFTC tarih takibi)
│   └── wwwroot/                        # HTML5 / CSS3 / Vanilla JS terminal sayfaları
│
├── Dockerfile                          # Çok aşamalı .NET 10 production imajı
└── render.yaml                         # Render.com tek tık Blueprint yapılandırması
```

---

## Teknoloji Yığını

| Alan | Teknoloji |
|---|---|
| Backend | C# 13, .NET 10, ASP.NET Core Web API, `BackgroundService` |
| Ağ & Veri | `HttpClient`, `ClientWebSocket`, `System.Text.Json`, `System.Xml.Linq` |
| Önbellekleme | `IMemoryCache` (sürüm bazlı COT önbelleği, 4 saatlik AI önbelleği) |
| Frontend | HTML5, CSS3, Vanilla JavaScript, TradingView Lightweight Charts, Chart.js |
| Dokümantasyon | Swagger / OpenAPI (`/swagger`) |
| Dağıtım | Docker, Render.com (`render.yaml`) |

---

## Yerel Kurulum

### Gereksinimler
- [.NET 10 SDK](https://dotnet.microsoft.com/download)
- *(Opsiyonel)* [Google AI Studio](https://aistudio.google.com/) üzerinden ücretsiz alınabilen Gemini API anahtarı — anahtar girilmezse Makro Sentez Motoru yerleşik Zero-Token moduyla çalışmaya devam eder.

### Çalıştırma

```bash
git clone https://github.com/tarikthedev/MarketDataAnalytics.git
cd MarketDataAnalytics
dotnet restore
dotnet run --project MarketDataApp.Presentation
```

*(Opsiyonel)* Gemini AI yorumunu etkinleştirmek için ortam değişkeni tanımlayabilir veya `.gitignore` ile korunan `MarketDataApp.Presentation/appsettings.Development.json` dosyasına ekleyebilirsiniz:

```json
{
  "Gemini": {
    "ApiKey": "GEMINI_API_ANAHTARINIZ",
    "Model": "gemini-3.5-flash-lite"
  }
}
```

Uygulama başladıktan sonra:
- **Web Terminali:** `http://localhost:5000/` (veya konsolda yazan port)
- **Swagger API Dokümantasyonu:** `http://localhost:5000/swagger`
- **Sağlık Kontrolü:** `http://localhost:5000/health`

### Docker ile Çalıştırma

```bash
docker build -t marketdata-analytics .
docker run -p 10000:10000 -e GEMINI_API_KEY="OPSİYONEL_ANAHTAR" marketdata-analytics
```

---

## API Uç Noktaları

| Metot | Uç Nokta | Açıklama |
|---|---|---|
| `GET` | `/api/market/candles?symbol=EURUSD&interval=1d&limit=500` | Geçmiş ve güncel OHLC mum verileri |
| `GET` | `/api/market/status?symbol=EURUSD` | Piyasa açık/kapalı, hafta sonu ve tatil seans durumu |
| `GET` | `/api/cot/overview?weeksAgo=0` | 17 kontrat için CFTC COT skorları ve haftalık değişimler |
| `GET` | `/api/cot/history/{currency}` | Seçili kontratın haftalık net pozisyon geçmişi |
| `GET` | `/api/cot/backtest?weeks=10` | COT FX stratejisi geçmiş performans simülasyonu |
| `GET` | `/api/cot/status` | Son CFTC rapor tarihi ve otomatik takip penceresi durumu |
| `POST` | `/api/cot/check-updates` | CFTC üzerinde yeni rapor kontrolünü manuel tetikler |
| `GET` | `/api/seasonality/{symbol}` | 5Y / 10Y / 20Y günlük ortalama YTD mevsimsellik serileri |
| `GET` | `/api/squeeze` | Çoklu zaman dilimli volatilite sıkışma tarama sonuçları |
| `GET` | `/api/calendar/all?includeMedium=false` | Bu hafta ve sonraki hafta ekonomik takvim verileri |
| `GET` | `/api/ai/analyze?symbol=EURUSD` | 5 sütunlu makro sentez skoru ve özet raporu |
| `GET` | `/health` | Servis sağlık kontrolü |

---

## Geliştirici

**Tarık Kocaçiftçi**  
Kocaeli Üniversitesi – Yazılım Mühendisliği  
[GitHub](https://github.com/tarikthedev) · [tarikthedev@gmail.com](mailto:tarikthedev@gmail.com)
