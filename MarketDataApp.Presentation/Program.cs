using MarketDataApp.Business.Services;
using MarketDataApp.Core.Interfaces;
using MarketDataApp.DataAccess.Clients;
using MarketDataApp.Presentation.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

builder.Services.AddMemoryCache();

builder.Services.AddHttpClient<ICotService, CotService>();
builder.Services.AddHostedService<CotRefreshBackgroundService>();

builder.Services.AddHttpClient<MarketDataApp.Business.Services.SeasonalityService>();

builder.Services.AddScoped<MarketDataApp.Business.Services.SqueezeService>();

builder.Services.AddHttpClient<MarketDataApp.Business.Services.AiMacroService>();

builder.Services.AddScoped<
    IMarketApiClient,
    DerivApiClient>();

builder.Services.AddScoped<
    IMarketService,
    MarketService>();

builder.Services.AddCors(options =>
{
    options.AddPolicy(
        "AllowAll",
        policy =>
        {
            policy
                .AllowAnyOrigin()
                .AllowAnyHeader()
                .AllowAnyMethod();
        });
});

var app = builder.Build();

app.UseSwagger();
app.UseSwaggerUI();

app.UseCors("AllowAll");

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    // HTML/CSS/JS dosyalarının eski sürümlerinin tarayıcı önbelleğinde takılı kalmasını engelle
    OnPrepareResponse = ctx =>
    {
        var ext = Path.GetExtension(ctx.File.Name).ToLowerInvariant();
        if (ext is ".html" or ".css" or ".js")
        {
            ctx.Context.Response.Headers.CacheControl = "no-cache, must-revalidate";
        }
    }
});

app.UseAuthorization();

app.MapGet("/health", () => Results.Ok(new
{
    status = "healthy",
    service = "MarketDataAnalytics",
    timestamp = DateTime.UtcNow
}));

app.MapControllers();

app.Run();