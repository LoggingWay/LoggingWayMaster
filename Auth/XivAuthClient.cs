using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LoggingWayMaster.Auth;

public record XivAuthUser(
    [property: JsonPropertyName("id")] string Id);

public record XivAuthCharacter(
    [property: JsonPropertyName("persistent_key")] string PersistentKey,
    [property: JsonPropertyName("lodestone_id")] string LodestoneId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("home_world")] string HomeWorld,
    [property: JsonPropertyName("data_center")] string DataCenter,
    [property: JsonPropertyName("avatar_url")] string? AvatarUrl,
    [property: JsonPropertyName("portrait_url")] string? PortraitUrl);

public class XivAuthClient(HttpClient http, IConfiguration config)
{
    private const string BaseUrl = "https://xivauth.net";

    private readonly string _clientId = config["XivAuth:ClientId"]!;
    private readonly string _clientSecret = config["XivAuth:ClientSecret"]!;
    // Must point at our own /auth/xivauth/callback and be registered on the XivAuth application
    private readonly string _redirectUri = config["XivAuth:RedirectUri"]!;

    public string BuildAuthorizeUri(string state)
    {
        var query = QueryString.Create(new Dictionary<string, string?>
        {
            ["client_id"] = _clientId,
            ["redirect_uri"] = _redirectUri,
            ["response_type"] = "code",
            ["scope"] = "user character:all",
            ["state"] = state,
        });
        return $"{BaseUrl}/oauth/authorize{query}";
    }

    // Characters is null when the user did not grant the character scope
    public async Task<(XivAuthUser User, List<XivAuthCharacter>? Characters)> GetUserInfoFromCode(string code, CancellationToken ct)
    {
        using var tokenResponse = await http.PostAsync($"{BaseUrl}/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = _clientId,
            ["client_secret"] = _clientSecret,
            ["redirect_uri"] = _redirectUri,
            ["code"] = code,
        }), ct);
        tokenResponse.EnsureSuccessStatusCode();
        var token = await tokenResponse.Content.ReadFromJsonAsync<JsonElement>(ct);
        var accessToken = token.GetProperty("access_token").GetString()!;

        var user = await GetAsync<XivAuthUser>("/api/v1/user", accessToken, ct)
            ?? throw new HttpRequestException("XivAuth returned no user");
        var characters = await GetAsync<List<XivAuthCharacter>>("/api/v1/characters", accessToken, ct);
        return (user, characters);
    }

    private async Task<T?> GetAsync<T>(string path, string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
            return default; // scope not granted
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(ct);
    }
}
