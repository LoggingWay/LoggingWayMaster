using Microsoft.AspNetCore.WebUtilities;

namespace LoggingWayMaster.Web;

// Where the website's form posts (admin actions, settings) land: back on a page of this site with a ?msg= for it to show
public static class FormResults
{
    // Any previous message is replaced rather than piled up
    public static IResult Redirect(string path, string message)
    {
        var q = path.IndexOf('?');
        var basePath = q >= 0 ? path[..q] : path;
        var query = q >= 0 ? QueryHelpers.ParseQuery(path[q..]) : [];
        var kept = query.Where(p => p.Key != "msg").SelectMany(p => p.Value.Select(v => KeyValuePair.Create(p.Key, v)));
        return Results.Redirect(QueryHelpers.AddQueryString(basePath, kept.Append(KeyValuePair.Create("msg", (string?)message))));
    }

    // Only ever bounce back to a path on this site, same rule as the sign in return url
    public static string LocalPath(string? url, string fallback) =>
        url is { Length: > 0 } u && u.StartsWith('/') && !u.StartsWith("//") && !u.StartsWith("/\\") ? u : fallback;

    // The ?msg= a page was redirected to
    public static string? Message(string uri) =>
        QueryHelpers.ParseQuery(new Uri(uri).Query).TryGetValue("msg", out var msg) ? msg.ToString() : null;
}
