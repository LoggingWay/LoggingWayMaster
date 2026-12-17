using Google.Protobuf;

namespace LoggingWayMaster.Api;

public static class ApiResults
{
    // The plugin parses responses with the protobuf JSON parser, so proto messages are formatted with the matching formatter
    public static IResult Proto(IMessage message) =>
        Results.Text(JsonFormatter.Default.Format(message), "application/json");

    // The plugin surfaces "message" to the user
    public static IResult Error(int statusCode, string message) =>
        Results.Json(new { message }, statusCode: statusCode);
}
