using Microsoft.AspNetCore.Mvc;
using MarketDataApp.Business.Services;

namespace MarketDataApp.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class CalendarController : ControllerBase
    {
        private readonly AiMacroService _aiMacroService;

        public CalendarController(AiMacroService aiMacroService)
        {
            _aiMacroService = aiMacroService;
        }

        // AI Ajanının kullandığı (Sadece seçilen paritenin haberleri)
        [HttpGet("{symbol}")]
        public async Task<IActionResult> GetEvents(string symbol)
        {
            var events = await _aiMacroService.GetUpcomingHighImpactEventsAsync(symbol);
            return Ok(events);
        }

        // TAKVİM SAYFASININ KULLANDIĞI (Bu hafta + Sonraki hafta)
        [HttpGet("all")]
        public async Task<IActionResult> GetAllEvents([FromQuery] bool includeMedium = false)
        {
            var calendar = await _aiMacroService.GetTwoWeekCalendarAsync(includeMedium);
            return Ok(calendar);
        }
    }
}