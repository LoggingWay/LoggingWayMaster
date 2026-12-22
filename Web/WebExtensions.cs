using LoggingWayMaster.Api;
using LoggingWayMaster.Auth;
using LoggingWayMaster.Web.Admin;
using LoggingWayMaster.Web.Components;
using LoggingWayMaster.Web.Reports;
using Lumina;
using Microsoft.AspNetCore.DataProtection;
using System.Globalization;

namespace LoggingWayMaster.Web;

// The website: static server rendered Razor components living next to the plugin API
public static class WebExtensions
{
    private const string SceneCookie = "lw-scene";
    private const string SceneItem = "lw-scene";

    public static IServiceCollection AddLoggingwayWeb(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        // The sign-in cookie and antiforgery tokens are encrypted with this key ring. The default location is per OS user and
        // the service account may have no home, so keep it on disk next to the app or restarts sign everyone out
        var keysPath = configuration["DataProtection:KeysPath"] ?? Path.Combine(environment.ContentRootPath, "keys");
        services.AddDataProtection()
            .SetApplicationName("LoggingWay")
            .PersistKeysToFileSystem(new DirectoryInfo(keysPath));
        services.AddRazorComponents();
        services.AddAuthentication().AddWebCookie();
        services.AddHttpContextAccessor();
        services.AddSingleton<GameInfo>();
        services.AddSingleton<Plates>();
        services.AddSingleton<EncounterAnalyzer>();
        services.AddScoped<WebData>();
        services.AddScoped<WebSession>();
        services.AddScoped<AdminData>();
        services.AddSingleton<ReprocessJob>();
        return services;
    }

    public static void MapLoggingwayWeb(this WebApplication app)
    {
        app.Use(PickScene);
        app.MapStaticAssets();
        app.MapGet("web/icon/{iconId}.png", GameIcons.Get);
        app.MapGet("web/scene/{index:int}.png", GameIcons.GetScene);
        app.MapGet("web/plate/{characterId:long}.webp", Plates.GetPortrait);
        app.MapWebAuthEndpoints();
        app.MapAdminEndpoints();
        app.MapSettingsEndpoints();
        app.MapRazorComponents<App>();
    }

    // Loading screen behind the current page
    public static int Scene(HttpContext? context) => context?.Items[SceneItem] as int? ?? 1;

    // Every visit gets a random loading screen, kept for the browser session so pages don't swap scenes on each click
    private static Task PickScene(HttpContext context, RequestDelegate next)
    {
        var path = context.Request.Path;
        if (!path.StartsWithSegments("/api") && !path.StartsWithSegments("/web") && !path.StartsWithSegments("/_framework"))
        {
            var count = GameIcons.SceneCount(context.RequestServices.GetRequiredService<GameData>());
            if (!int.TryParse(context.Request.Cookies[SceneCookie], CultureInfo.InvariantCulture, out var scene) || scene < 1 || scene > count)
            {
                scene = Random.Shared.Next(1, count + 1);
                context.Response.Cookies.Append(SceneCookie, scene.ToString(CultureInfo.InvariantCulture),
                    new CookieOptions { SameSite = SameSiteMode.Lax, HttpOnly = true, IsEssential = true });
            }
            context.Items[SceneItem] = scene;
        }
        return next(context);
    }
}
