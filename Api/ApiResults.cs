namespace LoggingWayMaster.Api;

public static class ApiResults
{
    // The plugin surfaces "message" to the user
    public static IResult Error(int statusCode, string message) =>
        Results.Json(new { message }, statusCode: statusCode);
}
