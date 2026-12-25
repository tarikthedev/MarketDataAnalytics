namespace MarketDataApp.Core.DTOs;

public class CalendarEvent
{
    public string Title { get; set; } = string.Empty;
    public string Country { get; set; } = string.Empty;
    public string Date { get; set; } = string.Empty;
    public string Time { get; set; } = string.Empty;
    public string DateUtc { get; set; } = string.Empty;
    public string Impact { get; set; } = string.Empty;
    public string Forecast { get; set; } = string.Empty;
    public string Previous { get; set; } = string.Empty;
    public string Actual { get; set; } = string.Empty;
    public string WeekType { get; set; } = "this_week"; // "this_week" | "next_week"
}

public class TwoWeekCalendarResponse
{
    public string ThisWeekRange { get; set; } = string.Empty;
    public string NextWeekRange { get; set; } = string.Empty;
    public string ThisWeekStart { get; set; } = string.Empty;
    public string NextWeekStart { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public List<CalendarEvent> ThisWeek { get; set; } = new();
    public List<CalendarEvent> NextWeek { get; set; } = new();
}

public class MacroPillarDto
{
    public string Key { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Badge { get; set; } = string.Empty;
    public string Tone { get; set; } = "neutral"; // bullish | bearish | warning | neutral
    public string Headline { get; set; } = string.Empty;
    public string Detail { get; set; } = string.Empty;
    public double? ScorePercent { get; set; }
}

public class AiMacroReportResponse
{
    public string Symbol { get; set; } = string.Empty;
    public string EngineMode { get; set; } = "Kantitatif Sentez Motoru (Zero-Token)";
    public int ConfluenceScore { get; set; } // -100 .. +100
    public string RegimeLabel { get; set; } = string.Empty;
    public string RegimeTone { get; set; } = "neutral"; // bullish | bearish | neutral
    public string VolatilityAlert { get; set; } = string.Empty;
    public DateTime GeneratedAtUtc { get; set; } = DateTime.UtcNow;
    public List<MacroPillarDto> Pillars { get; set; } = new();
    public List<CalendarEvent> UpcomingCatalysts { get; set; } = new();
    public string ReportHtml { get; set; } = string.Empty;
}