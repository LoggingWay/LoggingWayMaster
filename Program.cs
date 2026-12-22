using LoggingWayMaster.Api;
using LoggingWayMaster.Auth;
using LoggingWayMaster.Data;
using LoggingWayMaster.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace LoggingWayMaster;

public class Program
{
    public static void Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.Services.AddLoggingwayDatabase(builder.Configuration);
        builder.Services.AddMemoryCache();
        // Game sheets (actions, statuses, worlds, duties...) to resolve the ids the plugin sends
        builder.Services.AddSingleton(new Lumina.GameData(builder.Configuration.GetRequiredSection("Lumina")["GameDataPath"]));
        builder.Services.AddHttpClient<XivAuthClient>();
        builder.Services.AddScoped<SessionService>();
        builder.Services.AddAuthentication(BearerAuthHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, BearerAuthHandler>(BearerAuthHandler.SchemeName, null);
        builder.Services.AddAuthorization();
        // Every JSON body is snake_case, the plugin reads replies with the same policy
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);
        // Encounter uploads come brotli compressed
        builder.Services.AddRequestDecompression();
        builder.Services.AddLoggingwayRateLimiting();
        builder.Services.AddLoggingwayWeb(builder.Configuration, builder.Environment);

        var app = builder.Build();

        using (var scope = app.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<LoggingwayDbContext>().Database.Migrate();

        app.UseRequestDecompression();
        app.UseAuthentication();
        // Between the two, so limits are per user where there is one and rejected requests never reach a handler
        app.UseRateLimiter();
        app.UseAuthorization();
        app.UseAntiforgery();

        var api = app.MapGroup("api/v1");
        api.MapAuthEndpoints();
        api.MapEncounterEndpoints();
        api.MapPlateEndpoints();
        app.MapLoggingwayWeb();

        app.Run();
    }
}
