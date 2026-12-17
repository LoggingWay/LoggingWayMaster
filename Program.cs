using LoggingWayMaster.Api;
using LoggingWayMaster.Auth;
using LoggingWayMaster.Data;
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
        // Plain JSON bodies (auth requests, token and error responses) are snake_case, proto replies use the proto3 JSON mapping
        builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);

        var app = builder.Build();

        using (var scope = app.Services.CreateScope())
            scope.ServiceProvider.GetRequiredService<LoggingwayDbContext>().Database.Migrate();

        app.UseAuthentication();
        app.UseAuthorization();

        var api = app.MapGroup("api/v1");
        api.MapAuthEndpoints();
        api.MapEncounterEndpoints();

        app.Run();
    }
}
