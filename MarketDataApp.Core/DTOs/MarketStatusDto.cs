namespace MarketDataApp.Core.DTOs;

public class MarketStatusDto
{
    public string Symbol { get; set; } = string.Empty;
    public bool IsOpen { get; set; }
    public string State { get; set; } = "closed"; // "open" | "closed"
    public string Label { get; set; } = string.Empty; // "Canlı" | "Piyasa Kapalı"
    public string Reason { get; set; } = string.Empty; // "7/24 Piyasa" | "Seans Açık" | "Hafta Sonu" | "Tatil / Seans Kapalı" | "Seans Dışı" | "Günlük Ara"
    public string Source { get; set; } = string.Empty;
    public DateTime? LastTickUtc { get; set; }
}
